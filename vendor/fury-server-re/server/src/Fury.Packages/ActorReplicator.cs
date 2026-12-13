using Fury.Net;

namespace Fury.Packages;

/// <summary>
/// One actor the server wants on a client's connection: its identity + spawn
/// info for the channel-open record, and the replicated property values it wants
/// on the wire. <see cref="ActorReplicator"/> turns this into bunches.
///
/// <para>The property set on the wire is exactly
/// <c>Values</c> ∪ <c>ArrayValues</c> <b>intersected with</b> the fields whose
/// <c>replication{}</c> condition passes under the <see cref="RepContext"/>. So
/// the caller controls the minimal bunch by only populating the values it wants
/// (and a condition can still drop one); it never has to enumerate a class's
/// whole replicated surface.</para>
/// </summary>
public sealed record ReplicatedActor
{
    /// <summary>The actor's class name (a <see cref="ClassNetCache"/> key).</summary>
    public required string ClassName { get; init; }

    /// <summary>Net-index reference to the actor's archetype / class-default
    /// object (<c>ScriptPackageSet.GetCdoIndex</c>). For a dynamic actor the
    /// client does <c>SpawnActor(Archetype-&gt;GetClass(), …, Archetype)</c>;
    /// there is no separate class field (<c>wire-format.md</c> §1).</summary>
    public required ObjectRef Archetype { get; init; }

    /// <summary>Dynamic actor: the open record carries a compressed
    /// <see cref="Location"/> (and, iff <see cref="BNetInitialRotation"/>, a
    /// compressed <see cref="Rotation"/>) right after the archetype ref. A
    /// static / level actor: the reference <i>is</i> the actor and nothing
    /// follows — set this false. The actor channel always spawns
    /// <c>bRemoteOwned</c>, so this is <c>true</c> for every actor milestone 4
    /// creates.</summary>
    public bool IsDynamic { get; init; } = true;

    public (float X, float Y, float Z) Location { get; init; }

    /// <summary><c>Archetype-&gt;bNetInitialRotation</c> — emit a compressed
    /// Rotation in the open record.</summary>
    public bool BNetInitialRotation { get; init; }

    public (int Pitch, int Yaw, int Roll) Rotation { get; init; }

    /// <summary>Scalar replicated property values by name (<c>ArrayDim == 1</c>).
    /// Each name must be a replicated property of <see cref="ClassName"/> or a
    /// super; the value's <see cref="RepValue"/> form must match the property's
    /// type (the caller's responsibility — e.g. an enum-backed <c>byte</c> needs
    /// <see cref="RepValue.EnumValue"/> with the real <c>NumEnums()</c> from
    /// <c>ScriptPackageSet.GetEnumValueCount</c>).</summary>
    public IReadOnlyDictionary<string, RepValue> Values { get; init; }
        = new Dictionary<string, RepValue>();

    /// <summary>Static-array replicated property values:
    /// name → (element index → value). Elements are written low index first,
    /// each preceded by its 1-byte index (<c>wire-format.md</c> §2).</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<int, RepValue>> ArrayValues { get; init; }
        = new Dictionary<string, IReadOnlyDictionary<int, RepValue>>();
}

/// <summary>One property on the wire: its handle, the (optional) static-array
/// element index, and the already-serialized bits (handle + element byte +
/// value). <see cref="Bits"/>'s <c>BitLength</c> is what the bunch packer counts.</summary>
public sealed class RepItem
{
    public required int Handle { get; init; }
    public required string Name { get; init; }
    public required int? Element { get; init; }
    public required RepValue Value { get; init; }
    public required BitWriter Bits { get; init; }

    public int BitLength => Bits.BitLength;

    public override string ToString() =>
        $"h{Handle} {Name}{(Element is int e ? $"[{e}]" : "")} = {Value.GetType().Name} ({BitLength}b)";
}

