namespace Fury.Net;

/// <summary>
/// UE3 <c>ENetRole</c> (<c>Engine/Actor.uc:40</c>). The four meaningful values;
/// UnrealScript's compiler also appends a <c>ROLE_MAX</c> sentinel, so the
/// enum's <c>NumEnums()</c> — and therefore the on-wire bit width of a
/// <c>Role</c> / <c>RemoteRole</c> property, <c>appCeilLogTwo(NumEnums() - 1)</c>
/// (<c>wire-format.md</c> §2.2; the <c>- 1</c> drops <c>ROLE_MAX</c> from the
/// width, confirmed by disassembly m4 7o(11) seventeenth pass) — must be read
/// from the shipped package, not assumed here (the no-guess rule).
/// <see cref="Fury.Packages.ActorReplicator"/> takes that count from
/// <c>ScriptPackageSet</c>.
/// </summary>
public enum ENetRole : byte
{
    None = 0,
    SimulatedProxy = 1,
    AutonomousProxy = 2,
    Authority = 3,
}

/// <summary>UE3 <c>Actor.EPhysics</c> (<c>Engine/Actor.uc:23</c>), decompiled
/// ground truth — not a guess (the no-guess rule). Same caveat as
/// <see cref="ENetRole"/>: the compiler appends a <c>PHYS_MAX</c> sentinel not
/// listed here, so the wire width still comes from the package's own
/// <c>NumEnums()</c>, not from this enum's member count.</summary>
public enum EPhysics : byte
{
    None = 0,
    Walking = 1,
    Falling = 2,
    Swimming = 3,
    Flying = 4,
    Rotating = 5,
    Projectile = 6,
    Interpolating = 7,
    Spider = 8,
    Ladder = 9,
    RigidBody = 10,
    Unused = 11,
}

/// <summary>
/// One replicated property value, already resolved to the wire form UE3 picks by
/// property type (<c>UProperty::NetSerializeItem</c>, <c>UProperty::vftable+0x134</c>,
/// dispatched in <c>research/phase3/re/wire-format.md</c> §2.2 + the two
/// compressed struct forms in §1). This is the "which of §2.2's forms is this
/// property" decision that milestone-4 build step 5
/// (<see cref="ValueSerializer"/>) explicitly left to step 6.
///
/// <para><see cref="Fury.Packages.ActorReplicator"/> writes, per replicated
/// property whose <c>replication{}</c> condition passes:
/// <c>Handle Int(ClassCache.GetMaxIndex())</c>, then a 1-byte element index iff
/// the property is a static array (<c>ArrayDim != 1</c>), then
/// <see cref="Write"/>.</para>
/// </summary>
public abstract record RepValue
{
    /// <summary>Emit just this value's bits (no handle, no element index — the
    /// replicator writes those).</summary>
    public abstract void Write(BitWriter w);

    /// <summary>Bit length this value serializes to, computed by writing it into a
    /// throwaway <see cref="BitWriter"/>. Used to pack property items into bunches
    /// without exceeding the no-partial-bunch payload cap.</summary>
    public int BitLength()
    {
        var w = new BitWriter();
        Write(w);
        return w.BitLength;
    }

    /// <summary><c>bool</c> — one inline bit.</summary>
    public sealed record BoolValue(bool Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteBool(w, Value);
    }

    /// <summary>A plain <c>byte</c> property — 8 inline bits.</summary>
    public sealed record ByteValue(byte Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteByte(w, Value);
    }

