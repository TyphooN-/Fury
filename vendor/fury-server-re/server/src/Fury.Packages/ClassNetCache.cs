namespace Fury.Packages;

/// <summary>Whether a <see cref="NetFieldEntry"/> is a replicated property or a
/// replicated (RPC) function — both share one handle space
/// (<c>wire-format.md</c> §2.1 / §6).</summary>
public enum NetFieldKind
{
    Property,
    Function,
}

/// <summary>
/// One entry in a class's replication handle space — the C# equivalent of UE3's
/// <c>FFieldNetCache { UField* Field; INT FieldNetIndex; INT ConditionIndex; }</c>.
///
/// <see cref="Handle"/> is what goes on the wire as
/// <c>Int(ClassCache-&gt;GetMaxIndex())</c> in front of each replicated value
/// (<c>wire-format.md</c> §2 / §2.1).
/// </summary>
/// <param name="Handle">The field net index: <c>FieldsBase(owner) + position</c>
///   within the owning class's own net-field list.</param>
/// <param name="Name">The field's name.</param>
/// <param name="OwnerClass">The class that declares it (handles are grouped by
///   declaring class, root-first).</param>
/// <param name="Kind">Property or function.</param>
/// <param name="TypeName">For a property, the UELib property class
///   (<c>UIntProperty</c>, <c>UStructProperty</c>, …); for a function,
///   <c>"function"</c>.</param>
/// <param name="ArrayDim">Static-array dimension — <c>1</c> for a scalar. When
///   <c>&gt; 1</c> the wire form carries a 1-byte element index before the value
///   (<c>wire-format.md</c> §2).</param>
/// <param name="Reliable">Property: has <c>CPF_Net</c> (always true here).
///   Function: has <c>FUNC_NetReliable</c>.</param>
/// <param name="IsDynamicArray"><c>true</c> for a <c>var array&lt;T&gt;</c> —
///   this build's <c>UArrayProperty::NetSerializeItem</c> is a <c>return 1;</c>
///   stub, so such a field puts a handle on the wire and <b>zero</b> value bits
///   (<c>wire-format.md</c> §2.2). Loudly flagged because it silently
///   desynchronises a bunch if the encoder writes anything for it.</param>
public sealed record NetFieldEntry(
    int Handle,
    string Name,
    string OwnerClass,
    NetFieldKind Kind,
    string TypeName,
    int ArrayDim,
    bool Reliable,
    bool IsDynamicArray);

