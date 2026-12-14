using System.Buffers.Binary;
using System.Net;
using Sds.Core.Settings;

namespace Sds.Core.Multicast;

/// <summary>
/// Wire format of SDS multicast data packets. Every UDP datagram is one block of the payload
/// file: a 32 byte little endian header followed by the data.
/// </summary>
/// <remarks>
/// <code>
/// offset size field
///  0      4   magic "SDSM"
///  4      1   version (1)
///  5      1   type (1 = data)
///  6      2   flags (0)
///  8      4   session id
/// 12      4   block index (0 based)
/// 16      4   total blocks
/// 20      2   data length of this packet
/// 22      2   reserved (0)
/// 24      8   payload file length
/// 32      ... data (block size bytes, fewer in the last block)
/// </code>
/// Block <c>i</c> holds file bytes <c>[i * blockSize, i * blockSize + dataLength)</c>.
/// </remarks>
public static class MulticastPacket
{
    /// <summary>Header length in bytes.</summary>
    public const int HeaderLength = 32;

    /// <summary>Protocol version.</summary>
    public const byte Version = 1;

    /// <summary>Packet type of a data block.</summary>
    public const byte TypeData = 1;

    /// <summary>
    /// Default data bytes per packet: 1400 + 32 header + 28 UDP/IPv4 = 1460, under the usual
    /// 1500 byte Ethernet MTU so packets are never fragmented.
    /// </summary>
    public const int DefaultBlockSize = 1400;

    private static ReadOnlySpan<byte> Magic => "SDSM"u8;

    /// <summary>Number of blocks of a payload.</summary>
    public static int BlockCount(long fileLength, int blockSize) => (int)((fileLength + blockSize - 1) / blockSize);

    /// <summary>Writes a header into <paramref name="buffer"/>.</summary>
    public static void WriteHeader(Span<byte> buffer, uint sessionId, int blockIndex, int totalBlocks, int dataLength, long fileLength)
    {
        Magic.CopyTo(buffer);
        buffer[4] = Version;
        buffer[5] = TypeData;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[6..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[8..], sessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[12..], (uint)blockIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[16..], (uint)totalBlocks);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[20..], (ushort)dataLength);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[22..], 0);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[24..], fileLength);
    }

    /// <summary>Parses a packet; false when it is not an SDS data packet.</summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out MulticastPacketHeader header)
    {
        header = default;
        if (packet.Length < HeaderLength || !packet[..4].SequenceEqual(Magic) || packet[4] != Version || packet[5] != TypeData)
        {
            return false;
        }

        var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(packet[20..]);
        if (packet.Length < HeaderLength + dataLength)
        {
            return false;
        }

        header = new MulticastPacketHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(packet[8..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(packet[12..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(packet[16..]),
            dataLength,
            BinaryPrimitives.ReadInt64LittleEndian(packet[24..]));
        return true;
    }
}

/// <summary>Parsed header of a data packet.</summary>
public readonly record struct MulticastPacketHeader(uint SessionId, int BlockIndex, int TotalBlocks, int DataLength, long FileLength);

/// <summary>Group address and port of a session.</summary>
public readonly record struct MulticastSlot(IPAddress Address, int Port);

/// <summary>
/// Allocates a group address and a block of ports per session from the server settings, and
/// works out the streams of a transfer mode.
/// </summary>
public static class MulticastAllocator
{
    /// <summary>Ports reserved per session: one per stream of the largest transfer mode.</summary>
    public const int PortsPerSession = 3;

    /// <summary>Parses an IPv4 multicast address range.</summary>
    public static bool TryParseRange(string? start, string? end, out uint first, out uint last)
    {
        first = last = 0;
        if (!TryParseMulticast(start, out first) || !TryParseMulticast(end, out last))
        {
            return false;
        }

        return first <= last;
    }

    /// <summary>
    /// Returns the first slot whose address is not in <paramref name="usedAddresses"/>: slot k is address <c>start + k</c>
    /// with ports <c>portStart + k * 3</c> to <c>+ 2</c>. Null when the range is exhausted.
    /// </summary>
    public static MulticastSlot? Allocate(ServerSettings settings, IEnumerable<string?> usedAddresses)
    {
        if (!TryParseRange(settings.MulticastAddressStart, settings.MulticastAddressEnd, out var first, out var last))
        {
            return null;
        }

        var used = new HashSet<string>(usedAddresses.OfType<string>());
        var portSlots = (settings.MulticastPortEnd - settings.MulticastPortStart + 1) / PortsPerSession;
        var slots = Math.Min((long)last - first + 1, portSlots);
        for (var k = 0; k < slots; k++)
        {
            var address = ToAddress(first + (uint)k);
            if (!used.Contains(address.ToString()))
            {
                return new MulticastSlot(address, settings.MulticastPortStart + (k * PortsPerSession));
            }
        }

        return null;
    }

    /// <summary>Number of streams of a transfer mode.</summary>
    public static int StreamCount(MulticastTransferMode mode) => mode switch
    {
        MulticastTransferMode.TwoStreams => 2,
        MulticastTransferMode.ThreeStreams => 3,
        _ => 1,
    };

    /// <summary>
    /// Rate of a stream in KBps: the fastest stream sends at <paramref name="maxRateKBps"/>,
    /// each slower one at a third of the previous. 0 (unlimited) stays unlimited for stream 0;
    /// slower streams of an unlimited session get 10 MBps, 3.3 MBps...
    /// </summary>
    public static int StreamRate(int maxRateKBps, int stream)
    {
        if (stream == 0)
        {
            return maxRateKBps;
        }

        var baseRate = maxRateKBps > 0 ? maxRateKBps : 30_000;
        var rate = baseRate;
        for (var i = 0; i < stream; i++)
        {
            rate /= 3;
        }

        return Math.Max(rate, 1);
    }

    private static bool TryParseMulticast(string? value, out uint result)
    {
        result = 0;
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        result = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        return result >> 28 == 0xE; // 224.0.0.0/4
    }

    private static IPAddress ToAddress(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
}
