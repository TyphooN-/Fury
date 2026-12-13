namespace Fury.Net;

/// <summary>
/// One outgoing reliable bunch that has been sent and is still waiting for its
/// containing packet to be acked. Held on <see cref="NetChannel.OutRec"/> in send
/// order (= ChSequence order).
///
/// Mirrors UE3's <c>FOutBunch</c> retention: <c>UChannel::SendBunch</c> appends
/// the bunch to the channel's <c>OutRec</c> list, tagged with the
/// <c>PacketId</c> that <c>SendRawBunch</c> returned; the ack sweep in
/// <c>UNetConnection::ReceivedPacket</c> matches on that id, and
/// <c>UChannel::ReceivedNak</c> re-sends (keeping the original ChSequence, only
/// the packet id changes). Source: RE of Fury.exe build 35256,
/// <c>research/phase3/re/wire-format.md</c> §5, <c>function-map.md</c>
/// (<c>UChannel::SendBunch</c> <c>0x10B3CAD0</c>).
/// </summary>
public sealed class OutBunchRecord
{
    public required OutBunch Bunch { get; init; }

    /// <summary>Packet id this bunch was last sent in. Updated on every resend
    /// (NAK-driven or timed) so a later ack for the resent packet still matches.</summary>
    public int PacketId { get; set; }

    /// <summary>Set by the ack sweep once a packet carrying this bunch is acked.
    /// <see cref="NetChannel.ReceivedAcks"/> then releases it once every earlier
    /// bunch on the channel is acked too (contiguous, in ChSequence order).</summary>
    public bool Acked { get; set; }

    /// <summary><see cref="Environment.TickCount64"/> at the last send. Drives the
    /// timed retransmit that mirrors the client's observed ~1 s HELLO resend
    /// (step-1 capture).</summary>
    public long SentAtMs { get; set; }

    /// <summary>How many times this bunch has been put back on the wire.</summary>
    public int Resends { get; set; }
}

/// <summary>
/// Per-channel reliable-delivery state: the outgoing ChSequence counter, the
/// list of unacked reliable bunches, and the open-bunch ack flag.
///
/// UE3 field parallels (<c>function-map.md</c> "UActorChannel"): <see cref="OutReliable"/>
/// = <c>Connection->OutReliable[ChIndex]</c>, <see cref="OutRec"/> =
/// <c>UChannel+0x64</c>, <see cref="OpenAcked"/> = <c>UActorChannel+0x40</c> bit 0,
/// <see cref="OpenPacketId"/> = <c>UActorChannel+0x4C</c>.
/// </summary>
public sealed class NetChannel
{
    public NetChannel(int chIndex, ChannelType chType)
    {
        ChIndex = chIndex;
        ChType = chType;
    }

    public int ChIndex { get; }
    public ChannelType ChType { get; }

    /// <summary>Last ChSequence assigned on this channel. Pre-incremented per
    /// reliable bunch, so the first reliable bunch a side sends is sequence 1
    /// (matches the client's HELLO and our m2/m3 replies).</summary>
    public uint OutReliable { get; internal set; }

    /// <summary>True once the channel-open bunch has been acked. UE3's
    /// <c>UPackageMapLevel::SerializeObject</c> only reports an actor reference as
    /// resolvable when the referenced actor's channel <c>OpenAcked</c> is set
    /// (<c>wire-format.md</c> §4) — so m4 must gate <c>PlayerController.PRI</c> /
    /// <c>Pawn.Controller</c> writes on this.</summary>
    public bool OpenAcked { get; internal set; }

    /// <summary>Packet id the channel-open bunch went out in, or -1 if none / not
    /// yet sent. The ack sweep also sets <see cref="OpenAcked"/> when this id is
    /// acked, in case the open bunch has already been released from <see cref="OutRec"/>.</summary>
    public int OpenPacketId { get; internal set; } = -1;

    /// <summary>Unacked reliable bunches, oldest first (ChSequence order).</summary>
    internal readonly LinkedList<OutBunchRecord> OutRec = new();

    public int UnackedCount => OutRec.Count;

    /// <summary>Release every leading bunch that has been acked. UE3's
    /// <c>UChannel::ReceivedAcks</c> (<c>0x10B3C590</c>) pops the front of
    /// <c>OutRec</c> while <c>OutBunch->bReceivedAck</c> is set — reliable bunches
    /// leave the retry list strictly in order.</summary>
    internal void ReceivedAcks()
    {
        while (OutRec.First is { Value.Acked: true })
            OutRec.RemoveFirst();
    }
}
