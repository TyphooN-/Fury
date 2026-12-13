using System.Buffers.Binary;
using UELib;
using UELib.Core;
using UELib.Flags;

namespace Fury.Packages;

/// <summary>One package's slot in the replication <c>PackageList</c>:
/// <see cref="ObjectBase"/> is the running total of every earlier slot's
/// <see cref="ObjectCount"/>, so a flat net index is
/// <c>ObjectBase + UObject.NetIndex</c>.
///
/// <para><see cref="Guid"/> / <see cref="PackageFlags"/> / <see cref="FileSize"/>
/// are what the <c>USES VERSIONID=… PKG=… FLAGS=… SIZE=… GEN=…</c> control verb
/// carries to the client so it seeds the same <c>PackageList</c> the server
/// computed (<c>wire-format.md</c> §4; m4 step 7c). All are read straight
/// from the shipped <c>.u</c> the client also loads — not reconstructed.</para>
///
/// <para><b>7g:</b> the client's <c>VERSIONID</c> is a 5-dword / 40-hex value
/// <c>{ d0, FGuid.A..D }</c> — its parser (<c>FUN_10D30D80</c>) hard-gates on
/// <c>strlen == 40</c>, so the bare 32-hex <see cref="Guid"/> is silently
/// discarded and the package-version compare (<c>FUN_1091FFE0</c>) mismatches →
/// <c>error USES</c> → disconnect. <see cref="D0Version"/> / <see cref="D0PostGuid"/>
/// are the candidate leading dwords for the 7h fix (see
/// <c>PackageNegotiation.D0Mode</c>).</para></summary>
/// <param name="D0Version">Packed UE3 file version
/// <c>(LicenseeVersion &lt;&lt; 16) | FileVersion</c> — <c>0x00240197</c> for
/// every Fury build-35256 package. 7h <c>d0</c> candidate 1.</param>
/// <param name="D0PostGuid">The Fury-only 4-byte field that sits immediately
/// after the 16-byte package GUID in the <c>.u</c> header (D003 / Phase-2
/// B-spike; per-package, e.g. <c>Core 0x79BE8EC9</c>, <c>GOGame 0x78605B61</c>).
/// The UELib fork reads and discards it, so it is re-read from the file here. 7h
/// <c>d0</c> candidate 2; <c>0</c> if the header layout did not line up.</param>
public sealed record PackageSlice(
    int Slot, string Name, uint ObjectBase, uint ObjectCount, int Generations,
    string Guid, uint PackageFlags, long FileSize, uint D0Version, uint D0PostGuid);

/// <summary>
/// The replication package map's <b>index space</b>, built from the shipped
/// compiled script with the Fury-aware UELib fork — milestone 4 step 3B
/// (<c>research/phase3/README.md</c>). Reimplements <c>UPackageMap::Compute</c>
/// (<c>FUN_10d7ee80</c>) + <c>ObjectToIndex</c> / <c>IndexToObject</c>
/// (<c>FUN_10d7f560</c> / <c>FUN_10d7f660</c>).
///
/// Two things this build establishes (probe, 2026-09-08):
/// <list type="bullet">
///   <item><c>UObject.NetIndex</c> is a <b>serialized per-object field</b> the
///     fork reads directly — not a rule to reconstruct. It densely covers
///     <c>[0, NetObjectCount)</c> per package. For 9 of the 11 script packages it
///     equals the export-table index; <b>Engine</b> is a permutation of it, so
///     always read the field, never assume identity.</item>
///   <item><c>NetObjectCount == ExportCount</c> for every shipped (uncooked)
///     script package, and both generations carry the same count, so
///     <see cref="PackageSlice.ObjectCount"/> = <c>Generations[^1].NetObjectCount</c>.</item>
/// </list>
///
/// <b>Open</b> (the no-guess rule): the <see cref="DefaultOrder"/> below is the
/// order the m3 client CRC'd its packages in; whether the client's own
/// <c>PackageList</c> uses that order — or is server-driven via <c>USES</c> /
/// <c>HAVE</c> (<c>wire-format.md</c> §4) — is settled empirically once the
/// client accepts an actor bunch. Get the order wrong and every net-index ref
/// lands on the wrong object.
/// </summary>
public sealed class ScriptPackageSet : IDisposable
{
    /// <summary>The 11 packages the milestone-3 client CRC'd, in the order it
    /// listed them (<c>captures/m3-welcome/CRC_CHECKSUMS.txt</c>).</summary>
    public static readonly string[] DefaultOrder =
    {
        "Core", "Engine", "GameFramework", "FuryUI", "GOGame", "ServerFramework",
        "GOAnim", "GOEffect", "GOCLI", "GOGameType", "GOAI",
    };

