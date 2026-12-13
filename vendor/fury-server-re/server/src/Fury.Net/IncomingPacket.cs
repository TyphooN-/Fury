using System.Text;

namespace Fury.Net;

/// <summary>
/// One bunch parsed out of an incoming datagram. Header layout: <see cref="OutBunch"/>
/// (derived in milestone 2, corrected against Fury.exe in milestone 4 — the
/// "bHasPackageMap + 2 reserved" bits are <c>ChType Int(8)</c>, gated on
/// <c>bReliable || bOpen</c>; <c>research/phase3/re/wire-format.md</c> §6).
/// </summary>
public sealed class IncomingBunch
{
    public bool BOpen { get; init; }
    public bool BClose { get; init; }
    public bool BReliable { get; init; }

    /// <summary>Channel type from the header — present only when
    /// <see cref="BReliable"/> || <see cref="BOpen"/>, else <see cref="ChannelType.None"/>.</summary>
    public ChannelType ChType { get; init; }

    public int ChIndex { get; init; }
    public int ChSequence { get; init; }
    public int DataBits { get; init; }

    /// <summary>Control-channel (ch 0) payload: the consecutive
    /// <c>VERB KEY=VALUE ...</c> FStrings this bunch carried. Empty for other
    /// channels (their payloads are in <see cref="PayloadBytes"/>).</summary>
    public IReadOnlyList<string> ControlLines { get; init; } = Array.Empty<string>();

    /// <summary>Raw bunch payload, bits repacked LSB-first to bytes. Populated
    /// for non-control channels (actor/replication data — milestone 4+).</summary>
    public byte[] PayloadBytes { get; init; } = Array.Empty<byte>();

    public override string ToString()
    {
        string flags = $"open={(BOpen ? 1 : 0)} close={(BClose ? 1 : 0)} rel={(BReliable ? 1 : 0)} type={ChType}";
        string body = ChIndex == 0
            ? string.Join(" | ", ControlLines.Select(l => $"\"{l}\""))
            : $"{PayloadBytes.Length}B payload";
        return $"BUNCH ch={ChIndex} seq={ChSequence} {flags} dataBits={DataBits}  {body}";
    }
}

/// <summary>
/// A datagram received from the Fury client on the arena port (UDP/7777),
/// parsed with the milestone-2 bunch-header layout.
///
/// Packet = 14-bit LSB <see cref="PacketId"/>, then a sequence of records, each
/// either an ACK (<c>IsAck=1</c> + a 14-bit acked id, <b>nothing trailing</b> —
/// verified against the m2 4-byte ACK: the "100" is just the end-of-packet
/// terminator + pad) or a bunch. Records run up to the terminator: UE3 writes a
/// single <c>1</c> bit after the last record and zero-pads to the byte, so the
/// highest set bit in the datagram marks the end (m3 fix — a packet can lead
/// with an ACK and then carry bunches, e.g. ACK + NETSPEED + LOGIN in one).
/// </summary>
public sealed class IncomingPacket
{
    public const int PacketIdBits = 14;
    public const int MaxPacketId = 1 << PacketIdBits; // 16384

    public required byte[] Raw { get; init; }
    public required int PacketId { get; init; }
    public IReadOnlyList<IncomingBunch> Bunches { get; init; } = Array.Empty<IncomingBunch>();
    public IReadOnlyList<int> AckedPacketIds { get; init; } = Array.Empty<int>();

    /// <summary>Set if the structured parse hit an inconsistency and bailed;
    /// <see cref="PacketId"/> is still valid, later records may be missing.</summary>
    public bool ParseIncomplete { get; init; }
    public string? ParseNote { get; init; }

    /// <summary>Every control-channel line across all bunches, in order.</summary>
    public IEnumerable<string> ControlLines =>
        Bunches.Where(b => b.ChIndex == 0).SelectMany(b => b.ControlLines);

    /// <summary>First control-channel line, or null (bare ack/keepalive).</summary>
    public string? ControlText => ControlLines.FirstOrDefault();

    public bool IsKeepAlive => Bunches.Count == 0 && AckedPacketIds.Count == 0;

