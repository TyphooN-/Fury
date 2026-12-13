namespace Fury.Net;

/// <summary>
/// Per-type replicated-value serialization — the C# side of UE3's
/// <c>UProperty::NetSerializeItem</c> family (<c>UProperty::vftable+0x134</c>),
/// decoded in <c>research/phase3/re/wire-format.md</c> §2.2, plus the two
/// compressed struct forms from §1. Milestone 4 build step 5
/// (<c>research/phase3/README.md</c>).
///
/// <para>This layer is purely wire-level: every method takes an already-resolved
/// value (and, for an enum, its <c>NumEnums()</c> count). Mapping a class's
/// replicated <i>property</i> to the right call here — including reading each
/// enum's real <c>NumEnums()</c> from the package rather than assuming it
/// (the no-guess rule: UnrealScript enums carry an auto-appended <c>_MAX</c>
/// entry, native enums declared in C++ do not) — is the <c>ReplicateActor</c>
/// equivalent, step 6.</para>
///
/// <para>Not implemented here, and why:</para>
/// <list type="bullet">
///   <item><b>dynamic array</b> (<c>array&lt;T&gt;</c>): this build's
///     <c>UArrayProperty::NetSerializeItem</c> is a <c>return 1;</c> stub — a
///     handle on the wire and <b>zero</b> value bits. See
///     <see cref="WriteDynamicArray"/>.</item>
///   <item><b>interface</b>: <c>return 0;</c> — not serializable in this build.</item>
///   <item><b>delegate</b>: <c>Ar &lt;&lt; UObject*</c> then <c>Ar &lt;&lt; FName</c>;
///     <c>SerializeName</c> is not yet decoded and no m4 property uses one.</item>
///   <item><b>FName</b> value: via <c>UPackageMap::SerializeName</c>
///     (<c>FUN_10d7e890</c>), not decoded — no m4 initial-bunch property carries
///     an <c>FName</c> value.</item>
///   <item>the two exotic special-cased structs (FName index <c>0x5B</c> /
///     <c>0x63</c>): <c>PROBABLE</c> only in the decode, irrelevant to m4.</item>
/// </list>
/// </summary>
public static class ValueSerializer
{
    // --- §0 primitive --------------------------------------------------------

    /// <summary>
    /// UE3 <c>appCeilLogTwo</c> — the number of bits needed to represent
    /// <paramref name="arg"/> distinct values: <c>0</c> for 0 or 1, otherwise
    /// <c>floor(log2(arg - 1)) + 1</c>. This is the width of an enum-backed
    /// <c>byte</c> property on the wire (<c>wire-format.md</c> §2.2).
    /// </summary>
    public static int AppCeilLogTwo(uint arg)
    {
        if (arg <= 1)
            return 0;
        int bits = 0;
        for (uint v = arg - 1; v != 0; v >>= 1)
            bits++;
        return bits;
    }

    // --- scalars (§2.2) ----------------------------------------------------

    /// <summary><c>bool</c> — one inline bit.</summary>
    public static void WriteBool(BitWriter w, bool value) => w.WriteBit(value);
    public static bool ReadBool(BitReader r) => r.ReadBit();

    /// <summary>A plain <c>byte</c> property — 8 inline bits.</summary>
    public static void WriteByte(BitWriter w, byte value) => w.WriteBits(value, 8);
    public static byte ReadByte(BitReader r) => (byte)r.ReadBits(8);

    /// <summary>
    /// A <c>byte</c> property backed by an <c>enum</c> —
    /// <c>appCeilLogTwo(numEnums - 1)</c> inline bits (NOT a ranged <c>Int()</c>).
    /// <paramref name="numEnums"/> must be the enum's real <c>NumEnums()</c>,
    /// including any auto <c>_MAX</c> entry — read it from the package, do not
    /// assume it (the no-guess rule). The <c>- 1</c> is confirmed by disassembly
    /// (<c>FUN_10D86DC0</c>, <c>wire-format.md</c> §2.2, m4 7o(11) seventeenth
    /// pass): the client never widens the field to cover the <c>_MAX</c> sentinel
    /// itself, since UnrealScript never assigns it to a variable — only the
    /// <c>numEnums - 1</c> real values need to fit.
    /// </summary>
    public static void WriteEnum(BitWriter w, int value, int numEnums)
        => w.WriteBits((uint)value, AppCeilLogTwo((uint)Math.Max(0, numEnums - 1)));

    public static int ReadEnum(BitReader r, int numEnums)
        => (int)r.ReadBits(AppCeilLogTwo((uint)Math.Max(0, numEnums - 1)));