    /// <summary>Matches <c>UPackageMap::Compute</c>'s "Exceeded maximum of %u net
    /// serializable objects" cap — the 31-bit net-index field ceiling.</summary>
    public const long NetIndexCeiling = 0x8000_0000L;

    private readonly Dictionary<string, UnrealPackage> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageSlice> _sliceByName = new(StringComparer.OrdinalIgnoreCase);

    // Class name -> the UClass export, across every loaded package (class names are
    // globally unique in UnrealScript). Built lazily so --packages stays cheap.
    private Dictionary<string, UClass>? _classIndex;
    private readonly Dictionary<string, ClassNetCache?> _netCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<PackageSlice> Slices { get; }
    public long TotalNetObjects { get; }

    /// <param name="scriptDir">The folder holding the compiled <c>*.u</c>
    /// (<c>GOGame/ScriptFinalRelease</c>).</param>
    /// <param name="order">PackageList order; defaults to <see cref="DefaultOrder"/>.</param>
    public ScriptPackageSet(string scriptDir, IReadOnlyList<string>? order = null)
    {
        order ??= DefaultOrder;
        var slices = new List<PackageSlice>(order.Count);
        long baseIndex = 0;

        for (int slot = 0; slot < order.Count; slot++)
        {
            string name = order[slot];
            string path = Path.Combine(scriptDir, name + ".u");
            if (!File.Exists(path))
                throw new FileNotFoundException($"script package '{name}' not found", path);

            var pkg = UnrealLoader.LoadPackage(path);
            pkg.InitializePackage(UnrealPackage.InitFlags.Construct
                | UnrealPackage.InitFlags.RegisterClasses
                | UnrealPackage.InitFlags.Link);
            _packages[name] = pkg;

            var gens = pkg.Summary.Generations;
            if (gens == null || gens.Count == 0)
                throw new InvalidDataException($"package '{name}' has no generation table — cannot size its net-index slice");

            // UPackageMap::Compute: ObjectCount = Generations[LocalGeneration-1].NetObjectCount,
            // clamped down to Generations[RemoteGeneration-1] when the remote generation
            // is older. On a loopback match both sides are the newest generation, so this
            // is just the last generation's count.
            uint objectCount = checked((uint)gens[gens.Count - 1].NetObjectCount);

            // USES metadata — read from the same file the client loaded.
            string guid = pkg.Summary.Guid.ToString();            // 32 upper-hex, no dashes (FGuid::String form)
            uint pkgFlags = (uint)pkg.Summary.PackageFlags;
            long fileSize = new FileInfo(path).Length;

            // 7h VERSIONID leading dword candidates (research/phase3/README.md 7g):
            //  1. packed UE3 file version — what the engine writes as one uint32.
            //  2. the Fury post-GUID field, re-read from the .u (the fork discards it).
            uint d0Version = pkg.Summary.Version | ((uint)pkg.Summary.LicenseeVersion << 16);
            uint d0PostGuid = ReadPostGuidField(path, pkg.Summary.Guid);

            var slice = new PackageSlice(
                slot, name, checked((uint)baseIndex), objectCount, gens.Count,
                guid, pkgFlags, fileSize, d0Version, d0PostGuid);
            slices.Add(slice);
            _sliceByName[name] = slice;

            baseIndex += objectCount;
            if (baseIndex > NetIndexCeiling)
                throw new InvalidOperationException(
                    $"PackageList exceeds the {NetIndexCeiling} net-serializable-object ceiling at '{name}'");
        }

        Slices = slices;
        TotalNetObjects = baseIndex;
    }

