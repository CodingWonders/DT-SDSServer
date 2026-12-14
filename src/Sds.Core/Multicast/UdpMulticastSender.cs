using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Sds.Core.Images;
using Sds.Core.Settings;
using Sds.Core.Storage;
using Sds.Data;
using Sds.Data.Entities;

namespace Sds.Core.Multicast;

/// <summary>
/// Puts multicast transmissions on the wire. A transmission's payload is its image exported to
/// a standalone WIM (cached in Staging\multicast), sent in a loop ("carousel") as UDP datagrams
/// to the session's group address, so clients can join at any time and pick up the blocks they
/// missed on the next pass. Clients ask for missing blocks through the REST API (see
/// <see cref="QueueRepair"/>), which are sent before the next carousel block.
/// </summary>
/// <remarks>
/// A stream only sends while at least one connected client that has not finished listens to
/// it. With TwoStreams or ThreeStreams, slower streams send at a third of the rate of the
/// previous one, and the supervisor moves a client to a slower stream when it receives less
/// than that slower stream would send. Clients slower than the slow client threshold on the
/// slowest stream are disconnected.
/// </remarks>
public sealed class UdpMulticastSender(
    IDbContextFactory<SdsDbContext> dbFactory,
    ImageService images,
    SettingsService settingsService,
    ShareLayout layout,
    ILogger<UdpMulticastSender> logger) : IMulticastSender, IAsyncDisposable
{
    /// <summary>Interval of the supervisor (client state, stream activity, slow clients).</summary>
    internal static TimeSpan SupervisorInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Time a client spends on a stream before its throughput is judged.</summary>
    internal static TimeSpan MeasurementWindow { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Most blocks a session keeps queued for repair, per stream.</summary>
    internal const int MaxQueuedRepairBlocks = 1_000_000;

    private readonly ConcurrentDictionary<int, Session> _sessions = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _payloadLocks = new();
    private readonly SemaphoreSlim _allocationLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();

    /// <inheritdoc />
    public Task StartAsync(MulticastTransmission transmission, CancellationToken ct)
    {
        var id = transmission.Id;
        while (true)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            if (_sessions.TryGetValue(id, out var existing))
            {
                if (!existing.Task.IsCompleted)
                {
                    return Task.CompletedTask;
                }

                _sessions.TryRemove(new KeyValuePair<int, Session>(id, existing));
                continue;
            }

            // The task exists before the session is published, so a concurrent call never sees
            // a session without its task; it only runs once this call won the race.
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = new Session(id, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
            session.Task = Task.Run(async () =>
            {
                await gate.Task;
                await RunAsync(session);
            }, CancellationToken.None);
            if (_sessions.TryAdd(id, session))
            {
                gate.SetResult();
                return Task.CompletedTask;
            }

            gate.SetCanceled();
            session.Cts.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(MulticastTransmission transmission, CancellationToken ct)
    {
        if (_sessions.TryRemove(transmission.Id, out var session))
        {
            await session.StopAsync();
            logger.LogInformation("Multicast transmission {Name} stopped", transmission.Name);
        }
    }

    /// <inheritdoc />
    public bool QueueRepair(int transmissionId, int stream, IReadOnlyList<MulticastNackRange> ranges)
    {
        if (!_sessions.TryGetValue(transmissionId, out var session) || session.Streams is not { } streams || stream < 0 || stream >= streams.Length)
        {
            return false;
        }

        var state = streams[stream];
        foreach (var range in ranges)
        {
            var first = Math.Max(range.First, 0);
            var count = Math.Min(range.Count, session.TotalBlocks - first);
            if (count <= 0)
            {
                continue;
            }

            if (Interlocked.Add(ref state.QueuedRepairs, count) > MaxQueuedRepairBlocks)
            {
                Interlocked.Add(ref state.QueuedRepairs, -count);
                return false;
            }

            state.Repairs.Enqueue((first, count));
        }

        return true;
    }

    /// <inheritdoc />
    public bool IsRunning(int transmissionId) => _sessions.TryGetValue(transmissionId, out var s) && !s.Task.IsCompleted;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        foreach (var session in _sessions.Values)
        {
            await session.StopAsync();
        }

        _sessions.Clear();
        _shutdown.Dispose();
    }

    // ------------------------------------------------------------------
    // Section: session lifetime
    // ------------------------------------------------------------------

    private async Task RunAsync(Session session)
    {
        var ct = session.Cts.Token;
        string? name = null;
        try
        {
            MulticastTransmission? t;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                t = await db.MulticastTransmissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == session.Id, ct);
            }

            if (t is null || t.State != MulticastState.Active)
            {
                return;
            }

            name = t.Name;
            logger.LogInformation("Multicast transmission {Name}: preparing the payload", name);
            var payload = await PreparePayloadAsync(t.InstallImageId, ct);
            var settings = await settingsService.GetAsync(ct);
            t = await OpenSessionAsync(session.Id, payload, settings, ct);
            if (t is null)
            {
                return;
            }

            session.TotalBlocks = MulticastPacket.BlockCount(t.PayloadLength, t.BlockSize);
            session.Streams = Enumerable.Range(0, t.StreamCount).Select(_ => new StreamState()).ToArray();
            logger.LogInformation(
                "Multicast transmission {Name}: sending {Path} ({Length} bytes, {Blocks} blocks) to {Address}:{Port} on {Streams} stream(s)",
                name, t.PayloadPath, t.PayloadLength, session.TotalBlocks, t.GroupAddress, t.Port, t.StreamCount);

            using var file = File.OpenHandle(t.PayloadPath!, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
            var sockets = CreateSockets(settings.MulticastTimeToLive);
            try
            {
                using var streamsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var address = IPAddress.Parse(t.GroupAddress!);
                var senders = session.Streams.Select((state, i) => Task.Run(() => SendStreamAsync(
                    state, file, sockets, new IPEndPoint(address, t.Port!.Value + i), (uint)t.SessionId!.Value, t.BlockSize, t.PayloadLength,
                    session.TotalBlocks, MulticastAllocator.StreamRate(t.RateKBps, i), streamsCts.Token), CancellationToken.None)).ToList();
                try
                {
                    await SuperviseAsync(session, ct);
                }
                finally
                {
                    await streamsCts.CancelAsync();
                    await Task.WhenAll(senders.Select(s => s.ContinueWith(_ => { }, TaskScheduler.Default)));
                }

                var failed = senders.FirstOrDefault(s => s.IsFaulted)?.Exception?.InnerException;
                if (failed is not null)
                {
                    throw failed;
                }
            }
            finally
            {
                foreach (var socket in sockets)
                {
                    socket.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped, deleted or shutting down.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Multicast transmission {Name} ({Id}) failed", name, session.Id);
            await RecordErrorAsync(session.Id, ex.Message);
        }
        finally
        {
            _sessions.TryRemove(new KeyValuePair<int, Session>(session.Id, session));
        }
    }

    /// <summary>Allocates the address and ports (or keeps those of a resumed session) and stores the session.</summary>
    private async Task<MulticastTransmission?> OpenSessionAsync(int id, Payload payload, ServerSettings settings, CancellationToken ct)
    {
        await _allocationLock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var t = await db.MulticastTransmissions.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (t is null || t.State != MulticastState.Active)
            {
                return null;
            }

            // A session resumed after a restart keeps its address, port and session id, so
            // clients that were receiving carry on.
            var resume = t.GroupAddress is not null && t.Port is not null && t.SessionId is not null && t.PayloadSha256 == payload.Sha256;
            if (!resume)
            {
                var used = await db.MulticastTransmissions.Where(x => x.Id != id && x.State == MulticastState.Active && x.GroupAddress != null)
                    .Select(x => x.GroupAddress).ToListAsync(ct);
                var slot = MulticastAllocator.Allocate(settings, used)
                    ?? throw new InvalidOperationException("No free multicast address and port in the configured ranges. Widen the ranges or stop another transmission.");
                t.GroupAddress = slot.Address.ToString();
                t.Port = slot.Port;
                t.SessionId = RandomNumberGenerator.GetInt32(1, int.MaxValue);
                t.StreamCount = MulticastAllocator.StreamCount(settings.MulticastTransferMode);
                t.RateKBps = settings.MulticastMaxRateKbps;
                t.BlockSize = MulticastPacket.DefaultBlockSize;
            }

            t.PayloadPath = payload.Path;
            t.PayloadLength = payload.Length;
            t.PayloadSha256 = payload.Sha256;
            t.SessionReadyUtc = DateTime.UtcNow;
            t.LastError = null;
            await db.SaveChangesAsync(ct);
            return t;
        }
        finally
        {
            _allocationLock.Release();
        }
    }

    private async Task RecordErrorAsync(int id, string message)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var t = await db.MulticastTransmissions.FirstOrDefaultAsync(x => x.Id == id);
            if (t is not null)
            {
                t.LastError = message;
                t.SessionReadyUtc = null;
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the error of multicast transmission {Id}", id);
        }
    }

    // ------------------------------------------------------------------
    // Section: supervisor
    // ------------------------------------------------------------------

    /// <summary>
    /// Every <see cref="SupervisorInterval"/>: ends the session when the transmission is gone or
    /// no longer active, measures clients, moves slow ones to slower streams or disconnects
    /// them, and turns each stream on while a client needs it.
    /// </summary>
    private async Task SuperviseAsync(Session session, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SupervisorInterval);
        do
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var t = await db.MulticastTransmissions.Include(x => x.Clients).FirstOrDefaultAsync(x => x.Id == session.Id, ct);
            if (t is null || t.State != MulticastState.Active || t.SessionReadyUtc is null)
            {
                return;
            }

            var settings = await settingsService.GetAsync(ct);
            var changed = Evaluate(t, settings, DateTime.UtcNow, logger);
            if (changed)
            {
                await db.SaveChangesAsync(ct);
            }

            var streams = session.Streams!;
            for (var i = 0; i < streams.Length; i++)
            {
                streams[i].Active = t.Clients.Any(c => c.LeftUtc is null && c.PercentComplete < 100 && c.Stream == i);
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>Updates the stream and connection of every client; true when anything changed.</summary>
    internal static bool Evaluate(MulticastTransmission t, ServerSettings settings, DateTime now, ILogger logger)
    {
        var changed = false;
        foreach (var c in t.Clients.Where(c => c.LeftUtc is null))
        {
            if (c.Stream >= t.StreamCount || c.Stream < 0)
            {
                c.Stream = Math.Clamp(c.Stream, 0, t.StreamCount - 1);
                changed = true;
            }

            if (c.StreamSinceUtc is null)
            {
                c.StreamSinceUtc = now;
                c.StreamStartPercent = c.PercentComplete;
                changed = true;
                continue;
            }

            var elapsed = now - c.StreamSinceUtc.Value;
            if (c.PercentComplete >= 100 || elapsed < MeasurementWindow)
            {
                continue;
            }

            var rateKBps = (c.PercentComplete - c.StreamStartPercent) / 100.0 * t.PayloadLength / 1024 / elapsed.TotalSeconds;
            if (c.Stream < t.StreamCount - 1 && rateKBps < MulticastAllocator.StreamRate(t.RateKBps, c.Stream + 1))
            {
                logger.LogInformation("Multicast transmission {Name}: client {Client} receives {Rate:F0} KBps, moved to stream {Stream}", t.Name, c.MacAddress ?? c.IpAddress, rateKBps, c.Stream + 1);
                c.Stream++;
                c.StreamSinceUtc = now;
                c.StreamStartPercent = c.PercentComplete;
                changed = true;
            }
            else if (settings.MulticastSlowClientThresholdKbps > 0 && rateKBps < settings.MulticastSlowClientThresholdKbps)
            {
                logger.LogInformation("Multicast transmission {Name}: client {Client} receives {Rate:F0} KBps, below the {Threshold} KBps threshold; disconnected", t.Name, c.MacAddress ?? c.IpAddress, rateKBps, settings.MulticastSlowClientThresholdKbps);
                c.LeftUtc = now;
                c.DisconnectReason = $"Slower than the slow client threshold ({rateKBps:F0} KBps, threshold {settings.MulticastSlowClientThresholdKbps} KBps).";
                changed = true;
            }
        }

        return changed;
    }

    // ------------------------------------------------------------------
    // Section: sending
    // ------------------------------------------------------------------

    private async Task SendStreamAsync(
        StreamState state, SafeFileHandle file, IReadOnlyList<Socket> sockets, IPEndPoint target, uint sessionId,
        int blockSize, long fileLength, int totalBlocks, int rateKBps, CancellationToken ct)
    {
        var buffer = new byte[MulticastPacket.HeaderLength + blockSize];
        var bytesPerSecond = rateKBps * 1024.0;
        var clock = Stopwatch.StartNew();
        long sent = 0;
        var next = 0;
        int repairFirst = 0, repairLeft = 0;
        var failures = new int[sockets.Count];

        while (!ct.IsCancellationRequested)
        {
            if (!state.Active)
            {
                await Task.Delay(250, ct);
                clock.Restart();
                sent = 0;
                continue;
            }

            int block;
            if (repairLeft == 0 && state.Repairs.TryDequeue(out var range))
            {
                (repairFirst, repairLeft) = range;
            }

            if (repairLeft > 0)
            {
                block = repairFirst++;
                repairLeft--;
                Interlocked.Decrement(ref state.QueuedRepairs);
            }
            else
            {
                block = next;
                next = (next + 1) % totalBlocks;
            }

            var offset = (long)block * blockSize;
            var length = (int)Math.Min(blockSize, fileLength - offset);
            RandomAccess.Read(file, buffer.AsSpan(MulticastPacket.HeaderLength, length), offset);
            MulticastPacket.WriteHeader(buffer, sessionId, block, totalBlocks, length, fileLength);
            var packet = buffer.AsMemory(0, MulticastPacket.HeaderLength + length);

            for (var i = 0; i < sockets.Count; i++)
            {
                try
                {
                    // UDP sends complete at once (the datagram is copied to the socket buffer),
                    // so the synchronous call avoids an async state machine per packet.
                    sockets[i].SendTo(packet.Span, SocketFlags.None, target);
                    failures[i] = 0;
                }
                catch (SocketException ex)
                {
                    // An interface that went down or lost its address: keep the others going.
                    if (failures[i]++ == 0)
                    {
                        logger.LogWarning("Multicast send on {Interface} failed: {Error}", sockets[i].LocalEndPoint, ex.SocketErrorCode);
                    }
                }
            }

            if (bytesPerSecond > 0)
            {
                sent += packet.Length;
                var ahead = (sent / bytesPerSecond) - clock.Elapsed.TotalSeconds;
                if (ahead > 0.002)
                {
                    await Task.Delay(TimeSpan.FromSeconds(ahead), ct);
                }
                else if (ahead < -1)
                {
                    // Far behind (the machine was busy): do not burst to catch up.
                    clock.Restart();
                    sent = 0;
                }
            }
        }
    }

    /// <summary>
    /// One socket per IPv4 interface that is up and supports multicast, so every network the
    /// server is on receives the transmission without configuration. Falls back to one socket
    /// on the default interface when none qualifies.
    /// </summary>
    private List<Socket> CreateSockets(int ttl)
    {
        var sockets = new List<Socket>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var address = ni.GetIPProperties().UnicastAddresses.Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (address is null)
            {
                continue;
            }

            try
            {
                var socket = NewSocket(ttl);
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                socket.Bind(new IPEndPoint(address, 0));
                sockets.Add(socket);
            }
            catch (SocketException ex)
            {
                logger.LogWarning("Multicast cannot send on {Interface} ({Address}): {Error}", ni.Name, address, ex.SocketErrorCode);
            }
        }

        if (sockets.Count == 0)
        {
            var socket = NewSocket(ttl);
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            sockets.Add(socket);
        }

        return sockets;
    }

    private static Socket NewSocket(int ttl)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, ttl);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        socket.SendBufferSize = 1 << 20;
        return socket;
    }

    // ------------------------------------------------------------------
    // Section: payload
    // ------------------------------------------------------------------

    /// <summary>
    /// Returns the standalone WIM of an image, exporting it when the cached copy is missing or
    /// was made from an older version of the image (keyed on the metadata WIM's last write
    /// time and length). Older copies of the same image are deleted.
    /// </summary>
    private async Task<Payload> PreparePayloadAsync(int imageId, CancellationToken ct)
    {
        var gate = _payloadLocks.GetOrAdd(imageId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var source = new FileInfo(await images.GetImageFilePathAsync(imageId, ct));
            if (!source.Exists)
            {
                throw new FileNotFoundException($"The image file '{source.FullName}' is missing.");
            }

            var key = $"{source.LastWriteTimeUtc.Ticks:x}-{source.Length:x}";
            var directory = Path.Combine(layout.MulticastStaging, imageId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var path = Path.Combine(directory, key + ".wim");
            var hashPath = path + ".sha256";
            if (File.Exists(path) && File.Exists(hashPath))
            {
                return new Payload(path, new FileInfo(path).Length, (await File.ReadAllTextAsync(hashPath, ct)).Trim());
            }

            if (Directory.Exists(directory))
            {
                foreach (var old in Directory.EnumerateFiles(directory))
                {
                    TryDelete(old);
                }
            }

            var temp = Path.Combine(directory, key + ".tmp.wim");
            await images.ExportForMulticastAsync(imageId, temp, ct);
            string hash;
            await using (var stream = File.OpenRead(temp))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            }

            File.Move(temp, path, overwrite: true);
            await File.WriteAllTextAsync(hashPath, hash, ct);
            return new Payload(path, new FileInfo(path).Length, hash);
        }
        finally
        {
            gate.Release();
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException ex)
        {
            logger.LogWarning("Could not delete {Path}: {Error}", path, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning("Could not delete {Path}: {Error}", path, ex.Message);
        }
    }

    private sealed record Payload(string Path, long Length, string Sha256);

    private sealed class StreamState
    {
        public readonly ConcurrentQueue<(int First, int Count)> Repairs = new();
        public int QueuedRepairs;
        public volatile bool Active;
    }

    private sealed class Session(int id, CancellationTokenSource cts)
    {
        public int Id { get; } = id;

        public CancellationTokenSource Cts { get; } = cts;

        public Task Task { get; set; } = Task.CompletedTask;

        public int TotalBlocks { get; set; }

        public StreamState[]? Streams { get; set; }

        public async Task StopAsync()
        {
            await Cts.CancelAsync();
            try
            {
                await Task;
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
            finally
            {
                Cts.Dispose();
            }
        }
    }
}