    /// <summary><c>int</c> — 4 little-endian bytes
    /// (<c>FArchive::ByteOrderSerialize(Data, 4)</c> on an LE host = 32 bits
    /// LSB-first).</summary>
    public static void WriteInt32(BitWriter w, int value) => w.WriteBits(unchecked((uint)value), 32);
    public static int ReadInt32(BitReader r) => unchecked((int)r.ReadBits(32));

    /// <summary><c>float</c> — 4 little-endian bytes IEEE-754 (same helper as
    /// <c>int</c>).</summary>
    public static void WriteFloat(BitWriter w, float value)
        => w.WriteBits(BitConverter.SingleToUInt32Bits(value), 32);
    public static float ReadFloat(BitReader r)
        => BitConverter.UInt32BitsToSingle(r.ReadBits(32));

    /// <summary>
    /// <c>double</c> — 8 little-endian bytes IEEE-754. Confirmed m4 7o(11):
    /// <c>UDoubleProperty::NetSerializeItem</c> (<c>FUN_10D961C0</c>, RTTI vtable
    /// <c>UDoubleProperty::vftable+0x134</c>) is byte-identical in shape to
    /// <c>UFloatProperty</c>'s (<c>FUN_10D88AB0</c>) and <c>UIntProperty</c>'s
    /// (<c>FUN_10D873C0</c>) — <c>MOV EAX, count; CALL FArchive::ByteOrderSerialize</c>
    /// — with the only difference the immediate: <c>0x8</c> instead of <c>0x4</c>.
    /// No downcast to a 4-byte float on the wire (<c>wire-format.md</c> §2.2).
    /// Written as two 32-bit halves (low word first) since <see cref="BitWriter"/>
    /// caps a single call at 32 bits; <c>ByteOrderSerialize</c> on an LE host is a
    /// straight copy, so this reproduces the same 8 bytes.
    /// </summary>
    public static void WriteDouble(BitWriter w, double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        w.WriteBits((uint)bits, 32);
        w.WriteBits((uint)(bits >> 32), 32);
    }

    public static double ReadDouble(BitReader r)
    {
        ulong lo = r.ReadBits(32);
        ulong hi = r.ReadBits(32);
        return BitConverter.UInt64BitsToDouble(lo | (hi << 32));
    }

    // --- FString (§2.2) ----------------------------------------------------

    /// <summary>
    /// UE3 <c>FString</c>: a signed <c>int32</c> length prefix then the
    /// characters including a trailing NUL. Length <c>&gt; 0</c> ⇒ ANSI (one
    /// byte/char), <c>&lt; 0</c> ⇒ UTF-16 (two bytes/char, count negated),
    /// <c>0</c> ⇒ empty. A string with any character above <c>0xFF</c> is
    /// written UTF-16, matching UE3's "fits in <c>ANSICHAR</c>" test.
    /// Mirrors <see cref="BitReader.ReadFString"/> and, for pure-ASCII input,
    /// produces the same bytes as <see cref="ControlChannel.EncodeFString"/>.
    /// </summary>
    public static void WriteFString(BitWriter w, string value)
    {
        if (value.Length == 0)
        {
            w.WriteBits(0, 32);
            return;
        }

        bool ansi = true;
        foreach (char c in value)
            if (c > 0xFF) { ansi = false; break; }

        if (ansi)
        {
            w.WriteBits((uint)(value.Length + 1), 32);   // + NUL
            foreach (char c in value)
                w.WriteBits((byte)c, 8);
            w.WriteBits(0, 8);
        }
        else
        {
            w.WriteBits(unchecked((uint)(-(value.Length + 1))), 32);
            foreach (char c in value)
                w.WriteBits(c, 16);
            w.WriteBits(0, 16);
        }
    }

    /// <summary>Read an <c>FString</c> — same convention as the writer;
    /// delegates to <see cref="BitReader.ReadFString"/>.</summary>
    public static string ReadFString(BitReader r) => r.ReadFString();

    // --- object reference (§2.2 / §4) -------------------------------------

    /// <summary>An <c>object</c> / <c>class</c> / <c>component</c> property —
    /// the package-map object reference (<see cref="PackageMap.WriteRef"/>).
    /// The caller decides the <see cref="ObjectRef"/> form (dynamic actor ⇒
    /// channel ref, everything else ⇒ net index, unmapped ⇒
    /// <see cref="ObjectRef.Null"/>).</summary>
    public static void WriteObject(BitWriter w, ObjectRef reference) => PackageMap.WriteRef(w, reference);
    public static ObjectRef ReadObject(BitReader r) => PackageMap.ReadRef(r);

    // --- compressed Vector / Rotator (§1) ------------------------------