    /// <summary>
    /// Re-read the Fury-only <c>uint32</c> that sits immediately after the 16-byte
    /// package GUID in the <c>.u</c> header (D003 / Phase-2 B-spike). The UELib
    /// fork consumes and discards it, so the value is recovered straight from the
    /// file. Returns <c>0</c> if the header layout does not line up (never throws
    /// — this is a probe input, not load-critical).
    /// </summary>
    /// <remarks>
    /// v407 summary up to the field:
    /// <c>Tag(4) Version(4) TotalHeaderSize(4) FolderName(FString) PackageFlags(4)
    /// Name{Count,Offset}(8) Export{Count,Offset}(8) Import{Count,Offset}(8)
    /// Guid(16) [Fury] postGuid(4)</c>. No <c>DependsOffset</c> at 407. The
    /// computed GUID offset is cross-checked against the GUID the fork parsed
    /// before the field is read.
    /// </remarks>
    private static uint ReadPostGuidField(string path, UGuid parsedGuid)
    {
        var head = new byte[512];
        int n;
        using (var fs = File.OpenRead(path))
            n = fs.Read(head, 0, head.Length);
        var buf = head.AsSpan(0, n);

        if (buf.Length < 20)
            return 0;
        int folderLen = BinaryPrimitives.ReadInt32LittleEndian(buf[12..]);
        int folderBytes = folderLen >= 0 ? folderLen : -folderLen * 2;   // negative => UTF-16
        int guidOff = 16 + folderBytes + 4 /*PackageFlags*/ + 8 + 8 + 8; // + Name/Export/Import count+offset
        int fieldOff = guidOff + 16;
        if (folderBytes < 0 || fieldOff + 4 > buf.Length)
            return 0;

        Span<byte> expect = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(expect[..4], parsedGuid.A);
        BinaryPrimitives.WriteUInt32LittleEndian(expect[4..8], parsedGuid.B);
        BinaryPrimitives.WriteUInt32LittleEndian(expect[8..12], parsedGuid.C);
        BinaryPrimitives.WriteUInt32LittleEndian(expect[12..16], parsedGuid.D);
        if (!buf.Slice(guidOff, 16).SequenceEqual(expect))
            return 0;

        return BinaryPrimitives.ReadUInt32LittleEndian(buf[fieldOff..]);
    }

    /// <summary><c>UPackageMap::ObjectToIndex</c> — the flat 31-bit net index for
    /// an object identified by its package + <c>UObject.NetIndex</c>, or -1
    /// (<c>INDEX_NONE</c>) if it is out of that package's slice.</summary>
    public long ObjectToIndex(string packageName, int netIndex)
    {
        if (netIndex < 0 || !_sliceByName.TryGetValue(packageName, out var slice))
            return -1;
        if ((uint)netIndex >= slice.ObjectCount)
            return -1;
        return slice.ObjectBase + netIndex;
    }

    /// <summary><c>UPackageMap::IndexToObject</c> — which package + local
    /// <c>NetIndex</c> a flat index falls in, or null.</summary>
    public (string Package, int NetIndex)? IndexToObject(long flatIndex)
    {
        if (flatIndex < 0)
            return null;
        foreach (var slice in Slices)
            if (flatIndex >= slice.ObjectBase && flatIndex < slice.ObjectBase + slice.ObjectCount)
                return (slice.Name, (int)(flatIndex - slice.ObjectBase));
        return null;
    }

    /// <summary>Read <c>UObject.NetIndex</c> for a dotted object path within a
    /// package (e.g. <c>"GOPlayerReplicationInfo"</c>, or
    /// <c>"Default__GOPlayerReplicationInfo"</c> for the CDO). Null if not found
    /// or if the object could not be deserialized.</summary>
    public int? GetNetIndex(string packageName, string objectPath)
    {
        if (!_packages.TryGetValue(packageName, out var pkg))
            return null;

        var obj = pkg.FindObjectByGroup(objectPath);
        if (obj == null)
        {
            // FindObjectByGroup matches the leaf name against Objects; fall back to
            // a straight export-name scan for a bare name it did not resolve.
            foreach (var exp in pkg.Exports)
                if (string.Equals(exp.ObjectName, objectPath, StringComparison.OrdinalIgnoreCase))
                {
                    obj = exp.Object;
                    break;
                }
            if (obj == null)
                return null;
        }

        // BeginDeserializing() is what the fork's own CLI calls; it is [Obsolete] in
        // favour of Load<UObjectRecordStream>(), which is literally its body.
        try { obj.Load<UObjectRecordStream>(); }
        catch { /* some particle/UI defaultproperties still throw in the fork (D003) */ }
        return obj.NetIndex >= 0 ? obj.NetIndex : null;
    }

