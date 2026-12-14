using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sds.Core.Multicast;
using Sds.Core.Settings;
using Sds.Data.Entities;
using Sds.Imaging;

namespace Sds.Tests;

/// <summary>Unit tests of the multicast wire format, allocation and client supervision.</summary>
public class MulticastProtocolTests
{
    /// <summary>A header written and parsed again gives back every field.</summary>
    [Fact]
    public void PacketRoundTrips()
    {
        var buffer = new byte[MulticastPacket.HeaderLength + 10];
        MulticastPacket.WriteHeader(buffer, 0xDEADBEEF, 41, 42, 10, 123_456_789_012);
        Assert.True(MulticastPacket.TryParse(buffer, out var header));
        Assert.Equal(new MulticastPacketHeader(0xDEADBEEF, 41, 42, 10, 123_456_789_012), header);
    }

    /// <summary>Foreign or truncated datagrams are rejected.</summary>
    [Fact]
    public void ParseRejectsForeignAndTruncatedPackets()
    {
        var buffer = new byte[MulticastPacket.HeaderLength + 10];
        MulticastPacket.WriteHeader(buffer, 1, 0, 1, 10, 10);
        Assert.False(MulticastPacket.TryParse(buffer.AsSpan(0, MulticastPacket.HeaderLength + 5), out _));
        buffer[0] = (byte)'X';
        Assert.False(MulticastPacket.TryParse(buffer, out _));
    }

    /// <summary>Block counts round up.</summary>
    [Theory]
    [InlineData(1, 1400, 1)]
    [InlineData(1400, 1400, 1)]
    [InlineData(1401, 1400, 2)]
    [InlineData(14_000, 1400, 10)]
    public void BlockCountRoundsUp(long length, int blockSize, int expected) =>
        Assert.Equal(expected, MulticastPacket.BlockCount(length, blockSize));

    /// <summary>The first free address is taken, with its own block of three ports.</summary>
    [Fact]
    public void AllocatesFirstFreeSlot()
    {
        var settings = new ServerSettings();
        var first = MulticastAllocator.Allocate(settings, [])!.Value;
        Assert.Equal(IPAddress.Parse("239.0.0.1"), first.Address);
        Assert.Equal(64001, first.Port);

        var second = MulticastAllocator.Allocate(settings, ["239.0.0.1"])!.Value;
        Assert.Equal(IPAddress.Parse("239.0.0.2"), second.Address);
        Assert.Equal(64004, second.Port);
    }

    /// <summary>Allocation fails once addresses or ports run out.</summary>
    [Fact]
    public void AllocationStopsWhenExhausted()
    {
        var oneAddress = new ServerSettings { MulticastAddressStart = "239.1.1.1", MulticastAddressEnd = "239.1.1.1" };
        Assert.Null(MulticastAllocator.Allocate(oneAddress, ["239.1.1.1"]));

        var twoPorts = new ServerSettings { MulticastPortStart = 64001, MulticastPortEnd = 64002 };
        Assert.Null(MulticastAllocator.Allocate(twoPorts, []));
    }

    /// <summary>Only IPv4 multicast ranges, first before last, are valid.</summary>
    [Theory]
    [InlineData("239.0.0.1", "239.0.0.254", true)]
    [InlineData("224.0.0.1", "239.255.255.255", true)]
    [InlineData("239.0.0.9", "239.0.0.1", false)]
    [InlineData("10.0.0.1", "10.0.0.9", false)]
    [InlineData("ff02::1", "ff02::2", false)]
    public void ValidatesRange(string start, string end, bool valid) =>
        Assert.Equal(valid, MulticastAllocator.TryParseRange(start, end, out _, out _));

    /// <summary>Transfer modes map to one, two or three streams, each slower one a third of the previous.</summary>
    [Fact]
    public void StreamsFollowTransferMode()
    {
        Assert.Equal(1, MulticastAllocator.StreamCount(MulticastTransferMode.SingleSession));
        Assert.Equal(2, MulticastAllocator.StreamCount(MulticastTransferMode.TwoStreams));
        Assert.Equal(3, MulticastAllocator.StreamCount(MulticastTransferMode.ThreeStreams));
        Assert.Equal(9000, MulticastAllocator.StreamRate(9000, 0));
        Assert.Equal(3000, MulticastAllocator.StreamRate(9000, 1));
        Assert.Equal(1000, MulticastAllocator.StreamRate(9000, 2));
        Assert.Equal(0, MulticastAllocator.StreamRate(0, 0));
        Assert.True(MulticastAllocator.StreamRate(0, 1) > 0);
    }

