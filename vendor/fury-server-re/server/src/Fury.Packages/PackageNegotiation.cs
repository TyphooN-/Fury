namespace Fury.Packages;

/// <summary>
/// The UE2.5 / early-UE3 <b>package-list negotiation</b> that runs on the control
/// channel between <c>LOGIN</c> and <c>WELCOME</c> — milestone 4 step 7c
/// (<c>research/phase3/README.md</c>, <c>re/wire-format.md</c> §4 "The
/// control-channel side of it").
///
/// <para>The server emits one <c>USES</c> line per package, in
/// <see cref="ScriptPackageSet.DefaultOrder"/> (== the order the m3 client CRC'd
/// them). The client matches each by GUID against its loaded packages, appends an
/// <c>FPackageInfo</c> to <c>Connection-&gt;PackageMap-&gt;PackageList</c> <b>in
/// the order received</b>, and replies <c>HAVE VERSIONID=&lt;guid&gt;
/// GEN=&lt;n&gt;</c> per package. <c>UPackageMap::Compute</c> then runs over that
/// list to assign the flat net-index space — so getting the set and the order
/// right here is what makes the archetype refs in an actor-channel-open bunch
/// resolve client-side (the 7b "no spawn" finding).</para>
///
/// <para><b>BASEPKG</b> — <b>resolved 2026-09-10 (step 7e) by RE.</b> The client's
/// <c>USES</c> parser (<c>FUN_1096F730</c>) writes the parsed <c>BASEPKG=</c>
/// <c>FString</c> to struct dwords <c>[0xe]</c>/<c>[0xf]</c>, which <b>alias guid
/// dwords 1 and 2</b> of the <c>VERSIONID=</c> value it parsed one call earlier
/// (into <c>[0xd..0x10]</c>). The bad-USES check (<c>FUN_1091FFE0</c>) then
/// compares <c>{GEN, guid0..3}</c> parsed-vs-linker — so <b>any parseable
/// <c>BASEPKG=</c> token corrupts the guid compare and forces
/// <c>error USES</c> → disconnect</c>. Both <c>--basepkg self</c> (7c) and
/// <c>--basepkg empty</c> (7e probe A) failed identically for this reason. The
/// fix is <see cref="BasePkgMode.Omit"/> (the default): leave the <c>BASEPKG=</c>
/// token off the line entirely, so the parser's <c>appStrfind("BASEPKG=")</c>
/// misses and the guid stays intact. <see cref="BasePkgMode.SelfName"/> /
/// <see cref="BasePkgMode.Empty"/> are kept as probe knobs.</para>
///
/// <para><b>VERSIONID</b> — <b>7g (RE):</b> the client's field parser
/// (<c>FUN_10D30D80</c>) hard-gates the <c>VERSIONID=</c> value at
/// <b>exactly 40 hex chars</b> = 5 dwords, printed server-side as
/// <c>"%08X%08X%08X%08X%08X"</c>. Anything else leaves all 5 dest dwords zero, so
/// the package-identity compare (<c>FUN_1091FFE0</c>) mismatches then
/// <c>error USES</c> then disconnect. The bare 32-hex <c>FGuid</c> we sent in
/// 7c-7e failed this gate every time.</para>
///
/// <para><b>7l (RE) - the 5 dwords are <c>{ FGuid.A, FGuid.B, FGuid.C, FGuid.D,
/// &lt;the uint32 straight after the GUID in the .u&gt; }</c></b>, i.e. the 32-hex
/// <c>FGuid</c> string with the Fury post-GUID dword
/// (<see cref="PackageSlice.D0PostGuid"/>) <b>appended</b> - no leading dword. The
/// client's modern summary reader (<c>FUN_10D401C0</c>, taken when
/// <c>LicenseeVersion &gt;= 0x18</c> - all 11 shipped packages are <c>0x24</c>)
/// reads <b>five</b> raw dwords straight into <c>Summary[0x34..0x47]</c>, and the
/// inbound-<c>USES</c> compare (<c>FUN_10D2C4E0</c>, then <c>FUN_1091FFE0</c>)
/// checks <c>ULinkerLoad[0x74..0x84]</c> = exactly those five against the parsed
/// <c>VERSIONID</c>; <c>HAVE VERSIONID=</c> echoes the same five. 7k's
/// "<c>d0 = FGuid.A ^ B ^ C ^ D</c>" came from the <c>LicenseeVersion &lt; 0x18</c>
/// <b>legacy</b> branch of <c>FUN_10D38590</c> (fold-then-store) - the wrong path
/// for this build. Every leading-dword value 7c-7k tried (<c>0x00240197</c>,
/// <c>0x79BE8EC9</c>, <c>0</c>, the XOR fold, ...) failed identically because a
/// prefix shifts <c>FGuid.A</c> off the word-0 slot the client compares.
/// <see cref="D0Mode.TrailerPostGuid"/> is the default; the prefix modes are kept
/// only as refuted probe knobs. <c>GEN=</c> is not in either compare (7j) - it is
/// only echoed back in <c>HAVE</c>.</para>
///
/// <para><b>OPEN (the no-guess rule), sent as a probe, not asserted:</b>
/// <list type="bullet">
///   <item><b>d0</b> — the <c>VERSIONID</c> leading dword; see
///     <see cref="D0Mode"/>. Live-swept via <c>--uses-d0</c>.</item>
///   <item><b>FLAGS</b> — the format string is <c>%i</c> (signed). We send the
///     package's real <c>PackageFlags</c> reinterpreted as a signed int, so the
///     client's <c>appAtoi</c> reads the same bit pattern back.</item>
///   <item>whether the server must wait for every <c>HAVE</c> before
///     <c>WELCOME</c> — the caller currently does not gate (m3 showed the client
///     travels on <c>WELCOME</c> alone). If a probe shows it stalling, gate here.</item>
/// </list></para>
/// </summary>
public static class PackageNegotiation
{
    /// <summary>Which 5-dword <c>VERSIONID</c> shape to emit (7g: exactly 40 hex,
    /// <c>%08X</c> x5). <see cref="TrailerPostGuid"/> is the RE'd correct form
    /// (7l); every other value <b>prepends</b> a leading dword and drops the
    /// trailing one, and every one is live-refuted (7c/7g/7h/7i/7k) — kept only as
    /// probe knobs (<c>--uses-d0</c>).</summary>
    public enum D0Mode
    {
        /// <summary><b>7l — the default.</b> The 5 dwords are
        /// <c>{ FGuid.A, FGuid.B, FGuid.C, FGuid.D, <see cref="PackageSlice.D0PostGuid"/> }</c>:
        /// the 32-hex <c>FGuid</c> string with the Fury post-GUID <c>uint32</c>
        /// (the dword straight after the 16-byte GUID in the <c>.u</c> header)
        /// <b>appended</b>. Matches <c>ULinkerLoad[0x74..0x84]</c> which the client
        /// fills by reading five raw dwords into <c>Summary[0x34..0x47]</c>
        /// (<c>FUN_10D401C0</c>, modern <c>LicenseeVersion &gt;= 0x18</c> branch).</summary>
        TrailerPostGuid,
        /// <summary>Prefix <c>d0</c> = <c>FGuid.A ^ FGuid.B ^ FGuid.C ^ FGuid.D</c>.
        /// 7k inferred this from the <c>LicenseeVersion &lt; 0x18</c> legacy summary
        /// branch — wrong path for this build. <b>Live-refuted 7l.</b></summary>
        GuidXor,
        /// <summary>Prefix <c>d0</c> = packed UE3 file version
        /// <c>(LicenseeVersion &lt;&lt; 16) | FileVersion</c> = <c>0x00240197</c>.
        /// 7h candidate 1 — <b>live-refuted 7i</b>.</summary>
        Version,
        /// <summary>Prefix <c>d0</c> = the D003 post-GUID per-package <c>uint32</c>
        /// (<see cref="PackageSlice.D0PostGuid"/>) — <b>prepended</b>, not appended.
        /// 7h candidate 2 — <b>refuted 7i</b>. (<see cref="TrailerPostGuid"/> is the
        /// same value in the right place.)</summary>
        PostGuid,
        /// <summary>Prefix <c>d0</c> = <c>0</c>. 7h candidate 3 — <b>refuted 7i</b>.</summary>
        Zero,
        /// <summary>No leading dword and no trailer — the bare 32-hex <c>FGuid</c>.
        /// Known to fail the client's 40-char gate (7g); kept only for a
        /// same-session regression comparison.</summary>
        None,
    }