    /// <summary>The object's 0-based position in its package's export table
    /// (<c>UExportTableItem.Index</c>). This is what the client's
    /// <c>UPackageMap::IndexToObject</c> (<c>FUN_10D7F660</c>) actually indexes —
    /// it resolves a local net index positionally against
    /// <c>Linker-&gt;ExportMap</c> (the miss path calls
    /// <c>ULinkerLoad::CreateExport(local)</c> = <c>FUN_10D3C380</c>, which is
    /// <c>&amp;ExportMap[local]</c>) — as opposed to the serialized
    /// <see cref="UObject.NetIndex"/> field that <see cref="GetNetIndex"/>
    /// returns and that <see cref="ObjectToIndex"/> currently uses. m4 step 7n(3):
    /// for a package where the two disagree the server's flat index lands on the
    /// wrong export client-side → <c>Cast&lt;AActor&gt;</c> fails → the actor
    /// channel is flagged broken silently. Null if the object is not found.</summary>
    public int? GetExportTableIndex(string packageName, string objectPath)
    {
        if (!_packages.TryGetValue(packageName, out var pkg))
            return null;

        var obj = pkg.FindObjectByGroup(objectPath);
        if (obj == null)
            foreach (var exp in pkg.Exports)
                if (string.Equals(exp.ObjectName, objectPath, StringComparison.OrdinalIgnoreCase))
                {
                    obj = exp.Object;
                    break;
                }
        return obj?.ExportTable?.Index;
    }

    /// <summary>Flat net index for a class's default object
    /// (<c>Default__&lt;class&gt;</c>) — what the actor channel-open record puts
    /// on the wire for an actor with no per-instance archetype. Emits the
    /// export-table position because the client's <c>IndexToObject</c> resolves
    /// local refs positionally (wire-format.md §4).</summary>
    public long GetCdoIndex(string packageName, string className)
    {
        int? exportIndex = GetExportTableIndex(packageName, "Default__" + className);
        return exportIndex is int v ? ObjectToIndex(packageName, v) : -1;
    }

    /// <summary>
    /// <c>UEnum::NumEnums()</c> for an enum, by bare name, across the loaded set —
    /// the count an enum-backed <c>byte</c> property serializes with
    /// <c>appCeilLogTwo(NumEnums() - 1)</c> bits (<c>wire-format.md</c> §2.2;
    /// confirmed by disassembly m4 7o(11) seventeenth pass — the <c>_MAX</c>
    /// sentinel itself never needs a wire value, so it drops out of the width,
    /// not just the value range). Reads the shipped package's own name list, so
    /// the compiler-appended <c>_MAX</c> sentinel (if any) is counted exactly as
    /// the client's engine counts it (the no-guess rule — no assumption about
    /// whether a given enum has one). Null if the enum is not in the set.
    /// </summary>
    public int? GetEnumValueCount(string enumName)
    {
        foreach (var pkg in _packages.Values)
            foreach (var exp in pkg.Exports)
                if (exp.Object is UEnum e && string.Equals(e.Name, enumName, StringComparison.Ordinal))
                {
                    Load(e);
                    return e.Names?.Count;
                }
        return null;
    }

    /// <summary>
    /// Diagnostic for <see cref="GetEnumValueCount"/>'s bare-name, first-hit match
    /// (7o(11) sixteenth pass, <c>research/phase3/README.md</c>): every <c>UEnum</c>
    /// export across the loaded set whose bare name equals <paramref name="enumName"/>,
    /// in the same package-then-export order <see cref="GetEnumValueCount"/> walks —
    /// so element 0 is the one it actually resolves to. Reports each hit's owning
    /// package, its outer (the class it is nested in, if any), and its name count, so
    /// a same-name collision across packages is visible rather than silently
    /// shadowed (the no-guess rule — verify the resolution, don't assume it).
    /// </summary>
    public IReadOnlyList<(string Package, string? Outer, int NameCount)> FindEnumExports(string enumName)
    {
        var hits = new List<(string, string?, int)>();
        foreach (var (pkgName, pkg) in _packages)
            foreach (var exp in pkg.Exports)
                if (exp.Object is UEnum e && string.Equals(e.Name, enumName, StringComparison.Ordinal))
                {
                    Load(e);
                    string? outerName = e.Outer != null ? (string)e.Outer.Name : null;
                    hits.Add((pkgName, outerName, e.Names?.Count ?? -1));
                }
        return hits;
    }

