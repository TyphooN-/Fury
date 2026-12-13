namespace Fury.Net;

/// <summary>
/// One UE3 <c>UNetConnection</c>: the outgoing packet-id counter, the reliable
/// channels, and the ack/nak bookkeeping that keeps reliable bunches on the wire
/// until the remote confirms them.
///
/// This build has <b>no ack history</b> (<c>research/phase3/re/wire-format.md</c>
/// §5, CONFIRMED from <c>UNetConnection::ReceivedPacket</c> <c>0x10970610</c>):
/// an ack record is <c>IsAck=1</c> + <c>AckPacketId Int(16384)</c> and nothing
/// else. The client acks every server packet id it receives, individually and in
/// order (m3 capture: <c>ACK 0</c>, then <c>ACK 0,1,2,3</c>, then <c>ACK 1,2,3,4,5</c>).
/// NAKs are inferred purely from gaps in that stream.
///
/// What this class implements, matching the decompiled reference bodies:
/// <list type="bullet">
///   <item><b>send</b> (<c>UChannel::SendBunch</c> <c>0x10B3CAD0</c>): assign the
///     channel's next ChSequence to a reliable bunch, retain it on
///     <c>OutRec</c> tagged with the packet id it went out in.</item>
///   <item><b>ack</b> (<c>ReceivedPacket</c> ack branch): lift the wire id with
///     <c>MakeRelative</c>; for every id strictly between the last contiguous ack
///     and this one, run NAK handling and count a lost packet; then mark matching
///     retained bunches acked, set <c>OpenAcked</c>, and release the contiguous
///     acked prefix of each channel's <c>OutRec</c>.</item>
///   <item><b>nak</b> (<c>UNetConnection::ReceivedNak</c> <c>0x109705C0</c> →
///     <c>UChannel::ReceivedNak</c>): re-send each retained bunch whose packet id
///     was NAKed, keeping its ChSequence, under a fresh packet id.</item>
///   <item><b>timed retransmit</b> (<see cref="ResendTimedOut"/>): not in
///     <c>ReceivedPacket</c> — mirrors the client's observed ~1 s resend of its
///     own unacked reliable bunch (step-1 capture) so a dropped server bunch on
///     loopback still recovers. Call it from the host's receive-timeout path.</item>
/// </list>
///
/// The class is transport-agnostic: it hands finished packets to
/// <see cref="SendPacket"/> and never touches a socket.
/// </summary>
public sealed class NetConnection
{
    public const int MaxPacketId = 16384;   // MAX_PACKETID, a power of two (MakeRelative needs that)

    private int _outPacketId;               // monotonic, unbounded; masked to 14 bits on the wire
    private readonly Dictionary<int, NetChannel> _channels = new();

    /// <summary>Sink for a fully-encoded packet (PacketId + records + terminator,
    /// zero-padded to bytes). Set by the host to <c>socket.SendTo</c> +
    /// capture-save. Invoked from <see cref="SendBunch"/>, <see cref="OnAck"/>
    /// (resends) and <see cref="ResendTimedOut"/>.</summary>
    public Action<byte[]>? SendPacket { get; set; }

    /// <summary>Optional notification when a retained bunch is put back on the
    /// wire (NAK-driven or timed). For host logging only.</summary>
    public Action<NetChannel, OutBunchRecord, string>? OnResend { get; set; }

    /// <summary>Highest of our packet ids the remote has acked with no gap before
    /// it. Reference point for <see cref="MakeRelative"/>. Starts at -1 (nothing
    /// acked yet), as in UE3's <c>UNetConnection</c> ctor.</summary>
    public int OutAckPacketId { get; private set; } = -1;

    /// <summary>Count of our packets the remote never acked (gap-derived).
    /// UE3's <c>Driver->OutPacketsLost</c>.</summary>
    public int OutPacketsLost { get; private set; }

    /// <summary>Next packet id this connection will put on the wire (unbounded
    /// form; the wire carries <c>value &amp; 0x3FFF</c>).</summary>
    public int NextPacketId => _outPacketId;

    /// <summary>Get or create the channel with this index. The type is fixed at
    /// first touch (Control for 0, Actor for the m4 actor channels).</summary>
    public NetChannel Channel(int chIndex, ChannelType chType)
    {
        if (_channels.TryGetValue(chIndex, out var existing))
            return existing;
        var created = new NetChannel(chIndex, chType);
        _channels[chIndex] = created;
        return created;
    }

    public NetChannel? FindChannel(int chIndex) =>
        _channels.TryGetValue(chIndex, out var c) ? c : null;

    /// <summary>
    /// Send one bunch as its own packet. A reliable bunch is assigned the
    /// channel's next ChSequence (unless it already carries one from an earlier
    /// send) and retained on <see cref="NetChannel.OutRec"/> until acked.
    /// Returns the packet id used (unbounded form).
    /// </summary>
    public int SendBunch(NetChannel ch, OutBunch bunch)
    {
        OutBunchRecord? record = null;
        if (bunch.BReliable)
        {
            if (bunch.ChSequence == 0)
                bunch.ChSequence = ++ch.OutReliable;
            record = new OutBunchRecord { Bunch = bunch, Resends = 0 };
            ch.OutRec.AddLast(record);
        }

        int packetId = EmitPacket(bunch);

        if (record is not null)
        {
            record.PacketId = packetId;
            record.SentAtMs = Environment.TickCount64;
        }
        if (bunch.BOpen)
            ch.OpenPacketId = packetId;

        return packetId;
    }

