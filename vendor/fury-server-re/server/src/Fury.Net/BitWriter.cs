namespace Fury.Net;

/// <summary>
/// LSB-first bit writer — the mirror of <see cref="BitReader"/> and the bit order
/// UE3 networking uses (<c>FBitWriter</c>). Within each byte, bit 0 is written
/// first. <see cref="WriteInt"/> reproduces UE3's ranged-int serialization
/// (<c>FBitWriter::WriteInt(Value, Max)</c>), which reads/writes only as many
/// low bits as <paramref name="max"/> needs.
///
/// Verified against the Phase 3 step-1 capture: encoding the client's own
/// <c>HELLO</c> bunch with this writer reproduces the captured 53 bytes
/// byte-for-byte (see <c>Fury.Net.Tests</c> / the --selftest path).
/// </summary>
public sealed class BitWriter
{
    private readonly List<byte> _bytes = new();
    private int _bitCount;

    /// <summary>Total bits written so far.</summary>
    public int BitLength => _bitCount;

    /// <summary>Read back one already-written bit (LSB-first within its byte).</summary>
    public bool GetBit(int index)
    {
        if ((uint)index >= (uint)_bitCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        return (_bytes[index >> 3] & (1 << (index & 7))) != 0;
    }

    /// <summary>Append every bit of <paramref name="other"/>, in order. Used to
    /// splice a bunch payload (built in its own writer) into a packet writer.</summary>
    public void Append(BitWriter other)
    {
        for (int i = 0; i < other._bitCount; i++)
            WriteBit(other.GetBit(i));
    }

    public void WriteBit(bool bit)
    {
        int byteIndex = _bitCount >> 3;
        if (byteIndex == _bytes.Count)
            _bytes.Add(0);
        if (bit)
            _bytes[byteIndex] |= (byte)(1 << (_bitCount & 7));
        _bitCount++;
    }

    public void WriteBit(int bit) => WriteBit((bit & 1) != 0);

    /// <summary>Write the low <paramref name="count"/> bits of <paramref name="value"/>, LSB-first.</summary>
    public void WriteBits(uint value, int count)
    {
        if (count is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(count));
        for (int i = 0; i < count; i++)
            WriteBit(((value >> i) & 1) != 0);
    }

    /// <summary>
    /// UE3 ranged int: emit bits for mask = 1, 2, 4, ... while
    /// <c>(soFar + mask) &lt; max</c> — exactly the loop
    /// <see cref="BitReader"/>-side <c>ReadInt</c> uses, so the two round-trip.
    /// </summary>
    public void WriteInt(uint value, uint max)
    {
        uint soFar = 0;
        for (uint mask = 1; soFar + mask < max; mask <<= 1)
        {
            bool bit = (value & mask) != 0;
            WriteBit(bit);
            if (bit)
                soFar |= mask;
        }
    }

    /// <summary>Bytes written so far, with the final partial byte zero-padded.</summary>
    public byte[] ToArray() => _bytes.ToArray();
}
