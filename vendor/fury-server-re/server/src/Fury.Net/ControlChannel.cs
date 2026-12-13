using System.Text;

namespace Fury.Net;

/// <summary>
/// Builds outgoing arena packets for channel 0 (the control channel).
///
/// The bunch-header layout lives in <see cref="OutBunch"/> now (milestone 4
/// generalised it for actor channels). It was first derived from the step-1
/// capture and verified by round-trip — re-encoding the client's own
/// <c>HELLO</c> reproduces the captured 53 bytes (<c>--selftest</c>) — then
/// corrected against Fury.exe (<c>research/phase3/re/wire-format.md</c> §6): the
/// 3 bits milestone 2 read as "bHasPackageMap + 2 reserved" are
/// <c>ChType Int(8)</c>, and <c>Int(1,8)</c> is <c>1,0,0</c>, so channel-0
/// output is byte-for-byte unchanged.
///
/// Packet framing added here: <c>PacketId WriteInt(id, 16384)</c> up front, and
/// the end-of-packet terminator (<c>1</c> bit + zero pad) after the last bunch.
/// The control-channel payload is one UE2 / early-UE3 text line
/// (<c>VERB KEY=VALUE ...</c>) serialized as an <c>FString</c>.
/// </summary>
public static class ControlChannel
{
    public const uint MaxPacketId = 16384;   // MAX_PACKETID

    /// <summary>
    /// Encode one packet carrying a single reliable text bunch on channel 0.
    /// </summary>
    /// <param name="packetId">This connection's outgoing PacketId.</param>
    /// <param name="chSequence">Reliable sequence for channel 0 (first server bunch = 1).</param>
    /// <param name="text">The control line, e.g. <c>"CHALLENGE NONCE=0 VER=2797 MINVER=2327"</c>. A NUL terminator is appended automatically.</param>
    /// <param name="bOpen">Set on the first bunch a side sends on the channel (the client set it on HELLO).</param>
    /// <param name="bClose">Set to tear the channel down.</param>
    public static byte[] BuildTextPacket(
        uint packetId, uint chSequence, string text, bool bOpen = true, bool bClose = false)
    {
        var bunch = new OutBunch
        {
            ChIndex = 0,
            ChType = ChannelType.Control,
            BOpen = bOpen,
            BClose = bClose,
            BReliable = true,
            ChSequence = chSequence,
        };
        foreach (byte b in EncodeFString(text))
            bunch.Data.WriteBits(b, 8);

        var w = new BitWriter();
        w.WriteInt(packetId, MaxPacketId);
        bunch.WriteTo(w);
        w.WriteBit(true);                        // end-of-packet terminator; ToArray() zero-pads
        return w.ToArray();
    }

    /// <summary>
    /// Encode a bare ack packet: PacketId, then <c>IsAck=1</c> + the acked id.
    /// Kept separate so the reply experiment can be run with or without acks.
    /// </summary>
    public static byte[] BuildAckPacket(uint packetId, uint ackedPacketId)
    {
        var w = new BitWriter();
        w.WriteInt(packetId, MaxPacketId);
        w.WriteBit(true);                        // IsAck = 1
        w.WriteInt(ackedPacketId, MaxPacketId);
        w.WriteBit(true);                        // end-of-packet marker
        return w.ToArray();
    }

    /// <summary>UE3 <c>FString</c>: int32 length (incl. NUL, positive = ANSI) then the bytes.</summary>
    public static byte[] EncodeFString(string text)
    {
        byte[] ansi = Encoding.ASCII.GetBytes(text);
        var buf = new byte[4 + ansi.Length + 1];
        int len = ansi.Length + 1;              // includes the NUL terminator
        buf[0] = (byte)(len & 0xff);
        buf[1] = (byte)((len >> 8) & 0xff);
        buf[2] = (byte)((len >> 16) & 0xff);
        buf[3] = (byte)((len >> 24) & 0xff);
        ansi.CopyTo(buf, 4);
        buf[^1] = 0;
        return buf;
    }
}