    /// <summary>A <c>byte</c> property backed by an <c>enum</c> —
    /// <c>appCeilLogTwo(numEnums - 1)</c> inline bits. <paramref name="NumEnums"/>
    /// is the enum's real <c>NumEnums()</c> from the package (the no-guess rule).</summary>
    public sealed record EnumValue(int Value, int NumEnums) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteEnum(w, Value, NumEnums);
    }

    /// <summary><c>int</c> — 4 little-endian bytes.</summary>
    public sealed record IntValue(int Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteInt32(w, Value);
    }

    /// <summary><c>float</c> — 4 little-endian bytes IEEE-754.</summary>
    public sealed record FloatValue(float Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteFloat(w, Value);
    }

    /// <summary><c>double</c> — 8 little-endian bytes IEEE-754, confirmed m4
    /// 7o(11) (<c>UDoubleProperty::NetSerializeItem</c>, same shape as <c>float</c>
    /// with the byte count widened to 8). First use: <c>ClientSetServerTime</c>'s
    /// <c>newServerTimeSeconds</c> (<c>GODynamicPlayerController.uc:846</c>).</summary>
    public sealed record DoubleValue(double Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteDouble(w, Value);
    }

    /// <summary><c>string</c> — UE3 <c>FString</c> (signed length prefix, ANSI or
    /// UTF-16).</summary>
    public sealed record StringValue(string Value) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteFString(w, Value);
    }

    /// <summary>An <c>object</c> / <c>class</c> / <c>component</c> reference — the
    /// package-map wire codec (<c>wire-format.md</c> §4). The caller chooses the
    /// <see cref="ObjectRef"/> form: a dynamic actor is a channel ref (and only
    /// resolvable once that actor's channel is open + acked), everything else is a
    /// flat net index, unmapped is <see cref="ObjectRef.Null"/>.</summary>
    public sealed record ObjectValue(ObjectRef Ref) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteObject(w, Ref);
    }

    /// <summary>A <c>Vector</c> struct — <c>FVector::SerializeCompressed</c>
    /// (truncates to whole Unreal units).</summary>
    public sealed record VectorValue(float X, float Y, float Z) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteVectorCompressed(w, X, Y, Z);
    }

    /// <summary>A <c>Rotator</c> struct — <c>FRotator::SerializeCompressed</c>
    /// (present-bit + high byte per axis).</summary>
    public sealed record RotatorValue(int Pitch, int Yaw, int Roll) : RepValue
    {
        public override void Write(BitWriter w) => ValueSerializer.WriteRotatorCompressed(w, Pitch, Yaw, Roll);
    }

    /// <summary>Any other struct — the recursive, flat fallback: member values
    /// back to back in <c>Children</c> order, <b>no handles, no length, no
    /// terminator</b> (<c>wire-format.md</c> §2.2). The member sequence is fixed
    /// by the struct definition; the caller supplies it in that order.</summary>
    public sealed record StructValue(IReadOnlyList<RepValue> Members) : RepValue
    {
        public override void Write(BitWriter w)
        {
            foreach (var m in Members)
                m.Write(w);
        }
    }

    /// <summary>A static-array <b>RPC parameter</b> (<c>int entry[64]</c>): every
    /// element back to back, no element bytes. The receiver reads the whole
    /// <c>ArrayDim</c> run under one presence bit (<c>ReceivedBunch</c> RPC branch,
    /// <c>wire-format.md</c> RPC bunches, m4 7o(10)). A static-array
    /// <i>property</i> is different: one handle + element byte per element.</summary>
    public sealed record StaticArrayValue(IReadOnlyList<RepValue> Elements) : RepValue
    {
        public override void Write(BitWriter w)
        {
            foreach (var e in Elements)
                e.Write(w);
        }
    }

    /// <summary>A <c>var array&lt;T&gt;</c> value — this build writes <b>nothing</b>
    /// (<c>UArrayProperty::NetSerializeItem</c> is a <c>return 1;</c> stub,
    /// <c>wire-format.md</c> §2.2), so the property contributes only its handle to
    /// the bunch. None of the milestone-4 classes has one; kept for completeness
    /// and flagged loudly at the call site.</summary>
    public sealed record DynArrayValue() : RepValue
    {
        public override void Write(BitWriter w) { _ = w; }
    }

    // --- convenience factories --------------------------------------------

    /// <summary>A <c>Role</c> / <c>RemoteRole</c> value. <paramref name="numEnums"/>
    /// is <c>ENetRole.NumEnums()</c> from the package (the no-guess rule).</summary>
    public static RepValue NetRole(ENetRole role, int numEnums) => new EnumValue((int)role, numEnums);

    /// <summary>An <c>Actor.Physics</c> value. <paramref name="numEnums"/> is
    /// <c>EPhysics.NumEnums()</c> from the package (the no-guess rule).</summary>
    public static RepValue Physics(EPhysics physics, int numEnums) => new EnumValue((int)physics, numEnums);
}