    public static IncomingPacket Parse(ReadOnlySpan<byte> datagram)
    {
        byte[] raw = datagram.ToArray();

        if (raw.Length < 2)
            return new IncomingPacket { Raw = raw, PacketId = raw.Length == 1 ? raw[0] : -1 };

        var r = new BitReader(raw);
        int packetId = (int)r.ReadInt((uint)MaxPacketId);

        var bunches = new List<IncomingBunch>();
        var acks = new List<int>();
        bool incomplete = false;
        string? note = null;

        // UE3 end-of-packet terminator: the highest set bit in the datagram.
        // Records occupy [PacketId end, terminator); the rest is zero pad.
        int endBit = TerminatorBitIndex(raw);

        try
        {
            while (r.BitPos < endBit)
            {
                int recordStart = r.BitPos;
                bool isAck = r.ReadBit();
                if (isAck)
                {
                    acks.Add((int)r.ReadInt((uint)MaxPacketId));
                    if (r.BitPos == recordStart) { incomplete = true; note = "zero-width ACK record"; break; }
                    continue;
                }

                bool bControl = r.ReadBit();
                bool bOpen = bControl && r.ReadBit();
                bool bClose = bControl && r.ReadBit();
                bool bReliable = r.ReadBit();
                int chIndex = (int)r.ReadInt(OutBunch.MaxChannels);
                int chSeq = bReliable ? (int)r.ReadInt(OutBunch.MaxChSequence) : 0;
                // ChType Int(8): present only when bReliable || bOpen (wire-format.md §6).
                var chType = (bReliable || bOpen)
                    ? (ChannelType)r.ReadInt(OutBunch.MaxChType)
                    : ChannelType.None;
                int dataBits = (int)r.ReadInt(OutBunch.MaxBunchDataBits);

                if (dataBits > r.BitsLeft)
                {
                    incomplete = true;
                    note = $"bunch claims {dataBits} data bits, only {r.BitsLeft} left";
                    break;
                }

                int end = r.BitPos + dataBits;
                var lines = new List<string>();
                byte[] payloadBytes = Array.Empty<byte>();

                if (chIndex == 0)
                {
                    while (r.BitPos < end - 7)
                        lines.Add(r.ReadFString());
                }
                else
                {
                    int startBit = r.BitPos;
                    var bytes = new byte[(dataBits + 7) / 8];
                    for (int i = 0; i < dataBits; i++)
                        if (((raw[(startBit + i) >> 3] >> ((startBit + i) & 7)) & 1) != 0)
                            bytes[i >> 3] |= (byte)(1 << (i & 7));
                    payloadBytes = bytes;
                }

                r.Seek(end);
                bunches.Add(new IncomingBunch
                {
                    BOpen = bOpen,
                    BClose = bClose,
                    BReliable = bReliable,
                    ChType = chType,
                    ChIndex = chIndex,
                    ChSequence = chSeq,
                    DataBits = dataBits,
                    ControlLines = lines,
                    PayloadBytes = payloadBytes,
                });
            }
        }
        catch (InvalidOperationException ex)
        {
            incomplete = true;
            note = ex.Message;
        }

        return new IncomingPacket
        {
            Raw = raw,
            PacketId = packetId,
            Bunches = bunches,
            AckedPacketIds = acks,
            ParseIncomplete = incomplete,
            ParseNote = note,
        };
    }

    /// <summary>Index of the highest set bit in <paramref name="raw"/> — UE3's
    /// end-of-packet terminator. Returns -1 for an all-zero buffer.</summary>
    private static int TerminatorBitIndex(byte[] raw)
    {
        for (int b = raw.Length - 1; b >= 0; b--)
        {
            if (raw[b] == 0) continue;
            for (int bit = 7; bit >= 0; bit--)
                if ((raw[b] & (1 << bit)) != 0)
                    return b * 8 + bit;
        }
        return -1;
    }

    public override string ToString()
    {
        string hex = Convert.ToHexString(Raw).ToLowerInvariant();
        if (IsKeepAlive && !ParseIncomplete)
            return $"pktid={PacketId,-5} len={Raw.Length,-3} raw={hex}  (ack/keepalive)";

        var parts = new List<string>();
        if (AckedPacketIds.Count > 0)
            parts.Add($"ACK {string.Join(",", AckedPacketIds)}");
        parts.AddRange(Bunches.Select(b => b.ToString()));
        if (ParseIncomplete)
            parts.Add($"[incomplete: {ParseNote}]");

        return $"pktid={PacketId,-5} len={Raw.Length,-3} {string.Join("  ", parts)}  raw={hex}";
    }
}
