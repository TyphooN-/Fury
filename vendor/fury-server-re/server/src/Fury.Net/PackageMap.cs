namespace Fury.Net;

/// <summary>
/// A network object reference as it appears on the wire, per
/// <c>UPackageMapLevel::SerializeObject</c> (Fury.exe build 35256,
/// <c>FUN_1098cdb0</c>; spec <c>research/phase3/re/wire-format.md</c> §4).
///
/// Two forms:
/// <list type="bullet">
///   <item><b>net-index ref</b> — a flat 31-bit index into the cross-package
///     net-object space (<c>FPackageInfo.ObjectBase + UObject::NetIndex</c>).
///     Used for class-default objects, archetypes and static / level actors.</item>
///   <item><b>channel ref</b> — a 10-bit actor-channel index. Used for every
///     <i>dynamic</i> actor: the reference resolves client-side only once that
///     actor has its own open channel. <c>ChannelIndex == 0</c> is NULL.</item>
/// </list>
///
/// The channel-ref form is why milestone 4 opens channels in the order
/// GRI → PRI → PlayerController → Pawn: a dynamic-actor property such as
/// <c>PlayerController.PlayerReplicationInfo</c> or <c>Pawn.Controller</c> can
/// only go on the wire once the referenced actor's channel exists.
/// </summary>
public readonly record struct ObjectRef
{
    public bool IsChannelRef { get; private init; }

    /// <summary>Flat cross-package net index. Meaningful only when
    /// <see cref="IsChannelRef"/> is false.</summary>
    public uint NetIndex { get; private init; }

    /// <summary>Actor-channel index. Meaningful only when
    /// <see cref="IsChannelRef"/> is true; 0 == NULL.</summary>
    public uint ChannelIndex { get; private init; }

    /// <summary>The NULL reference: channel form, index 0. This is what the
    /// save path writes for an object the package map cannot index
    /// (<c>write bit 1; write Int(0, 0x3FF)</c>).</summary>
    public static ObjectRef Null => new() { IsChannelRef = true, ChannelIndex = 0 };

    public bool IsNull => IsChannelRef && ChannelIndex == 0;

    /// <summary>A flat net-index reference (CDO / archetype / static actor).</summary>
    public static ObjectRef FromNetIndex(uint netIndex)
    {
        if (netIndex >= PackageMap.NetIndexMax)
            throw new ArgumentOutOfRangeException(nameof(netIndex), netIndex,
                $"net index must be < {PackageMap.NetIndexMax} (31-bit field)");
        return new ObjectRef { IsChannelRef = false, NetIndex = netIndex };
    }

    /// <summary>An actor-channel reference (dynamic actor). Index 0 == NULL.</summary>
    public static ObjectRef FromChannel(uint channelIndex)
    {
        if (channelIndex >= PackageMap.ChannelIndexMax)
            throw new ArgumentOutOfRangeException(nameof(channelIndex), channelIndex,
                $"channel index must be < {PackageMap.ChannelIndexMax} (MAX_CHANNELS)");
        return new ObjectRef { IsChannelRef = true, ChannelIndex = channelIndex };
    }

    public override string ToString() =>
        IsNull ? "ObjectRef(NULL)"
        : IsChannelRef ? $"ObjectRef(ch #{ChannelIndex})"
        : $"ObjectRef(netidx {NetIndex})";
}

/// <summary>
/// The UE3 package map — object ↔ net-index resolution and the on-wire
/// object-reference encoding shared by every replicated object / class /
/// component property and by the actor channel-open record.
///
/// <b>This revision (milestone 4 step 3, part A):</b> the on-wire codec only
/// (<see cref="WriteRef"/> / <see cref="ReadRef"/>), transcribed bit-for-bit
/// from <c>UPackageMapLevel::SerializeObject</c> (<c>FUN_1098cdb0</c>,
/// <c>research/phase3/re/wire-format.md</c> §4). Verified by round-trip in the
/// <c>--selftest</c> path.
///
/// The index <i>space</i> is step 3 part B (see <c>research/phase3/README.md</c>):
/// <c>PackageList</c> order + per-package <c>ObjectBase</c> / <c>ObjectCount</c>
/// (<c>UPackageMap::Compute</c>, <c>FUN_10d7ee80</c> — <c>ObjectCount</c> is each
/// package's <c>Generations[gen-1].NetObjectCount</c>), plus a
/// <c>NetIndex ↔ object</c> table per package built with the Fury-aware UELib
/// fork. The rule that assigns <c>UObject::NetIndex</c> to each export is an
/// <b>open question</b> recorded there and is not guessed at in code
/// (the no-guess rule).
/// </summary>
public sealed class PackageMap
{
    /// <summary><c>Int()</c> ceiling for the flat net index: 2^31. Matches
    /// <c>UPackageMap::Compute</c>'s "Exceeded maximum of %u net serializable
    /// objects" cap (<c>0x80000000</c>) — a 31-bit field.</summary>
    public const uint NetIndexMax = 0x8000_0000u;

    /// <summary><c>Int()</c> ceiling for the actor-channel index: MAX_CHANNELS
    /// (1023) — the same ceiling the bunch header's <c>ChIndex</c> uses
    /// (<see cref="OutBunch.MaxChannels"/>).</summary>
    public const uint ChannelIndexMax = OutBunch.MaxChannels;

    /// <summary>
    /// Write an object reference — the save path of
    /// <c>FOutBunch::operator&lt;&lt;(UObject*&amp;)</c> → <c>SerializeObject</c>:
    /// <code>
    ///   bIsChannelRef  Bits(1)
    ///   if  bIsChannelRef:  ChIndex   Int(1023)     // 0 == NULL
    ///   else:               NetIndex  Int(2^31)
    /// </code>
    /// The <i>choice</i> of form for a given object — dynamic actor → channel
    /// ref, everything else → net index, unmapped → NULL (<see cref="ObjectRef.Null"/>)
    /// — is the caller's, and depends on the object model that lands in step 3B /
    /// the <c>ReplicateActor</c> equivalent (step 6).
    /// </summary>
    public static void WriteRef(BitWriter w, ObjectRef r)
    {
        w.WriteBit(r.IsChannelRef);
        if (r.IsChannelRef)
            w.WriteInt(r.ChannelIndex, ChannelIndexMax);
        else
            w.WriteInt(r.NetIndex, NetIndexMax);
    }

    /// <summary>
    /// Read an object reference — the load path of <c>SerializeObject</c>.
    /// Returns the raw wire value only. Resolving it to an object — net index
    /// via <c>IndexToObject</c>, channel index via
    /// <c>Connection.Channels[i].Actor</c> gated on
    /// <c>ChType == Actor &amp;&amp; !bClosing</c>, then the <c>IsA(class)</c>
    /// check that nulls a mismatch — is step 3B.
    /// </summary>
    public static ObjectRef ReadRef(BitReader r)
    {
        bool isChannelRef = r.ReadBit();
        return isChannelRef
            ? ObjectRef.FromChannel(r.ReadInt(ChannelIndexMax))
            : ObjectRef.FromNetIndex(r.ReadInt(NetIndexMax));
    }
}