    public static D0Mode ParseD0Mode(string? s) => s?.ToLowerInvariant() switch
    {
        null or "trailer" or "postguid-suffix" or "suffix" or "7l" => D0Mode.TrailerPostGuid,
        "guidxor" or "xor" or "guid-xor" => D0Mode.GuidXor,
        "version" or "ver" or "packed" => D0Mode.Version,
        "postguid" or "post-guid" or "checksum" => D0Mode.PostGuid,
        "zero" or "0" => D0Mode.Zero,
        "none" or "off" or "32" => D0Mode.None,
        _ => throw new ArgumentException(
            $"unknown --uses-d0 mode '{s}' (want: trailer | guidxor | version | postguid | zero | none | <8-hex>)"),
    };

    /// <summary><c>d0 = FGuid.A ^ FGuid.B ^ FGuid.C ^ FGuid.D</c> over the four
    /// big-endian dwords of a 32-hex <c>FGuid::String</c> value (7j/7k).</summary>
    public static uint GuidXorD0(string guid32)
    {
        if (guid32.Length != 32)
            throw new ArgumentException($"FGuid string must be 32 hex chars, got {guid32.Length}");
        uint x = 0;
        for (int i = 0; i < 32; i += 8)
            x ^= uint.Parse(guid32.AsSpan(i, 8), System.Globalization.NumberStyles.HexNumber);
        return x;
    }