    /// <summary>Encode a bare ack packet: PacketId, then <c>IsAck=1</c> + the
    /// acked id, then the end-of-packet terminator. Not retained (acks are
    /// unreliable). Returns the bytes; the caller sends them.</summary>
    public byte[] BuildAckPacket(int ackedPacketId)
    {
        int packetId = AllocPacketId();
        var w = new BitWriter();
        w.WriteInt((uint)(packetId & (MaxPacketId - 1)), MaxPacketId);
        w.WriteBit(true);                                     // IsAck = 1
        w.WriteInt((uint)(ackedPacketId & (MaxPacketId - 1)), MaxPacketId);
        w.WriteBit(true);                                     // terminator (ToArray zero-pads)
        return w.ToArray();
    }

    /// <summary>Encode a keepalive: PacketId, then the end-of-packet terminator,
    /// no records. This is exactly the form the client itself sends every
    /// <c>KeepAliveTime=0.2</c> s once it has nothing else to say (m4 7o(8)
    /// capture datagram <c>E7 40</c> = PacketId 231 + the
    /// terminator bit), and <c>ReceivedPacket</c>'s record loop simply runs zero
    /// times on it (<c>wire-format.md</c> §5). Not retained. Without it the client
    /// drops us <c>ConnectionTimeout=45.0</c> s after our last packet.</summary>
    public byte[] BuildKeepAlivePacket()
    {
        int packetId = AllocPacketId();
        var w = new BitWriter();
        w.WriteInt((uint)(packetId & (MaxPacketId - 1)), MaxPacketId);
        w.WriteBit(true);                                     // terminator (ToArray zero-pads)
        return w.ToArray();
    }

    /// <summary>
    /// Process one incoming ACK record (the id of one of <b>our</b> packets the
    /// remote received). Faithful to the ack branch of
    /// <c>UNetConnection::ReceivedPacket</c>: gap → NAK + lost-count, then the
    /// per-channel ack sweep and contiguous release.
    /// </summary>
    public void OnAck(int ackPacketId)
    {
        int full = MakeRelative(ackPacketId, OutAckPacketId, MaxPacketId);

        if (OutAckPacketId < full)
        {
            int p = OutAckPacketId;
            while (++p < full)
            {
                ReceivedNak(p);
                OutPacketsLost++;
            }
            OutAckPacketId = full;
        }

        foreach (var ch in _channels.Values)
        {
            foreach (var rec in ch.OutRec)
            {
                if (rec.PacketId == full)
                {
                    rec.Acked = true;
                    if (rec.Bunch.BOpen)
                        ch.OpenAcked = true;
                }
            }
            if (ch.OpenPacketId == full)
                ch.OpenAcked = true;
            ch.ReceivedAcks();
        }
    }

    /// <summary>Re-send every retained bunch that has been unacked for at least
    /// <paramref name="timeoutMs"/>. Mirrors the client's ~1 s retransmit; call
    /// from the host when a receive times out. <paramref name="maxResends"/> caps
    /// how many times one bunch is retried before it is given up on (kept on the
    /// list but no longer resent) so a permanently dead client doesn't spin.</summary>
    public void ResendTimedOut(long timeoutMs, int maxResends = 8)
    {
        long now = Environment.TickCount64;
        foreach (var ch in _channels.Values)
            foreach (var rec in ch.OutRec)
            {
                if (rec.Acked || rec.Resends >= maxResends)
                    continue;
                if (now - rec.SentAtMs < timeoutMs)
                    continue;
                Resend(ch, rec, "timeout");
            }
    }

    /// <summary>NAK handling for one lost packet id. UE3's
    /// <c>UNetConnection::ReceivedNak</c> walks every open channel and calls
    /// <c>UChannel::ReceivedNak</c>, which re-sends each matching retained bunch.</summary>
    private void ReceivedNak(int nakPacketId)
    {
        foreach (var ch in _channels.Values)
            foreach (var rec in ch.OutRec)
                if (!rec.Acked && rec.PacketId == nakPacketId)
                    Resend(ch, rec, "nak");
    }

    private void Resend(NetChannel ch, OutBunchRecord rec, string why)
    {
        int packetId = EmitPacket(rec.Bunch);
        rec.PacketId = packetId;
        rec.SentAtMs = Environment.TickCount64;
        rec.Resends++;
        if (rec.Bunch.BOpen)
            ch.OpenPacketId = packetId;
        OnResend?.Invoke(ch, rec, why);
    }

    /// <summary>Serialize <paramref name="bunch"/> into its own packet and hand it
    /// to <see cref="SendPacket"/>. Returns the packet id used (unbounded form).</summary>
    private int EmitPacket(OutBunch bunch)
    {
        int packetId = AllocPacketId();
        var w = new BitWriter();
        w.WriteInt((uint)(packetId & (MaxPacketId - 1)), MaxPacketId);
        bunch.WriteTo(w);
        w.WriteBit(true);                                     // end-of-packet terminator
        SendPacket?.Invoke(w.ToArray());
        return packetId;
    }

    private int AllocPacketId() => _outPacketId++;

    /// <summary>
    /// UE3's <c>UNetConnection::MakeRelative</c>: lift a wrapped 14-bit id back
    /// into the neighbourhood of <paramref name="reference"/> (the un-wrapped
    /// monotonic form), choosing the representative within ±<paramref name="max"/>/2.
    /// <paramref name="max"/> must be a power of two.
    /// </summary>
    public static int MakeRelative(int value, int reference, int max)
    {
        int delta = (value - reference) & (max - 1);
        if (delta >= max / 2)
            delta -= max;
        return reference + delta;
    }
}
