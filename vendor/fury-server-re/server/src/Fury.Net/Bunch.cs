namespace Fury.Net;

/// <summary>
/// UE3 channel types (<c>EChannelType</c>). Written in the bunch header with
/// <c>Int(8)</c>, present only when <c>bReliable || bOpen</c>.
///
/// This is the field milestone 2 mis-derived as "bHasPackageMap + 2 reserved
/// bits". <c>Int(1, 8)</c> LSB-first is <c>1,0,0</c> — identical to the old
/// "bHasPackageMap=1, reserved=00" — which is why channel-0 encoding was
/// accidentally correct. <b>Actor channels must send <c>Actor</c> (2).</b>
/// Source: RE of <c>UNetConnection::ReceivedPacket</c> in Fury.exe build 35256,
/// <c>research/phase3/re/wire-format.md</c> §6.
/// </summary>
public enum ChannelType : uint
{
    None = 0,
    Control = 1,
    Actor = 2,
    File = 3,
    Voice = 4,
}

/// <summary>
/// One outgoing bunch: header fields plus a payload the caller fills bit-by-bit
/// via <see cref="Data"/>, serialized into a packet writer by <see cref="WriteTo"/>.
///
/// Header layout, CONFIRMED from the read side of
/// <c>UNetConnection::ReceivedPacket</c> in Fury.exe build 35256
/// (<c>research/phase3/re/wire-format.md</c> §6):
///
/// <code>
///   IsAck         1 bit = 0
///   bControl      1 bit = bOpen | bClose
///     bOpen       1 bit                 (only if bControl)
///     bClose      1 bit                 (only if bControl)
///   bReliable     1 bit
///   ChIndex       Int(1023)             MAX_CHANNELS
///   ChSequence    Int(1024)             (only if bReliable)
///   ChType        Int(8)                (only if bReliable || bOpen)
///   BunchDataBits Int(MaxPacket*8)      MaxPacket = 512 -> Int(4096)
///   payload       BunchDataBits bits
/// </code>
///
/// This build has <b>no <c>bPartial</c> bit and no fragmentation</b>:
/// <c>FOutBunch</c>'s ctor caps the writer at <c>MaxPacket*8 - 81</c> bits and
/// <c>UChannel::SendBunch</c> drops the connection on overflow. A payload that
/// would exceed <see cref="MaxPayloadBits"/> must be split into multiple bunches
/// by the caller (property handles are self-describing, so a property block can
/// stop and resume in the next bunch).
/// </summary>
public sealed class OutBunch
{
    public const uint MaxChannels = 1023;      // MAX_CHANNELS (ranged int ceiling)
    public const uint MaxChSequence = 1024;    // MAX_CHSEQUENCE
    public const uint MaxChType = 8;           // EChannelType count (ranged int ceiling)
    public const uint MaxPacketBytes = 512;    // Connection->MaxPacket
    public const uint MaxBunchDataBits = MaxPacketBytes * 8; // 4096, the BunchDataBits Int() ceiling

    /// <summary>Hard payload cap. <c>FOutBunch</c> caps its writer at
    /// <c>MaxPacket*8 - 81</c> bits (~4015); <c>SendBunch</c> bails past it.</summary>
    public const int MaxPayloadBits = (int)MaxPacketBytes * 8 - 81;

    public int ChIndex { get; init; }
    public ChannelType ChType { get; init; } = ChannelType.Control;
    public bool BOpen { get; init; }
    public bool BClose { get; init; }
    public bool BReliable { get; init; } = true;

    /// <summary>Reliable sequence for this channel. Set by the channel/connection
    /// when <see cref="BReliable"/>; ignored otherwise.</summary>
    public uint ChSequence { get; set; }

    /// <summary>The bunch payload. Fill it before calling <see cref="WriteTo"/>.</summary>
    public BitWriter Data { get; } = new();

    public int DataBits => Data.BitLength;

    /// <summary>Serialize this bunch (header + payload) into <paramref name="w"/>,
    /// which already holds the packet's PacketId. Does <b>not</b> write the
    /// end-of-packet terminator — the packet builder does that after its last bunch.</summary>
    public void WriteTo(BitWriter w)
    {
        int dataBits = Data.BitLength;
        if ((uint)ChIndex >= MaxChannels)
            throw new InvalidOperationException($"ChIndex {ChIndex} >= MAX_CHANNELS ({MaxChannels})");
        if (dataBits > MaxPayloadBits)
            throw new InvalidOperationException(
                $"bunch payload {dataBits} bits exceeds the {MaxPayloadBits}-bit cap; "
                + "this build has no partial bunches — split before here");

        bool bControl = BOpen || BClose;
        w.WriteBit(false);                       // IsAck = 0 -> this record is a bunch
        w.WriteBit(bControl);
        if (bControl)
        {
            w.WriteBit(BOpen);
            w.WriteBit(BClose);
        }
        w.WriteBit(BReliable);
        w.WriteInt((uint)ChIndex, MaxChannels);
        if (BReliable)
            w.WriteInt(ChSequence, MaxChSequence);
        if (BReliable || BOpen)
            w.WriteInt((uint)ChType, MaxChType);
        w.WriteInt((uint)dataBits, MaxBunchDataBits);
        w.Append(Data);
    }
}