    /// <summary>
    /// <c>FVector::SerializeCompressed</c> (<c>FUN_10b3c1c0</c>,
    /// <c>wire-format.md</c> §1): a 0..19 magnitude exponent as <c>Int(20)</c>,
    /// then each component as <c>(int)C + Bias</c> in <c>Int(Max)</c> with
    /// <c>Bias = 1 &lt;&lt; (exp + 1)</c> and <c>Max = 1 &lt;&lt; (exp + 2)</c>.
    /// <b>Positions are truncated to whole Unreal units</b> — sub-unit precision
    /// is lost, exactly as in the engine. Components whose magnitude exceeds
    /// <c>Bias</c> (only reachable past ~2^19 units) overflow the field, matching
    /// the engine's unchecked writer; arena player-start coordinates are far
    /// inside that.
    /// </summary>
    public static void WriteVectorCompressed(BitWriter w, float x, float y, float z)
    {
        int ix = (int)x, iy = (int)y, iz = (int)z;
        long maxAbs = Math.Max(Math.Abs((long)ix), Math.Max(Math.Abs((long)iy), Math.Abs((long)iz)));
        int exp = Math.Clamp(AppCeilLogTwo((uint)(1 + maxAbs)), 1, 20) - 1;
        w.WriteInt((uint)exp, 20);

        uint bias = 1u << (exp + 1);
        uint max = 1u << (exp + 2);
        w.WriteInt((uint)(ix + (int)bias), max);
        w.WriteInt((uint)(iy + (int)bias), max);
        w.WriteInt((uint)(iz + (int)bias), max);
    }

    public static (float X, float Y, float Z) ReadVectorCompressed(BitReader r)
    {
        int exp = (int)r.ReadInt(20);
        uint bias = 1u << (exp + 1);
        uint max = 1u << (exp + 2);
        float x = (int)r.ReadInt(max) - (int)bias;
        float y = (int)r.ReadInt(max) - (int)bias;
        float z = (int)r.ReadInt(max) - (int)bias;
        return (x, y, z);
    }

    /// <summary>
    /// <c>FRotator::SerializeCompressed</c> (<c>FUN_10b3c0c0</c>,
    /// <c>wire-format.md</c> §1): for Pitch, Yaw, Roll in order — one bit
    /// "high byte present", and if set the byte <c>(Angle &gt;&gt; 8)</c>. The
    /// low 8 bits of each angle are dropped (256 steps per turn); an absent
    /// component reads back as 0. Round-trips exactly only when each angle is in
    /// <c>[0, 0xFFFF]</c> with a zero low byte.
    /// </summary>
    public static void WriteRotatorCompressed(BitWriter w, int pitch, int yaw, int roll)
    {
        WriteAngle(w, pitch);
        WriteAngle(w, yaw);
        WriteAngle(w, roll);
    }

    public static (int Pitch, int Yaw, int Roll) ReadRotatorCompressed(BitReader r)
        => (ReadAngle(r), ReadAngle(r), ReadAngle(r));

    private static void WriteAngle(BitWriter w, int angle)
    {
        int hi = angle >> 8;                 // arithmetic shift, matching C INT
        if (hi != 0)
        {
            w.WriteBit(true);
            w.WriteBits((byte)hi, 8);        // (BYTE)(Angle >> 8)
        }
        else
        {
            w.WriteBit(false);
        }
    }

    private static int ReadAngle(BitReader r)
        => r.ReadBit() ? (int)(r.ReadBits(8) << 8) : 0;

    // --- structs (§2.2) --------------------------------------------------

    /// <summary>
    /// A struct with no special case (<c>UStructProperty::NetSerializeItem</c>
    /// fallback, <c>wire-format.md</c> §2.2): its members' values back to back in
    /// <c>Children</c> order — <b>no handles, no length, no terminator</b>. The
    /// member sequence is fixed by the struct definition and comes from package
    /// metadata (step 6); this helper only documents and sequences the writes.
    /// The read side composes directly from the same member order (no framing to
    /// skip), so there is no matching <c>ReadStruct</c>.
    /// </summary>
    public static void WriteStruct(BitWriter w, IEnumerable<Action<BitWriter>> memberWriters)
    {
        foreach (var write in memberWriters)
            write(w);
    }

    // --- dynamic array (§2.2) ------------------------------------------

    /// <summary>
    /// A <c>var array&lt;T&gt;</c> value: this build writes <b>nothing</b> —
    /// <c>UArrayProperty::NetSerializeItem</c> (<c>FUN_10d8c1f0</c>) is a
    /// <c>return 1;</c> stub, so such a field puts only its handle on the wire.
    /// Exposed as a named no-op so the encoder's intent is explicit at the call
    /// site rather than a silent "skip".
    /// </summary>
    public static void WriteDynamicArray(BitWriter w)
    {
        _ = w;   // intentionally empty — wire-format.md §2.2
    }
}