    // ---- Replication handle space (FClassNetCache) — m4 step 4 --------------

    /// <summary>
    /// Build the <see cref="ClassNetCache"/> for a class, memoised — the C#
    /// equivalent of <c>UPackageMap::GetClassNetCache</c> (<c>FUN_10d7ea40</c>).
    /// Recurses to the root of the super chain (across packages), then lays each
    /// class's own replicated fields into the handle space starting at the
    /// parent's <c>GetMaxIndex()</c>. Returns null for a class not in the loaded
    /// script set (e.g. <c>Object</c>'s ultimate parent — there is none, so the
    /// chain just stops).
    /// </summary>
    /// <remarks>
    /// <b>Field ordering</b> (<c>wire-format.md</c> §2.1, and the residual open
    /// question in <c>research/phase3/README.md</c>, the no-guess rule): a class's
    /// own net fields are taken in the order UE3's <c>TFieldIterator&lt;UField&gt;</c>
    /// walks its <c>Children</c> chain — i.e. the physical serialized order, which
    /// is exactly what the fork's non-generic <see cref="UStruct.EnumerateFields()"/>
    /// yields. Replicated properties (<c>CPF_Net</c>) and replicated functions
    /// (<c>FUNC_Net</c> with no super-function) are kept interleaved in that
    /// physical order. The <i>set</i> per class is cross-checkable against the
    /// decompiled <c>replication{}</c> blocks; whether the client agrees on the
    /// intra-class <i>order</i> is the live probe that also settles PackageList
    /// order. If it desyncs, the alternative to try is "all properties, then all
    /// functions".
    ///
    /// <b>m4 step 7o(3) update:</b> this loop shape (single pass, property-or-
    /// function test per field, interleaved) was RE'd directly against the native
    /// builder, <c>UClass::Link</c> (<c>FUN_10D5D0B0</c>) — it does the same
    /// single walk, no second pass. <c>PropertyFlag.Net</c> / <c>FunctionFlag.Net</c>
    /// resolve (via UELib's default flag table, which Fury uses unmodified) to
    /// <c>0x20</c> / <c>0x40</c>, both confirmed at the instruction level against
    /// the same native function — so this method's flag tests and its
    /// <c>f.Super == null</c> dedup are confirmed correct, not just plausible. The
    /// live-probe calibration still fails with this code unchanged
    /// (<c>wire-format.md</c> §2.1), so the remaining bug — if the ordering is
    /// even where it is — is upstream (an earlier class's <c>FieldsBase</c>) or in
    /// <c>EnumerateFields()</c> itself, not in this loop.
    ///
    /// <b>m4 step 7o(4) update:</b> "an earlier class's <c>FieldsBase</c>" and
    /// "<c>EnumerateFields()</c> itself" turned out not to be separable
    /// candidates here — <c>FieldsBase</c> just accumulates whatever
    /// <c>EnumerateFields()</c> reports per class, with no logic of its own to
    /// independently miscount. A hand check of this method's output against the
    /// decompiled <c>.uc</c> text (source order for the whole
    /// Object/Actor/Controller/PlayerController chain) matched exactly, but the
    /// <c>.uc</c> text is itself produced by the fork's <c>EnumerateFields()</c>
    /// (<c>UStructDecompiler.FormatProperties()</c> / <c>UStateDecompiler.
    /// FormatFunctions()</c>), so that match is self-consistency, not
    /// independent confirmation. The still-missing check is a raw parse of the
    /// compiled <c>.u</c>'s <c>Children</c>/<c>NextField</c> chain that never
    /// goes through this fork at all — see <c>wire-format.md</c> §2.1's 7o(4)
    /// block for the byte-level spec sketch.
    /// </remarks>
    public ClassNetCache? GetClassNetCache(string className)
    {
        if (_netCache.TryGetValue(className, out var cached))
            return cached;

        // Guard against a cycle (should never happen for real script) while the
        // recursion is in flight.
        _netCache[className] = null;

        var cls = ResolveClass(className);
        if (cls == null)
            return null;

        DeepLoad(cls);

        string? superName = cls.Super?.Name?.ToString();
        var superCache = superName != null && !superName.Equals(className, StringComparison.OrdinalIgnoreCase)
            ? GetClassNetCache(superName)
            : null;

        int handle = superCache?.GetMaxIndex() ?? 0;
        var fields = new List<NetFieldEntry>();
        foreach (var field in cls.EnumerateFields())
        {
            switch (field)
            {
                case UProperty p when p.PropertyFlags.HasFlag(PropertyFlag.Net):
                {
                    int dim = p.ArrayDim & 0xFFFF;
                    if (dim < 1) dim = 1;
                    bool dyn = p is UArrayProperty;
                    fields.Add(new NetFieldEntry(
                        handle++, p.Name, cls.Name, NetFieldKind.Property,
                        p.GetType().Name, dim, Reliable: true, IsDynamicArray: dyn));
                    break;
                }
                case UFunction f when f.FunctionFlags.HasFlag(FunctionFlag.Net) && f.Super == null:
                {
                    fields.Add(new NetFieldEntry(
                        handle++, f.Name, cls.Name, NetFieldKind.Function,
                        "function", ArrayDim: 1,
                        Reliable: f.FunctionFlags.HasFlag(FunctionFlag.NetReliable),
                        IsDynamicArray: false));
                    break;
                }
            }
        }

        // m4 7o(7): the retail client numbers a class's own net fields in the
        // REVERSE of EnumerateFields() order. Confirmed live, every handle of
        // GRI / PRI / GOCombatPlayerController / GOCombatAvatar, by dumping the
        // client's own FClassNetCache (research/phase3/re/client-classcache-35256.txt).
        // The per-class sets and FieldsBase were always right; only the order
        // within each class was mirrored.
        fields.Reverse();
        int fieldsBase = superCache?.GetMaxIndex() ?? 0;
        for (int i = 0; i < fields.Count; i++)
            fields[i] = fields[i] with { Handle = fieldsBase + i };

        var result = new ClassNetCache(cls.Name, superCache, fields);
        _netCache[className] = result;
        return result;
    }