/// <summary>
/// The C# stand-in for <c>UActorChannel::ReplicateActor</c>
/// (<c>research/phase3/re/wire-format.md</c> §1–§3, Fury.exe <c>FUN_10b3ea70</c>)
/// — milestone-4 build step 6.
///
/// <para>Given one <see cref="ReplicatedActor"/>, its <see cref="ClassNetCache"/>
/// (step 4), a <see cref="RepContext"/> and an assigned actor-channel index, it
/// produces the reliable bunches for the actor's <b>initial</b> replication:</para>
/// <list type="number">
///   <item>the channel-open record (§1): the archetype object reference, then —
///     for a dynamic actor — <c>FVector::SerializeCompressed</c> Location and
///     optionally <c>FRotator::SerializeCompressed</c> Rotation;</item>
///   <item>the property block (§2): for every supplied value whose
///     <see cref="ReplicationConditions"/> predicate passes,
///     <c>Handle Int(ClassCache.GetMaxIndex())</c>, a 1-byte element index iff
///     the property is a static array, then the value bits (§2.2). No
///     terminator — the block ends with the bunch.</item>
/// </list>
///
/// <para>This build has no partial bunches (<c>wire-format.md</c> §6): the packer
/// splits the property block across several bunches at
/// <see cref="OutBunch.MaxPayloadBits"/>, never splitting a single property. The
/// first bunch is <c>bOpen</c>; the rest are continuation bunches on the same
/// channel. <c>ChSequence</c> is left 0 — <c>NetConnection.SendBunch</c> assigns
/// it at send time (step 7).</para>
///
/// <para><b>Not here</b>: choosing the channel index, opening channels in the
/// order GRI → PRI → PlayerController → Pawn, and gating a dynamic-actor
/// reference on the referenced channel's <c>OpenAcked</c> — that orchestration
/// is <see cref="ArenaSession"/> (step 7), which drives this class plus
/// <see cref="BuildUpdateBunches"/> for the deferred cross-actor refs.</para>
/// </summary>
public static class ActorReplicator
{
    /// <summary>Initial-open replication for one actor, as reliable bunches on
    /// <paramref name="chIndex"/> (see the class summary). The first bunch is
    /// <c>bOpen</c> and carries the channel-open record.</summary>
    public static IReadOnlyList<OutBunch> BuildInitialBunches(
        ReplicatedActor actor, ClassNetCache cache, RepContext ctx, int chIndex)
    {
        var open = BuildOpenRecord(actor);
        var items = BuildItems(actor, cache, ctx);
        return PackBunches(open, items, chIndex);
    }

    /// <summary>A property-only update for an already-open channel: no
    /// channel-open record, and <b>no</b> <c>bOpen</c> on any bunch. Milestone-4
    /// step 7 uses this to send a cross-actor reference
    /// (<c>PlayerController.PlayerReplicationInfo</c>, <c>Pawn.Controller</c>)
    /// once the referenced actor's channel is open + acked — <c>SerializeObject</c>
    /// only reports such a ref as resolvable then (<c>wire-format.md</c> §4).
    /// Returns an empty list when no supplied value passes its condition.</summary>
    public static IReadOnlyList<OutBunch> BuildUpdateBunches(
        ReplicatedActor actor, ClassNetCache cache, RepContext ctx, int chIndex)
    {
        var items = BuildItems(actor, cache, ctx);
        return PackBunches(open: null, items, chIndex);
    }

