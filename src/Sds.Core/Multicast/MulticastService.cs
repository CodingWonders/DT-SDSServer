using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sds.Core.Settings;
using Sds.Core.Storage;
using Sds.Data;
using Sds.Data.Entities;

namespace Sds.Core.Multicast;

/// <summary>
/// Puts transmissions on the wire. <see cref="UdpMulticastSender"/> is the implementation;
/// the interface keeps <see cref="MulticastService"/> testable without sockets.
/// </summary>
public interface IMulticastSender
{
    /// <summary>
    /// Starts sending a transmission that became active, in the background (preparing the
    /// payload can take minutes). Does nothing when it is already running.
    /// </summary>
    Task StartAsync(MulticastTransmission transmission, CancellationToken ct);

    /// <summary>Stops sending a transmission (stopped or deleted) and waits until it has.</summary>
    Task StopAsync(MulticastTransmission transmission, CancellationToken ct);

    /// <summary>Queues blocks a client missed; false when the session is not sending or the queue is full.</summary>
    bool QueueRepair(int transmissionId, int stream, IReadOnlyList<MulticastNackRange> ranges);

    /// <summary>True while a transmission is being prepared or sent.</summary>
    bool IsRunning(int transmissionId);
}

/// <summary>Body of POST /api/multicast.</summary>
public sealed record MulticastRequest(string Name, int InstallImageId, MulticastType Type, int? StartClientThreshold, DateTime? StartTimeUtc);

/// <summary>Multicast client as returned by the API.</summary>
public sealed record MulticastClientDto(
    int Id,
    string? MacAddress,
    string? IpAddress,
    string? ComputerName,
    int PercentComplete,
    DateTime JoinedUtc,
    DateTime? LeftUtc,
    int Stream,
    string? DisconnectReason);

/// <summary>One stream of a session: where to listen and how fast it sends.</summary>
public sealed record MulticastStreamDto(int Index, string Address, int Port, int RateKBps);

/// <summary>What a client needs to receive a transmission; present once the server is sending.</summary>
public sealed record MulticastSessionDto(
    long SessionId,
    int BlockSize,
    long FileLength,
    int TotalBlocks,
    string Sha256,
    bool FallbackToUnicast,
    IReadOnlyList<MulticastStreamDto> Streams);

/// <summary>A run of missed blocks: <see cref="Count"/> blocks from <see cref="First"/>.</summary>
public sealed record MulticastNackRange(int First, int Count);

/// <summary>Body of the client NACK endpoint.</summary>
public sealed record MulticastNackRequest(IReadOnlyList<MulticastNackRange> Ranges);

/// <summary>Multicast transmission as returned by the API.</summary>
public sealed record MulticastDto(
    int Id,
    string Name,
    int InstallImageId,
    string? ImageName,
    MulticastType Type,
    MulticastState State,
    int? StartClientThreshold,
    DateTime? StartTimeUtc,
    DateTime CreatedUtc,
    DateTime? ActivatedUtc,
    int ConnectedClients,
    IReadOnlyList<MulticastClientDto> Clients,
    MulticastSessionDto? Session,
    string? LastError);

/// <summary>Body of the client join endpoint.</summary>
public sealed record MulticastJoinRequest(string? MacAddress, string? ComputerName);