    /// <summary>A UFunction's raw <c>FunctionFlags</c>, read straight from the
    /// shipped package (no assumption about what any bit means) — or null if
    /// the class or function isn't found. m4 7o(11) thread C: used to check a
    /// function's real flags against AActor::ProcessRemoteFunction's native
    /// gate (FUN_10B48050, research/phase3/README.md).</summary>
    public uint? GetFunctionFlags(string className, string functionName)
    {
        var cls = ResolveClass(className);
        if (cls == null) return null;
        DeepLoad(cls);
        var fn = cls.EnumerateFields().OfType<UFunction>()
            .FirstOrDefault(f => string.Equals(f.Name, functionName, StringComparison.OrdinalIgnoreCase));
        return fn == null ? null : (uint)fn.FunctionFlags;
    }

    /// <summary>The loaded <see cref="UClass"/> for a bare class name, or null.</summary>
    public UClass? ResolveClass(string className)
    {
        _classIndex ??= BuildClassIndex();
        return _classIndex.TryGetValue(className, out var c) ? c : null;
    }

    private Dictionary<string, UClass> BuildClassIndex()
    {
        var index = new Dictionary<string, UClass>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in _packages.Values)
            foreach (var exp in pkg.Exports)
                if (exp.Object is UClass cls && !index.ContainsKey(cls.Name))
                    index[cls.Name] = cls;
        return index;
    }

    // ScriptPackageSet loads packages lazily (no InitFlags.Deserialize), so an
    // export's body — and therefore its Children chain — is not read until it is
    // asked for. A UField's NextField is only populated once that field itself is
    // deserialized, so walking Children means loading each link in turn.
    private static void DeepLoad(UStruct s)
    {
        Load(s);
        for (var field = s.EnumerateFields().FirstOrDefault(); field != null; field = field.NextField)
            Load(field);
    }

    private static void Load(UObject obj)
    {
        // Load() no-ops once the body is already deserialized; safe to call again.
        try { obj.Load(); }
        catch { /* a handful of UI/particle bodies still throw in the fork (D003) */ }
    }

    public void Dispose()
    {
        foreach (var pkg in _packages.Values)
            pkg.Dispose();
        _packages.Clear();
    }
}