    /// <summary>
    /// One reliable RPC (replicated-function) call bunch on an already-open
    /// channel — the outbound half of <c>wire-format.md</c>'s RPC-bunches spec
    /// (marked <c>PROBABLE</c>, m4 step 6): <c>Handle Int(ClassCache.GetMaxIndex())</c>
    /// then each parameter's value bits back to back, in the function's declared
    /// parameter order (the caller's responsibility — same convention as
    /// <see cref="RepValue.StructValue"/>). No element byte: that is a
    /// static-array-<i>property</i> thing (<see cref="MakeItem"/>), not an
    /// RPC-parameter thing.
    ///
    /// <para>m4 step 7o(6): built to test the 7o(5) hypothesis that the client's
    /// load-screen ch3 flood is it retrying something it is blocked waiting on a
    /// reply to — send a real <c>ClientRestart(Pawn)</c> down the PC channel and
    /// see whether that clears it (<c>research/phase3/README.md</c>).</para>
    ///
    /// <para>m4 step 7o(10): every <b>non-bool</b> parameter is preceded by one
    /// presence bit (<c>ReceivedBunch</c> <c>0x10B3E0F0</c>: <c>UBoolProperty</c>
    /// cast flag <c>0x20000</c> clear → <c>ReadBit()</c>, skip the param on 0;
    /// Parms are <c>memset</c> 0 first). One bit per parameter, not per element.
    /// We always send 1: the receiver then reads the value, whatever it is.</para>
    /// </summary>
    public static OutBunch BuildFunctionCallBunch(
        string functionName, IReadOnlyList<RepValue> parameters, ClassNetCache cache, int chIndex)
    {
        var entry = cache.AllFields().FirstOrDefault(
                f => f.Kind == NetFieldKind.Function && f.Name == functionName)
            ?? throw new ArgumentException(
                $"'{functionName}' is not a replicated function of {cache.ClassName} or its supers "
                + "(check --classcache).", nameof(functionName));

        var bunch = new OutBunch
        {
            ChIndex = chIndex,
            ChType = ChannelType.Actor,
            BOpen = false,
            BReliable = entry.Reliable,
        };
        bunch.Data.WriteInt((uint)entry.Handle, (uint)cache.GetMaxIndex());
        foreach (var p in parameters)
        {
            if (p is not RepValue.BoolValue)
                bunch.Data.WriteBit(true);   // presence bit (7o(10))
            p.Write(bunch.Data);
        }

        if (bunch.Data.BitLength > OutBunch.MaxPayloadBits)
            throw new InvalidOperationException(
                $"'{functionName}' call serializes to {bunch.Data.BitLength} bits, over the "
                + $"{OutBunch.MaxPayloadBits}-bit cap; this build has no partial bunches (wire-format.md §6)");

        return bunch;
    }

    /// <summary>The channel-open record only (<c>wire-format.md</c> §1) — the
    /// archetype ref, then compressed Location [+ Rotation] for a dynamic
    /// actor.</summary>
    public static BitWriter BuildOpenRecord(ReplicatedActor actor)
    {
        var w = new BitWriter();
        PackageMap.WriteRef(w, actor.Archetype);
        if (actor.IsDynamic)
        {
            ValueSerializer.WriteVectorCompressed(w, actor.Location.X, actor.Location.Y, actor.Location.Z);
            if (actor.BNetInitialRotation)
                ValueSerializer.WriteRotatorCompressed(w, actor.Rotation.Pitch, actor.Rotation.Yaw, actor.Rotation.Roll);
        }
        return w;
    }