    public enum BasePkgMode
    {
        /// <summary>No <c>BASEPKG=</c> token at all — the default. Keeps the
        /// client's guid compare intact (see class remarks, step 7e).</summary>
        Omit,
        /// <summary><c>BASEPKG=&lt;PKG&gt;</c> — probe knob; corrupts the client guid compare.</summary>
        SelfName,
        /// <summary><c>BASEPKG=</c> — empty value; also corrupts the guid compare. Probe knob.</summary>
        Empty,
    }

    public static BasePkgMode ParseBasePkgMode(string? s) => s?.ToLowerInvariant() switch
    {
        null or "omit" or "none" or "" => BasePkgMode.Omit,
        "self" or "selfname" or "pkg" => BasePkgMode.SelfName,
        "empty" => BasePkgMode.Empty,
        _ => throw new ArgumentException($"unknown --basepkg mode '{s}' (want: omit | self | empty)"),
    };

    /// <summary>The <c>USES</c> lines for the whole set, in <c>PackageList</c>
    /// order (<see cref="ScriptPackageSet.Slices"/> is already ordered).</summary>
    /// <param name="genOverride">step 7e probe knob — force every line's
    /// <c>GEN=</c> to this value instead of the slice's real
    /// <see cref="PackageSlice.Generations"/> count. The client's bad-USES check
    /// (<c>FUN_1091FFE0</c>) is a strict compare against a linker field whose
    /// semantics (<c>Generations.Num()</c> vs an export/net-object sub-count) are
    /// not yet pinned — this lets us sweep it.</param>
    /// <param name="idKey">step 7e probe knob — the guid key spelling. The
    /// server→client format string is <c>VERSIONID=</c>; the client also accepts
    /// <c>GUID=</c> in some paths.</param>
    public static IReadOnlyList<string> BuildUsesLines(
        ScriptPackageSet set, BasePkgMode baseMode = BasePkgMode.Omit,
        int? genOverride = null, string idKey = "VERSIONID",
        D0Mode d0Mode = D0Mode.TrailerPostGuid, uint? d0Override = null) =>
        set.Slices.Select(s => FormatUsesLine(s, baseMode, genOverride, idKey, d0Mode, d0Override)).ToArray();