    /// <summary>A client slower than the next stream moves down; on the slowest stream it is disconnected below the threshold.</summary>
    [Fact]
    public void SupervisorMovesAndDisconnectsSlowClients()
    {
        var now = DateTime.UtcNow;
        var window = UdpMulticastSender.MeasurementWindow;
        var t = new MulticastTransmission { Name = "t", StreamCount = 2, RateKBps = 9000, PayloadLength = 1024L * 1024 * 1024 };
        var fresh = new MulticastClient { MacAddress = "A" };
        var slow = new MulticastClient { MacAddress = "B", StreamSinceUtc = now - window, PercentComplete = 1 };
        var fast = new MulticastClient { MacAddress = "C", StreamSinceUtc = now - window, PercentComplete = 90 };
        var slowest = new MulticastClient { MacAddress = "D", Stream = 1, StreamSinceUtc = now - window, PercentComplete = 1 };
        t.Clients.AddRange([fresh, slow, fast, slowest]);

        var settings = new ServerSettings { MulticastSlowClientThresholdKbps = 1000 };
        Assert.True(UdpMulticastSender.Evaluate(t, settings, now, NullLogger.Instance));

        Assert.Equal(now, fresh.StreamSinceUtc);
        Assert.Equal(1, slow.Stream);
        Assert.Null(slow.LeftUtc);
        Assert.Equal(0, fast.Stream);
        Assert.Equal(now, slowest.LeftUtc);
        Assert.NotNull(slowest.DisconnectReason);
    }
}

/// <summary>End to end: a client joins a transmission and receives the image by multicast.</summary>
public class MulticastApiTests(SdsFactory factory, TestWim wim) : IClassFixture<SdsFactory>, IClassFixture<TestWim>
{
    /// <summary>
    /// Joins an AutoCast, waits for the session, receives every block over UDP multicast,
    /// asks for a block again, and checks the file is the exported image.
    /// </summary>
    [Fact]
    public async Task Client_receives_the_image_by_multicast()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", "admin");
        var group = "Mcs" + Guid.NewGuid().ToString("N")[..6];
        await ReadAsync(await client.PostAsJsonAsync("/api/image-groups", new { name = group }));
        var job = await ReadAsync(await client.PostAsJsonAsync($"/api/image-groups/{group}/images", new { sourcePath = wim.WimPath, indexes = new[] { 1 } }));
        await WaitForJobAsync(client, job["id"]!.GetValue<string>());
        var imageId = (await ReadAsync(await client.GetAsync($"/api/image-groups/{group}/images"))).AsArray()[0]!["id"]!.GetValue<int>();

        var t = await ReadAsync(await client.PostAsJsonAsync("/api/multicast", new { name = group, installImageId = imageId, type = "AutoCast" }));
        var id = t["id"]!.GetValue<int>();
        var joined = await ReadAsync(await client.PostAsJsonAsync($"/api/client/multicast/{imageId}/join", new { macAddress = "02:00:00:00:02:01" }));
        Assert.Equal("Active", joined["state"]!.GetValue<string>());
        var clientId = joined["clients"]!.AsArray()[0]!["id"]!.GetValue<int>();

        // The payload is exported in the background; the session appears once it is sending.
        JsonNode? session = null;
        for (var i = 0; i < 600 && session is null; i++)
        {
            var current = await ReadAsync(await client.GetAsync($"/api/client/multicast/{id}"));
            Assert.True(current["lastError"] is null, current["lastError"]?.ToString());
            session = current["session"];
            if (session is null)
            {
                await Task.Delay(100);
            }
        }

        Assert.NotNull(session);
        var stream = session["streams"]!.AsArray()[0]!;
        var address = IPAddress.Parse(stream["address"]!.GetValue<string>());
        var port = stream["port"]!.GetValue<int>();
        var sessionId = (uint)session["sessionId"]!.GetValue<long>();
        var fileLength = session["fileLength"]!.GetValue<long>();
        var blockSize = session["blockSize"]!.GetValue<int>();
        var totalBlocks = session["totalBlocks"]!.GetValue<int>();