    /// <summary>The property <c>(handle, element?, value)</c> items in ascending
    /// handle order — the supplied values whose <c>replication{}</c> condition
    /// passes. Public for the <c>--replicate</c> diagnostic and the self-test.</summary>
    public static IReadOnlyList<RepItem> BuildItems(ReplicatedActor actor, ClassNetCache cache, RepContext ctx)
    {
        var propsByName = new Dictionary<string, NetFieldEntry>(StringComparer.Ordinal);
        foreach (var f in cache.AllFields())
            if (f.Kind == NetFieldKind.Property)
                propsByName[f.Name] = f;

        // Typo guard: every supplied value must name a real replicated property.
        foreach (var name in actor.Values.Keys.Concat(actor.ArrayValues.Keys))
            if (!propsByName.ContainsKey(name))
                throw new ArgumentException(
                    $"'{name}' is not a replicated property of {cache.ClassName} or its supers "
                    + "(check --classcache).", nameof(actor));

        int max = cache.GetMaxIndex();
        var items = new List<RepItem>();

        foreach (var f in cache.AllFields())
        {
            if (f.Kind != NetFieldKind.Property)
                continue;
            bool isArray = f.ArrayDim > 1;

            if (!isArray && actor.Values.TryGetValue(f.Name, out var scalar))
            {
                if (!ReplicationConditions.ShouldReplicate(f.OwnerClass, f.Name, ctx))
                    continue;
                GuardDynArray(f, scalar);
                items.Add(MakeItem(f, element: null, scalar, max));
            }
            else if (isArray && actor.ArrayValues.TryGetValue(f.Name, out var elems))
            {
                if (!ReplicationConditions.ShouldReplicate(f.OwnerClass, f.Name, ctx))
                    continue;
                foreach (var (element, value) in elems.OrderBy(kv => kv.Key))
                {
                    if (element < 0 || element >= f.ArrayDim)
                        throw new ArgumentOutOfRangeException(nameof(actor),
                            $"{f.Name}[{element}] is out of range (ArrayDim {f.ArrayDim})");
                    GuardDynArray(f, value);
                    items.Add(MakeItem(f, element, value, max));
                }
            }
        }
        return items;
    }

    private static RepItem MakeItem(NetFieldEntry f, int? element, RepValue value, int max)
    {
        var bits = new BitWriter();
        bits.WriteInt((uint)f.Handle, (uint)max);       // Handle Int(GetMaxIndex())
        if (element is int e)
            bits.WriteBits((uint)e, 8);                  // static-array element index
        value.Write(bits);                              // per-type value (§2.2)
        return new RepItem { Handle = f.Handle, Name = f.Name, Element = element, Value = value, Bits = bits };
    }

    private static void GuardDynArray(NetFieldEntry f, RepValue v)
    {
        if (f.IsDynamicArray && v is not RepValue.DynArrayValue)
            throw new ArgumentException(
                $"'{f.Name}' is a dynamic array<> — this build serializes no value bits for it "
                + "(wire-format.md §2.2). Use RepValue.DynArrayValue, or omit the property.");
    }

    /// <summary>Pack the open record (if any) + property items into reliable
    /// <c>ChType=Actor</c> bunches on <paramref name="chIndex"/>, split at
    /// <see cref="OutBunch.MaxPayloadBits"/> and never mid-property (§6). When
    /// <paramref name="open"/> is non-null the first bunch is <c>bOpen</c> and
    /// carries it; otherwise every bunch is a plain continuation
    /// (<see cref="BuildUpdateBunches"/>).</summary>
    private static IReadOnlyList<OutBunch> PackBunches(BitWriter? open, IReadOnlyList<RepItem> items, int chIndex)
    {
        if (open is null && items.Count == 0)
            return Array.Empty<OutBunch>();

        if (open is not null && open.BitLength > OutBunch.MaxPayloadBits)
            throw new InvalidOperationException(
                $"channel-open record alone is {open.BitLength} bits, over the "
                + $"{OutBunch.MaxPayloadBits}-bit bunch payload cap (wire-format.md §6)");

        var bunches = new List<OutBunch>();
        OutBunch Fresh(bool bOpen) => new()
        {
            ChIndex = chIndex,
            ChType = ChannelType.Actor,
            BOpen = bOpen,
            BReliable = true,
        };

        var current = Fresh(bOpen: open is not null);
        if (open is not null)
            current.Data.Append(open);

        foreach (var item in items)
        {
            if (item.BitLength > OutBunch.MaxPayloadBits)
                throw new InvalidOperationException(
                    $"property '{item.Name}' serializes to {item.BitLength} bits, over the "
                    + $"{OutBunch.MaxPayloadBits}-bit cap; this build has no partial bunches (wire-format.md §6)");

            if (current.Data.BitLength + item.BitLength > OutBunch.MaxPayloadBits)
            {
                bunches.Add(current);
                current = Fresh(bOpen: false);
            }
            current.Data.Append(item.Bits);
        }

        bunches.Add(current);
        return bunches;
    }
}