/// <summary>
/// Multicast transmission management (WDS "Multicast Transmissions"): AutoCast and
/// ScheduledCast definitions, start criteria, client tracking and manual start/stop.
/// </summary>
public sealed class MulticastService(
    IDbContextFactory<SdsDbContext> dbFactory,
    IMulticastSender sender,
    SettingsService settings,
    ShareLayout layout,
    ILogger<MulticastService> logger)
{
    /// <summary>Most blocks one NACK request may ask for.</summary>
    public const int MaxNackBlocks = 100_000;

    /// <summary>Lists transmissions.</summary>
    public async Task<List<MulticastDto>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.MulticastTransmissions.AsNoTracking().Include(t => t.Clients).Include(t => t.InstallImage).AsSplitQuery().OrderBy(t => t.Name).ToListAsync(ct);
        var fallback = (await settings.GetAsync(ct)).MulticastFallbackToUnicast;
        return list.Select(t => ToDto(t, fallback)).ToList();
    }

    /// <summary>Returns one transmission.</summary>
    public async Task<MulticastDto> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await ToDtoAsync(await LoadAsync(db, id, ct), ct);
    }

    /// <summary>Creates a transmission. Only one transmission per image is allowed (as in WDS).</summary>
    public async Task<MulticastDto> CreateAsync(MulticastRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new SdsValidationException("Name is required.");
        }

        if (request.Type == MulticastType.ScheduledCast && request.StartClientThreshold is null && request.StartTimeUtc is null)
        {
            throw new SdsValidationException("A ScheduledCast needs a client threshold, a start time, or both.");
        }

        if (request.StartClientThreshold is < 1)
        {
            throw new SdsValidationException("StartClientThreshold must be at least 1.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.Images.AnyAsync(i => i.Id == request.InstallImageId, ct))
        {
            throw new SdsValidationException($"Image {request.InstallImageId} not found.");
        }

        if (await db.MulticastTransmissions.AnyAsync(t => t.Name == request.Name || t.InstallImageId == request.InstallImageId, ct))
        {
            throw new SdsConflictException("A transmission with this name or for this image already exists.");
        }

        var t = new MulticastTransmission
        {
            Name = request.Name.Trim(),
            InstallImageId = request.InstallImageId,
            Type = request.Type,
            StartClientThreshold = request.Type == MulticastType.ScheduledCast ? request.StartClientThreshold : null,
            StartTimeUtc = request.Type == MulticastType.ScheduledCast ? request.StartTimeUtc : null,
        };
        db.MulticastTransmissions.Add(t);
        await db.SaveChangesAsync(ct);
        return await GetAsync(t.Id, ct);
    }

    /// <summary>
    /// Starts a transmission now (WDS "Start" on a ScheduledCast). On an active transmission
    /// whose sender failed, clears the error and tries again.
    /// </summary>
    public async Task<MulticastDto> StartAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await LoadAsync(db, id, ct);
        if (t.State == MulticastState.Active)
        {
            t.LastError = null;
            await db.SaveChangesAsync(ct);
            await sender.StartAsync(t, ct);
        }
        else
        {
            await ActivateAsync(db, t, ct);
        }

        return await ToDtoAsync(t, ct);
    }

    /// <summary>Stops a transmission and disconnects its clients.</summary>
    public async Task<MulticastDto> StopAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await LoadAsync(db, id, ct);
        await sender.StopAsync(t, ct);
        t.State = MulticastState.Stopped;
        ClearSession(t);
        foreach (var c in t.Clients.Where(c => c.LeftUtc is null))
        {
            c.LeftUtc = DateTime.UtcNow;
            c.DisconnectReason = "The transmission was stopped.";
        }

        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(t, ct);
    }

    /// <summary>Deletes a transmission and its cached payload.</summary>
    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await LoadAsync(db, id, ct);
        await sender.StopAsync(t, ct);
        db.MulticastTransmissions.Remove(t);
        await db.SaveChangesAsync(ct);
        DeletePayloadCache(t.InstallImageId);
    }

    /// <summary>Disconnects one client.</summary>
    public async Task DisconnectClientAsync(int id, int clientId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var client = await db.MulticastClients.FirstOrDefaultAsync(c => c.Id == clientId && c.MulticastTransmissionId == id, ct)
            ?? throw new SdsNotFoundException($"Client {clientId} not found.");
        if (client.LeftUtc is null)
        {
            client.LeftUtc = DateTime.UtcNow;
            client.DisconnectReason = "Disconnected by an administrator.";
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A client joins the transmission of an image. AutoCast becomes active on the first join;
    /// ScheduledCast is checked against its client threshold.
    /// </summary>
    public async Task<MulticastDto> JoinAsync(int installImageId, MulticastJoinRequest request, string? ip, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.MulticastTransmissions.Include(x => x.Clients).Include(x => x.InstallImage).FirstOrDefaultAsync(x => x.InstallImageId == installImageId, ct)
            ?? throw new SdsNotFoundException($"No multicast transmission for image {installImageId}.");
        if (t.State == MulticastState.Stopped)
        {
            throw new SdsConflictException("The transmission is stopped.");
        }

        var mac = Util.Identifiers.NormalizeMac(request.MacAddress);
        var client = t.Clients.FirstOrDefault(c => c.LeftUtc is null && mac is not null && c.MacAddress == mac);
        if (client is null)
        {
            client = new MulticastClient { MacAddress = mac, IpAddress = ip, ComputerName = request.ComputerName };
            t.Clients.Add(client);
        }

        await db.SaveChangesAsync(ct);
        await EvaluateAsync(db, t, ct);
        return await ToDtoAsync(t, ct);
    }

    /// <summary>
    /// A client reports progress, or leaves when <paramref name="leave"/> is true. Returns the
    /// client, whose <c>stream</c> says which stream to listen to. A client the server
    /// disconnected gets a conflict carrying the reason.
    /// </summary>
    public async Task<MulticastClientDto> ReportAsync(int id, int clientId, int percent, bool leave, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var client = await db.MulticastClients.FirstOrDefaultAsync(c => c.Id == clientId && c.MulticastTransmissionId == id, ct)
            ?? throw new SdsNotFoundException($"Client {clientId} not found.");
        if (client.LeftUtc is not null && client.DisconnectReason is not null && !leave)
        {
            throw new SdsConflictException($"The client was disconnected: {client.DisconnectReason}");
        }

        client.PercentComplete = Math.Clamp(percent, 0, 100);
        if (leave)
        {
            client.LeftUtc ??= DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return ToDto(client);
    }

    /// <summary>A client asks for blocks it missed; they are sent on its stream ahead of the carousel.</summary>
    public async Task NackAsync(int id, int clientId, MulticastNackRequest request, CancellationToken ct = default)
    {
        if (request.Ranges is not { Count: > 0 })
        {
            throw new SdsValidationException("Ranges is required.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.MulticastTransmissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new SdsNotFoundException($"Multicast transmission {id} not found.");
        var client = await db.MulticastClients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clientId && c.MulticastTransmissionId == id, ct)
            ?? throw new SdsNotFoundException($"Client {clientId} not found.");
        if (client.LeftUtc is not null)
        {
            throw new SdsConflictException("The client is no longer connected.");
        }

        if (t.State != MulticastState.Active || t.SessionReadyUtc is null)
        {
            throw new SdsConflictException("The transmission is not sending.");
        }

        var totalBlocks = MulticastPacket.BlockCount(t.PayloadLength, t.BlockSize);
        long requested = 0;
        foreach (var r in request.Ranges)
        {
            if (r is null || r.First < 0 || r.Count < 1 || (long)r.First + r.Count > totalBlocks)
            {
                throw new SdsValidationException($"Each range needs first >= 0, count >= 1 and first + count <= {totalBlocks}.");
            }

            requested += r.Count;
        }

        if (requested > MaxNackBlocks)
        {
            throw new SdsValidationException($"At most {MaxNackBlocks} blocks per request.");
        }

        if (!sender.QueueRepair(id, client.Stream, request.Ranges))
        {
            throw new SdsConflictException("The repair queue is full or the transmission is not sending; retry later.");
        }
    }

    /// <summary>
    /// Checks the start criteria of every waiting transmission and makes sure every active one
    /// is being sent (resuming them after a restart). Called periodically.
    /// </summary>
    public async Task EvaluateAllAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var open = await db.MulticastTransmissions.Include(t => t.Clients).Include(t => t.InstallImage).AsSplitQuery()
            .Where(t => t.State != MulticastState.Stopped).ToListAsync(ct);
        foreach (var t in open)
        {
            if (t.State == MulticastState.Waiting)
            {
                await EvaluateAsync(db, t, ct);
            }
            else if (t.LastError is null && !sender.IsRunning(t.Id))
            {
                await sender.StartAsync(t, ct);
            }
        }
    }

    /// <summary>Deletes cached payloads of images that no longer have a transmission.</summary>
    public async Task CleanupPayloadsAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(layout.MulticastStaging))
        {
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var images = (await db.MulticastTransmissions.Select(t => t.InstallImageId).ToListAsync(ct)).ToHashSet();
        foreach (var directory in Directory.EnumerateDirectories(layout.MulticastStaging))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var imageId) || !images.Contains(imageId))
            {
                TryDeleteDirectory(directory);
            }
        }
    }

    private async Task EvaluateAsync(SdsDbContext db, MulticastTransmission t, CancellationToken ct)
    {
        if (t.State != MulticastState.Waiting)
        {
            return;
        }

        var connected = t.Clients.Count(c => c.LeftUtc is null);
        var start = t.Type switch
        {
            MulticastType.AutoCast => connected > 0,
            _ => (t.StartClientThreshold is int n && connected >= n) || (t.StartTimeUtc is DateTime when && when <= DateTime.UtcNow && connected > 0),
        };

        if (start)
        {
            await ActivateAsync(db, t, ct);
        }
    }

    private async Task ActivateAsync(SdsDbContext db, MulticastTransmission t, CancellationToken ct)
    {
        if (t.State == MulticastState.Active)
        {
            return;
        }

        t.State = MulticastState.Active;
        t.ActivatedUtc = DateTime.UtcNow;
        t.LastError = null;
        ClearSession(t);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Multicast transmission {Name} activated", t.Name);
        await sender.StartAsync(t, ct);
    }

    private static void ClearSession(MulticastTransmission t)
    {
        t.SessionId = null;
        t.GroupAddress = null;
        t.Port = null;
        t.SessionReadyUtc = null;
    }

    private void DeletePayloadCache(int imageId) =>
        TryDeleteDirectory(Path.Combine(layout.MulticastStaging, imageId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use by a transmission being prepared or sent; the next cleanup retries.
            logger.LogWarning("Could not delete the multicast payload cache {Path}: {Error}", directory, ex.Message);
        }
    }

    private static async Task<MulticastTransmission> LoadAsync(SdsDbContext db, int id, CancellationToken ct) =>
        await db.MulticastTransmissions.Include(t => t.Clients).Include(t => t.InstallImage).AsSplitQuery().FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new SdsNotFoundException($"Multicast transmission {id} not found.");

    private async Task<MulticastDto> ToDtoAsync(MulticastTransmission t, CancellationToken ct) =>
        ToDto(t, (await settings.GetAsync(ct)).MulticastFallbackToUnicast);

    private static MulticastDto ToDto(MulticastTransmission t, bool fallbackToUnicast) => new(
        t.Id, t.Name, t.InstallImageId, t.InstallImage?.Name, t.Type, t.State, t.StartClientThreshold, t.StartTimeUtc, t.CreatedUtc, t.ActivatedUtc,
        t.Clients.Count(c => c.LeftUtc is null),
        t.Clients.Select(ToDto).ToList(),
        ToSession(t, fallbackToUnicast),
        t.LastError);

    private static MulticastClientDto ToDto(MulticastClient c) =>
        new(c.Id, c.MacAddress, c.IpAddress, c.ComputerName, c.PercentComplete, c.JoinedUtc, c.LeftUtc, c.Stream, c.DisconnectReason);

    private static MulticastSessionDto? ToSession(MulticastTransmission t, bool fallbackToUnicast)
    {
        if (t.State != MulticastState.Active || t.SessionReadyUtc is null || t.SessionId is not long sessionId || t.GroupAddress is null || t.Port is not int port || t.PayloadSha256 is null)
        {
            return null;
        }

        var streams = Enumerable.Range(0, t.StreamCount)
            .Select(i => new MulticastStreamDto(i, t.GroupAddress, port + i, MulticastAllocator.StreamRate(t.RateKBps, i)))
            .ToList();
        return new MulticastSessionDto(sessionId, t.BlockSize, t.PayloadLength, MulticastPacket.BlockCount(t.PayloadLength, t.BlockSize), t.PayloadSha256, fallbackToUnicast, streams);
    }
}