    /// <summary>The <c>VERSIONID=</c> value for a slice. 7g: the client gates this
    /// at exactly 40 hex chars = 5 dwords (<c>%08X</c> x5). 7l: the default
    /// <see cref="D0Mode.TrailerPostGuid"/> emits
    /// <c>{FGuid.A..D}{<see cref="PackageSlice.D0PostGuid"/>}</c> — the 32-hex
    /// <see cref="PackageSlice.Guid"/> with the Fury post-GUID dword appended. All
    /// other modes (and <paramref name="d0Override"/>) instead <b>prepend</b> an
    /// 8-hex leading dword to the 32-hex <c>FGuid</c> — every one live-refuted,
    /// kept as probe knobs; <see cref="D0Mode.None"/> emits the bare 32-hex form
    /// (fails the 40-char gate on purpose). <paramref name="d0Override"/> wins over
    /// <paramref name="mode"/> and forces the prefix path.</summary>
    public static string FormatVersionId(PackageSlice s, D0Mode mode = D0Mode.TrailerPostGuid, uint? d0Override = null)
    {
        if (d0Override is null)
        {
            switch (mode)
            {
                case D0Mode.TrailerPostGuid: return $"{s.Guid}{s.D0PostGuid:X8}";
                case D0Mode.None: return s.Guid;
            }
        }
        uint d0 = d0Override ?? mode switch
        {
            D0Mode.GuidXor => GuidXorD0(s.Guid),
            D0Mode.Version => s.D0Version,
            D0Mode.PostGuid => s.D0PostGuid,
            D0Mode.Zero => 0u,
            _ => GuidXorD0(s.Guid),
        };
        return $"{d0:X8}{s.Guid}";
    }

    /// <summary>One <c>USES VERSIONID=%s PKG=%s FLAGS=%i SIZE=%i GEN=%i [BASEPKG=%s]</c>
    /// line for a slice. <c>VERSIONID</c> is the 40-hex 7g form by default (see
    /// <see cref="FormatVersionId"/>); the <c>BASEPKG=</c> token is omitted
    /// entirely under <see cref="BasePkgMode.Omit"/> (the default) — see class
    /// remarks.</summary>
    public static string FormatUsesLine(
        PackageSlice s, BasePkgMode baseMode = BasePkgMode.Omit,
        int? genOverride = null, string idKey = "VERSIONID",
        D0Mode d0Mode = D0Mode.TrailerPostGuid, uint? d0Override = null)
    {
        int flags = unchecked((int)s.PackageFlags);   // %i — same bit pattern back through appAtoi
        int gen = genOverride ?? s.Generations;
        string versionId = FormatVersionId(s, d0Mode, d0Override);
        string line = $"USES {idKey}={versionId} PKG={s.Name} FLAGS={flags} SIZE={s.FileSize} GEN={gen}";
        return baseMode switch
        {
            BasePkgMode.Omit => line,
            BasePkgMode.SelfName => $"{line} BASEPKG={s.Name}",
            BasePkgMode.Empty => $"{line} BASEPKG=",
            _ => throw new ArgumentOutOfRangeException(nameof(baseMode)),
        };
    }

    /// <summary>A parsed <c>HAVE</c> reply. The client sends either
    /// <c>HAVE VERSIONID=&lt;guid&gt; GEN=&lt;n&gt;</c> (Fury's renamed key) or
    /// <c>HAVE GUID=&lt;guid&gt; GEN=&lt;n&gt;</c> — both format strings are in
    /// the binary (<c>wire-format.md</c> §4).</summary>
    public readonly record struct HaveLine(string Guid, int Gen, bool UsedVersionIdKey);

    /// <summary>Parse a <c>HAVE …</c> control line, or null if it is not one.</summary>
    public static HaveLine? ParseHave(string line)
    {
        if (line is null) return null;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !parts[0].Equals("HAVE", StringComparison.Ordinal))
            return null;

        string? guid = null, versionId = null;
        int gen = 0;
        foreach (var kv in parts.Skip(1))
        {
            int eq = kv.IndexOf('=');
            if (eq < 0) continue;
            string key = kv[..eq], val = kv[(eq + 1)..];
            switch (key.ToUpperInvariant())
            {
                case "VERSIONID": versionId = val; break;
                case "GUID": guid = val; break;
                case "GEN": _ = int.TryParse(val, out gen); break;
            }
        }

        string? id = versionId ?? guid;
        if (id is null) return null;
        return new HaveLine(id, gen, versionId is not null);
    }
}