        using var receiver = Listen(address, port);
        var file = new byte[fileLength];
        var received = new bool[totalBlocks];
        var count = 0;
        var buffer = new byte[65536];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (count < totalBlocks)
        {
            var length = await receiver.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
            if (!MulticastPacket.TryParse(buffer.AsSpan(0, length), out var header) || header.SessionId != sessionId)
            {
                continue;
            }

            Assert.Equal(totalBlocks, header.TotalBlocks);
            Assert.Equal(fileLength, header.FileLength);
            if (!received[header.BlockIndex])
            {
                buffer.AsSpan(MulticastPacket.HeaderLength, header.DataLength).CopyTo(file.AsSpan((int)((long)header.BlockIndex * blockSize)));
                received[header.BlockIndex] = true;
                count++;
            }
        }

        Assert.Equal(session["sha256"]!.GetValue<string>(), Convert.ToHexString(SHA256.HashData(file)));

        // A NACK is accepted while connected; out of range blocks are refused.
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync($"/api/client/multicast/{id}/clients/{clientId}/nack", new { ranges = new[] { new { first = 0, count = 2 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/client/multicast/{id}/clients/{clientId}/nack", new { ranges = new[] { new { first = totalBlocks, count = 1 } } })).StatusCode);

        var report = await ReadAsync(await client.PostAsync($"/api/client/multicast/{id}/clients/{clientId}?percent=100&leave=true", null));
        Assert.Equal(0, report["stream"]!.GetValue<int>());
        Assert.NotNull(report["leftUtc"]);

        var path = Path.Combine(wim.Root, $"mc-{Guid.NewGuid():N}.wim");
        await File.WriteAllBytesAsync(path, file);
        using (var received1 = WimFile.Open(path, writable: false, wim.Temp))
        {
            Assert.Equal(1, received1.ImageCount);
        }

        // Stopping clears the session; deleting removes the cached payload.
        var stopped = await ReadAsync(await client.PostAsync($"/api/multicast/{id}/stop", null));
        Assert.Null(stopped["session"]);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/multicast/{id}")).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(factory.Root, "data", "Staging", "multicast", imageId.ToString())));
    }

    /// <summary>A client the administrator disconnected is told so when it reports progress.</summary>
    [Fact]
    public async Task Disconnected_client_gets_conflict_on_report()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", "admin");
        var group = "Mcd" + Guid.NewGuid().ToString("N")[..6];
        await ReadAsync(await client.PostAsJsonAsync("/api/image-groups", new { name = group }));
        var job = await ReadAsync(await client.PostAsJsonAsync($"/api/image-groups/{group}/images", new { sourcePath = wim.WimPath, indexes = new[] { 2 } }));
        await WaitForJobAsync(client, job["id"]!.GetValue<string>());
        var imageId = (await ReadAsync(await client.GetAsync($"/api/image-groups/{group}/images"))).AsArray()[0]!["id"]!.GetValue<int>();
        var t = await ReadAsync(await client.PostAsJsonAsync("/api/multicast", new { name = group, installImageId = imageId, type = "ScheduledCast", startClientThreshold = 5 }));
        var id = t["id"]!.GetValue<int>();
        var joined = await ReadAsync(await client.PostAsJsonAsync($"/api/client/multicast/{imageId}/join", new { macAddress = "02:00:00:00:03:01" }));
        Assert.Null(joined["session"]);
        var clientId = joined["clients"]!.AsArray()[0]!["id"]!.GetValue<int>();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/multicast/{id}/clients/{clientId}")).StatusCode);
        var response = await client.PostAsync($"/api/client/multicast/{id}/clients/{clientId}?percent=5", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("administrator", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Receives the group on every IPv4 interface, as the sender sends on every one, so the test
    /// works whichever interface is the default.
    /// </summary>
    private static Socket Listen(IPAddress group, int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.ReceiveBufferSize = 8 << 20;
        socket.Bind(new IPEndPoint(IPAddress.Any, port));
        var joined = false;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast))
        {
            foreach (var address in ni.GetIPProperties().UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork))
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, address));
                    joined = true;
                }
                catch (SocketException)
                {
                    // Interface without multicast support in practice.
                }
            }
        }

        if (!joined)
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, IPAddress.Any));
        }

        return socket;
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private static async Task WaitForJobAsync(HttpClient client, string id)
    {
        for (var i = 0; i < 600; i++)
        {
            var status = (await ReadAsync(await client.GetAsync($"/api/jobs/{id}")))["status"]!.GetValue<string>();
            if (status == "Succeeded")
            {
                return;
            }

            Assert.NotEqual("Failed", status);
            await Task.Delay(100);
        }

        throw new TimeoutException($"Job {id} did not finish.");
    }
}
