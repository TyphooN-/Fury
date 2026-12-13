namespace Fury.Net;

/// <summary>
/// LSB-first bit reader over a byte buffer — the bit order UE3 networking uses
/// (`FBitReader`). Within each byte, bit 0 is the least-significant bit and is
/// consumed first. Verified against the Phase 3 step-1 captures
/// (research/phase3/tools/decode_capture.py uses the same convention).
/// </summary>
public sealed class BitReader
{
    private readonly ReadOnlyMemory<byte> _data;

    public BitReader(ReadOnlyMemory<byte> data) => _data = data;

    /// <summary>Bit cursor, in bits from the start of the buffer.</summary>
    public int BitPos { get; private set; }

    public int TotalBits => _data.Length * 8;
    public int BitsLeft => TotalBits - BitPos;

    public bool ReadBit()
    {
        if (BitPos >= TotalBits)
            throw new InvalidOperationException("BitReader overrun");
        int byteIndex = BitPos >> 3;
        int bitIndex = BitPos & 7;
        BitPos++;
        return ((_data.Span[byteIndex] >> bitIndex) & 1) != 0;
    }

    /// <summary>Read <paramref name="count"/> bits LSB-first into a uint (max 32).</summary>
    public uint ReadBits(int count)
    {
        if (count is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(count));
        uint value = 0;
        for (int i = 0; i < count; i++)
            if (ReadBit())
                value |= 1u << i;
        return value;
    }

    /// <summary>
    /// UE3 ranged int (<c>FBitReader::ReadInt(Max)</c>) — the exact mirror of
    /// <see cref="BitWriter.WriteInt"/>: consume bits for mask = 1, 2, 4, ...
    /// while <c>(soFar + mask) &lt; max</c>. Used for PacketId, ChIndex,
    /// ChSequence and BunchDataBits.
    /// </summary>
    public uint ReadInt(uint max)
    {
        uint value = 0;
        for (uint mask = 1; value + mask < max; mask <<= 1)
            if (ReadBit())
                value |= mask;
        return value;
    }

    /// <summary>
    /// UE3 <c>FString</c> as serialized in a bunch: int32 length prefix
    /// (LSB-first bits), positive =&gt; ANSI + NUL, negative =&gt; UTF-16 + NUL.
    /// Returns the string without its trailing NUL. The ANSI path decodes as
    /// Latin-1 (UE3 <c>ANSICHAR</c> is 8-bit), so it round-trips
    /// <see cref="ValueSerializer.WriteFString"/> for every byte; pure-ASCII
    /// text is unaffected.
    /// </summary>
    public string ReadFString()
    {
        int length = unchecked((int)ReadBits(32));
        if (length == 0)
            return string.Empty;

        if (length < 0)
        {
            int units = -length;
            var chars = new char[units];
            for (int i = 0; i < units; i++)
                chars[i] = (char)(ReadBits(16) & 0xFFFF);
            return new string(chars).TrimEnd('\0');
        }

        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)ReadBits(8);
        int nul = Array.IndexOf(bytes, (byte)0);
        return System.Text.Encoding.Latin1.GetString(bytes, 0, nul >= 0 ? nul : length);
    }

    public void Seek(int bitPos)
    {
        if (bitPos < 0 || bitPos > TotalBits)
            throw new ArgumentOutOfRangeException(nameof(bitPos));
        BitPos = bitPos;
    }

    /// <summary>
    /// Re-pack the remaining bits (from <paramref name="fromBit"/>) into bytes,
    /// LSB-first — the "try every alignment" helper the step-1 decoder uses to
    /// surface the control-channel ASCII while the exact bunch-header bit layout
    /// for this licensee build is still an open question (phase3 README, the no-guess rule).
    /// </summary>
    public byte[] RealignFrom(int fromBit)
    {
        int n = TotalBits - fromBit;
        var outBytes = new byte[(n + 7) / 8];
        for (int i = 0; i < n; i++)
        {
            int src = fromBit + i;
            bool bit = ((_data.Span[src >> 3] >> (src & 7)) & 1) != 0;
            if (bit)
                outBytes[i >> 3] |= (byte)(1 << (i & 7));
        }
        return outBytes;
    }
}