/// <summary>
/// The replication <b>handle space</b> for one class — a reimplementation of UE3's
/// <c>FClassNetCache</c> (built by <c>UPackageMap::GetClassNetCache</c>,
/// <c>FUN_10d7ea40</c>) and <c>FClassNetCache::GetFromIndex</c> (<c>FUN_10b40530</c>).
/// Milestone 4 step 4 (<c>research/phase3/README.md</c>, <c>wire-format.md</c> §2.1).
///
/// <para>Each class owns the half-open handle range
/// <c>[FieldsBase, GetMaxIndex())</c>; <see cref="FieldsBase"/> is the parent's
/// <see cref="GetMaxIndex"/>, so walking the chain root-first lays every class's
/// fields end to end. A replicated property and a replicated (no-super) function
/// share the one space, in the order UE3's <c>TFieldIterator&lt;UField&gt;</c>
/// visits the class's own <c>Children</c> chain — which is the physical order the
/// UELib fork's <c>EnumerateFields()</c> reproduces (see
/// <see cref="ScriptPackageSet.GetClassNetCache"/> for the ordering note and the
/// residual open question, the no-guess rule).</para>
///
/// <para><b>m4 step 7o(3):</b> the native builder is <c>UClass::Link</c>
/// (<c>FUN_10D5D0B0</c>, <c>UStruct</c>'s vtable <c>+0x124</c>) — RE'd at the
/// instruction level and confirmed to do exactly this: one pass over the class's
/// own <c>Children</c> (head <c>UStruct+0x4C</c>, next-link <c>UField+0x40</c>),
/// no second pass, no sort. Also confirmed there: <c>CPF_Net = 0x00000020</c>
/// (not <c>0x2000</c> — that bit is <c>PropertyFlagsLO.Transient</c> in UELib's
/// table; UELib's own default flag table already has the right value) and
/// <c>FUNC_Net = 0x00000040</c> tested as a byte at <c>UFunction+0x8C</c>. The
/// live-probe calibration (<c>wire-format.md</c> §2.1) still does not confirm
/// end to end, so something upstream of this class (an earlier class's
/// <c>FieldsBase</c>) or in <c>EnumerateFields()</c>'s fidelity is still
/// suspect — not this ordering rule.</para>
///
/// <para><b>m4 step 7o(4):</b> a hand check of this class's handles against the
/// decompiled <c>.uc</c> text (which reads well as an independent source) turned
/// out not to be one — the decompiler's own property/function ordering is
/// produced by the fork's <see cref="UStruct.EnumerateFields()"/>, the same
/// method this class calls. So <c>FieldsBase</c> accumulation has no bug
/// distinct from whatever <c>EnumerateFields()</c> itself does or doesn't get
/// right; the two were never separable candidates in this codebase.</para>
///
/// <para><b>m4 step 7o(5):</b> the actually-independent check — a parser
/// (<c>research/phase3/tools/parse_u.py</c>) that walks <c>Super</c>/
/// <c>NextField</c>/<c>Children</c> straight from <c>Engine.u</c>'s bytes,
/// importing nothing from this fork — is now built and run: <c>MATCH</c>, all
/// 90 <c>PlayerController</c> handle positions agree byte-for-byte, including
/// the two live handles from 7o(2)/(3) (33 = <c>ClientCommitMapChange</c>, 71 =
/// <c>Kismet_ClientPlaySound</c>). <see cref="ScriptPackageSet.GetClassNetCache"/>'s
/// ordering — and this class's — is confirmed correct against the file, not
/// just self-consistent. The handle-numbering thread is closed; whatever
/// explains the client sending those two handles on ch3 during the load-screen
/// flood is something else. Detail: <c>wire-format.md</c> §2.1's 7o(5) block.</para>
///
/// <para><b>m4 step 7o(8) — the above was wrong about order.</b> The retail
/// client's own caches, dumped live, number each class's fields in the
/// <b>reverse</b> of the serialized order 7o(3)-(5) checked; sizes and
/// <c>FieldsBase</c> were always right. <see cref="ScriptPackageSet.GetClassNetCache"/>
/// now reverses (0 mismatches vs <c>research/phase3/re/client-classcache-35256.txt</c>).</para>
/// </summary>
public sealed class ClassNetCache
{
    /// <summary>Name of the class this cache is for.</summary>
    public string ClassName { get; }

    /// <summary>The parent class's cache, or null at the root of the chain.</summary>
    public ClassNetCache? Super { get; }

    /// <summary><c>Super?.GetMaxIndex() ?? 0</c> — the first handle this class owns.</summary>
    public int FieldsBase { get; }

    /// <summary>This class's <b>own</b> replicated fields, in handle order
    /// (<c>Fields[i].Handle == FieldsBase + i</c>).</summary>
    public IReadOnlyList<NetFieldEntry> Fields { get; }

    public ClassNetCache(string className, ClassNetCache? super, IReadOnlyList<NetFieldEntry> fields)
    {
        ClassName = className;
        Super = super;
        FieldsBase = super?.GetMaxIndex() ?? 0;
        Fields = fields;
    }

    /// <summary>UE3 <c>FClassNetCache::GetMaxIndex()</c> —
    /// <c>FieldsBase + Fields.Num()</c>. This is the <c>Max</c> passed to
    /// <c>Int()</c> when (de)serializing a handle for an actor of this class
    /// (<c>wire-format.md</c> §2.1).</summary>
    public int GetMaxIndex() => FieldsBase + Fields.Count;

    /// <summary>UE3 <c>FClassNetCache::GetFromIndex(h)</c> — walk the super chain;
    /// a cache owns <c>[FieldsBase, FieldsBase + Fields.Count)</c>. Null if the
    /// handle is out of range for the whole chain.</summary>
    public NetFieldEntry? GetFromIndex(int handle)
    {
        if (handle < 0)
            return null;
        if (handle < FieldsBase)
            return Super?.GetFromIndex(handle);
        int local = handle - FieldsBase;
        return local < Fields.Count ? Fields[local] : null;
    }

    /// <summary>Lowest-to-highest handle across the whole chain (root class first).</summary>
    public IEnumerable<NetFieldEntry> AllFields()
    {
        if (Super != null)
            foreach (var f in Super.AllFields())
                yield return f;
        foreach (var f in Fields)
            yield return f;
    }

    /// <summary>The chain, root first.</summary>
    public IEnumerable<ClassNetCache> Chain()
    {
        var stack = new Stack<ClassNetCache>();
        for (ClassNetCache? c = this; c != null; c = c.Super)
            stack.Push(c);
        while (stack.Count > 0)
            yield return stack.Pop();
    }
}
