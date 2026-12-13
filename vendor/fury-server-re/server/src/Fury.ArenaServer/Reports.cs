using Fury.Net;
using Fury.Packages;

namespace Fury.ArenaServer;

/// <summary>
/// Offline diagnostics that print what the server would put on the wire, driven
/// off the shipped script packages (<c>--packages</c>, <c>--classcache</c>,
/// <c>--replicate</c>, <c>--session</c>, <c>--funcflags</c>, <c>--movement-replay</c>).
/// </summary>
internal static class Reports
{
    // --- diagnostic: build the replication package map from the shipped script and
    // print the net-index space (m4 step 3B). Resolves the CDOs m4 replicates to
    // flat indices and round-trips them back through IndexToObject.
    internal static int PackageMapReport(string scriptDir)
    {
        if (!Directory.Exists(scriptDir))
        {
            Console.Error.WriteLine($"script dir not found: {scriptDir}");
            return 1;
        }
        Console.WriteLine($"script dir: {scriptDir}\n");

        using var set = new ScriptPackageSet(scriptDir);

        Console.WriteLine($"{"slot",4}  {"package",-16} {"gens",4} {"ObjectBase",12} {"ObjectCount",12}  {"[base, end)"}");
        foreach (var s in set.Slices)
            Console.WriteLine($"{s.Slot,4}  {s.Name,-16} {s.Generations,4} {s.ObjectBase,12} {s.ObjectCount,12}  [{s.ObjectBase}, {s.ObjectBase + s.ObjectCount})");
        Console.WriteLine($"\ntotal net-serializable objects: {set.TotalNetObjects}  (31-bit ceiling {ScriptPackageSet.NetIndexCeiling})\n");

        // The classes the shortcut route replicates first (wire-format.md §2.3 / 7).
        // Fury has no GO GameReplicationInfo subclass — the GRI is stock Engine.
        (string pkg, string cls)[] cdos =
        {
            ("Engine", "GameReplicationInfo"),
            ("Engine", "PlayerReplicationInfo"),
            ("GOGame", "GOPlayerReplicationInfo"),
            ("GOGame", "GODynamicPlayerController"),
            ("GOGame", "GOCombatPlayerController"),
            ("GOGame", "GOCombatAvatar"),
            ("GOGame", "GOPawn"),
        };
        // NetIndex = the serialized UObject.NetIndex field, retained as a comparison
        // diagnostic. The emitted flat ref below uses GetCdoIndex's export position.
        // exp = the 0-based export-table position (what the client's positional
        // IndexToObject actually resolves against — m4 step 7n(3)). Where the two
        // disagree the flat index lands on the wrong export client-side.
        Console.WriteLine($"{"class",-42} {"NetIndex",9} {"exp",9} {"flat",10}  round-trip");
        foreach (var (pkg, cls) in cdos)
        {
            int? ni = set.GetNetIndex(pkg, "Default__" + cls);
            int? ex = set.GetExportTableIndex(pkg, "Default__" + cls);
            long flat = set.GetCdoIndex(pkg, cls);
            string rt = flat >= 0 ? (set.IndexToObject(flat)?.ToString() ?? "null") : "-";
            string mark = ni is int a && ex is int b && a != b ? "  <-- NetIndex != exp" : "";
            Console.WriteLine($"{pkg + "." + cls,-42} {(ni?.ToString() ?? "-"),9} {(ex?.ToString() ?? "-"),9} {(flat >= 0 ? flat.ToString() : "-"),10}  {rt}{mark}");
        }

        // The USES lines the step-7c negotiation would send before WELCOME
        // (wire-format.md §4). BASEPKG / FLAGS encoding are probe candidates.
        Console.WriteLine("\nUSES lines (PackageList order):");
        foreach (var line in PackageNegotiation.BuildUsesLines(set))
            Console.WriteLine($"  {line}");

        return 0;
    }

    // --- diagnostic: reconstruct the replication handle space (FClassNetCache) for
    // the classes the shortcut route replicates, and self-check it (m4 step 4).
    // Prints, per class, the full root-first handle table so it can be eyeballed
    // against the decompiled replication{} blocks (research/decompiled/**.uc).
    internal static int ClassNetCacheReport(string scriptDir, string[] classNames, string decompiledDir)
    {
        if (!Directory.Exists(scriptDir))
        {
            Console.Error.WriteLine($"script dir not found: {scriptDir}");
            return 1;
        }
        bool haveDecompiled = Directory.Exists(decompiledDir);
        Console.WriteLine(haveDecompiled
            ? $"cross-check vs decompiled replication{{}} blocks: {decompiledDir}"
            : $"(no decompiled tree at {decompiledDir} — skipping the replication{{}} set cross-check)");

        // Default set: the shortcut route's classes, GRI/PRI/PC/pawn (wire-format.md §2.3 / §7).
        if (classNames.Length == 0)
            classNames = new[]
            {
                "GameReplicationInfo", "PlayerReplicationInfo", "GOPlayerReplicationInfo",
                "PlayerController", "GODynamicPlayerController", "GOCombatPlayerController",
                "Pawn", "GOPawn", "GOCombatAvatar",
            };

        Console.WriteLine($"script dir: {scriptDir}\n");
        using var set = new ScriptPackageSet(scriptDir);

        int rc = 0;
        foreach (var name in classNames)
        {
            var cache = set.GetClassNetCache(name);
            if (cache == null)
            {
                Console.WriteLine($"### {name}: NOT FOUND in the loaded script set\n");
                rc = 1;
                continue;
            }

            var all = cache.AllFields().ToArray();
            Console.WriteLine($"### {name}   (GetMaxIndex = {cache.GetMaxIndex()}, {all.Length} net field(s))");
            Console.WriteLine($"    chain: {string.Join(" -> ", cache.Chain().Select(c => $"{c.ClassName}[{c.FieldsBase}..{c.GetMaxIndex()})"))}");

            string curOwner = "";
            foreach (var f in all)
            {
                if (f.OwnerClass != curOwner)
                {
                    curOwner = f.OwnerClass;
                    Console.WriteLine($"  -- {curOwner} --");
                }
                string kind = f.Kind == NetFieldKind.Function ? "fn " : "   ";
                string flags = f.Kind == NetFieldKind.Function
                    ? (f.Reliable ? "reliable" : "unreliable")
                    : "";
                string dim = f.ArrayDim > 1 ? $"[{f.ArrayDim}]" : "";
                string warn = f.IsDynamicArray ? "   !! dynamic array — replicates NO value bits (wire-format.md §2.2)" : "";
                Console.WriteLine($"  {f.Handle,4}  {kind}{f.Name}{dim,-6}  {f.TypeName,-18} {flags}{warn}");
            }

            // Self-check: handles contiguous from 0, GetFromIndex round-trips, chain math.
            var checks = new List<string>();
            for (int h = 0; h < all.Length; h++)
            {
                if (all[h].Handle != h) checks.Add($"handle at position {h} is {all[h].Handle}");
                if (!ReferenceEquals(cache.GetFromIndex(h), all[h])) checks.Add($"GetFromIndex({h}) did not resolve to the same entry");
            }
            if (cache.GetFromIndex(cache.GetMaxIndex()) != null) checks.Add("GetFromIndex(GetMaxIndex()) should be null");
            foreach (var c in cache.Chain())
                if (c.FieldsBase != (c.Super?.GetMaxIndex() ?? 0))
                    checks.Add($"{c.ClassName}.FieldsBase {c.FieldsBase} != super GetMaxIndex {(c.Super?.GetMaxIndex() ?? 0)}");

            // Cross-check the *set* of this class's own net-property names against the
            // decompiled replication{} block (order is separate — see wire-format.md §2.1).
            if (haveDecompiled)
            {
                var repNames = ReadReplicationBlockNames(decompiledDir, cache.ClassName);
                if (repNames == null)
                {
                    Console.WriteLine($"  [xcheck: {cache.ClassName}.uc not found under the decompiled tree]");
                }
                else
                {
                    var mine = cache.Fields
                        .Where(f => f.Kind == NetFieldKind.Property)
                        .Select(f => f.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    var missing = repNames.Where(n => !mine.Contains(n)).OrderBy(n => n).ToArray();
                    var extra = mine.Where(n => !repNames.Contains(n)).OrderBy(n => n).ToArray();
                    if (missing.Length == 0 && extra.Length == 0)
                        Console.WriteLine($"  [xcheck OK: {mine.Count} own net property names match {cache.ClassName}.uc replication{{}}]");
                    else
                    {
                        if (missing.Length > 0) Console.WriteLine($"  [xcheck: in .uc but not reconstructed: {string.Join(", ", missing)}]");
                        if (extra.Length > 0) Console.WriteLine($"  [xcheck: reconstructed but not in .uc replication{{}}: {string.Join(", ", extra)}]");
                        rc = 1;
                    }
                }
            }

            Console.WriteLine(checks.Count == 0
                ? "  [self-check OK]\n"
                : "  [self-check FAIL]\n    - " + string.Join("\n    - ", checks) + "\n");
            if (checks.Count != 0) rc = 1;
        }
        return rc;
    }

    // --- diagnostic: build the initial-open replication for a class from the real
    // shipped script (m4 step 6). Prints the channel-open record layout, the
    // (handle, element?, value) property table, and the resulting bunch count for
    // the initial-owning-client context. Also prints ENetRole's NumEnums(), every
    // ENetRole export found (m4 7o(11) sixteenth pass's shadowing worry, now
    // checked rather than assumed), and the resulting Role/RemoteRole wire width —
    // appCeilLogTwo(NumEnums() - 1) = 2 bits, disassembly-confirmed (seventeenth
    // pass), not the appCeilLogTwo(NumEnums()) = 3 this doc used to assume.
    // m4 7o(11) thread C: read a UFunction's real FunctionFlags straight from the
    // shipped package (same "read the bytes, don't guess" method as everything
    // else in ScriptPackageSet), to check against AActor::ProcessRemoteFunction's
    // native gate (FUN_10B48050, research/phase3/README.md this pass) — it bails
    // on a client unless FunctionFlags has the NetServer/NetClient bit for the
    // direction it tests against the running NetMode.
    internal static int FuncFlagsReport(string scriptDir, string className, string functionName)
    {
        if (!Directory.Exists(scriptDir))
        {
            Console.Error.WriteLine($"script dir not found: {scriptDir}");
            return 1;
        }
        using var set = new ScriptPackageSet(scriptDir);
        uint? raw = set.GetFunctionFlags(className, functionName);
        if (raw is not uint flags)
        {
            Console.Error.WriteLine($"function not found: {className}.{functionName}");
            return 1;
        }
        Console.WriteLine($"{className}.{functionName}  FunctionFlags = 0x{flags:X8}");
        // Names per research/phase3/re/wire-format.md / the Unreal-Library fork's
        // UnrealFlags.cs (UE3 FunctionFlags), not re-derived here.
        (string name, uint bit)[] known =
        {
            ("Final", 0x1), ("Defined", 0x2), ("Iterator", 0x4), ("Latent", 0x8),
            ("PreOperator", 0x10), ("Singular", 0x20), ("Net", 0x40),
            ("NetReliable", 0x80), ("Simulated", 0x100), ("Exec", 0x200),
            ("Native", 0x400), ("Event", 0x800), ("Operator", 0x1000),
            ("Static", 0x2000), ("OptionalParameters/NoExport", 0x4000),
            ("Const", 0x8000), ("Invariant", 0x10000), ("Public", 0x20000),
            ("Private", 0x40000), ("Protected", 0x80000), ("Delegate", 0x100000),
            ("NetServer", 0x200000), ("OutParameters", 0x400000),
            ("ScriptStructs", 0x800000), ("NetClient", 0x1000000),
            ("DLLImport", 0x2000000),
        };
        foreach (var (name, bit) in known)
            if ((flags & bit) != 0)
                Console.WriteLine($"  {name} (0x{bit:X8})");
        return 0;
    }

    internal static int ReplicateReport(string scriptDir, string[] classNames)
    {
        if (!Directory.Exists(scriptDir))
        {
            Console.Error.WriteLine($"script dir not found: {scriptDir}");
            return 1;
        }
        Console.WriteLine($"script dir: {scriptDir}\n");
        using var set = new ScriptPackageSet(scriptDir);

        int? netRoles = set.GetEnumValueCount("ENetRole");
        int roleBits = netRoles is int n ? ValueSerializer.AppCeilLogTwo((uint)Math.Max(0, n - 1)) : -1;
        Console.WriteLine($"ENetRole.NumEnums() = {(netRoles?.ToString() ?? "?")}  ->  Role/RemoteRole wire width = "
            + $"appCeilLogTwo(NumEnums-1) = {roleBits} bit(s)\n");
        foreach (var hit in set.FindEnumExports("ENetRole"))
            Console.WriteLine($"  ENetRole hit: package={hit.Package} outer={hit.Outer ?? "(none)"} names={hit.NameCount}");
        Console.WriteLine();

        // (class, package, archetype CDO) for the shortcut route's first actors.
        (string cls, string pkg)[] targets = classNames.Length > 0
            ? classNames.Select(c => (c, "GOGame")).ToArray()
            : new[] { ("GameReplicationInfo", "Engine"), ("PlayerReplicationInfo", "Engine") };

        foreach (var (cls, pkg) in targets)
        {
            var cache = set.GetClassNetCache(cls);
            if (cache == null) { Console.WriteLine($"### {cls}: NOT FOUND\n"); continue; }
            long cdo = set.GetCdoIndex(pkg, cls);

            // A deliberately tiny, illustrative value set — just enough AActor identity
            // to show the machinery. NOT the real minimal bunch (that is step 7, and a
            // live probe). Only fields the class actually declares are included.
            var owned = cache.AllFields().Where(f => f.Kind == NetFieldKind.Property).Select(f => f.Name).ToHashSet();
            var values = new Dictionary<string, RepValue>();
            if (netRoles is int nr)
            {
                if (owned.Contains("RemoteRole")) values["RemoteRole"] = RepValue.NetRole(ENetRole.SimulatedProxy, nr);
                if (owned.Contains("Role")) values["Role"] = RepValue.NetRole(ENetRole.Authority, nr);
            }
            if (owned.Contains("bStopCountDown")) values["bStopCountDown"] = new RepValue.BoolValue(true);
            if (owned.Contains("bBot")) values["bBot"] = new RepValue.BoolValue(false);

            var actor = new ReplicatedActor
            {
                ClassName = cls,
                Archetype = cdo >= 0 ? ObjectRef.FromNetIndex((uint)cdo) : ObjectRef.Null,
                IsDynamic = true,
                Location = (0f, 0f, 0f),
                Values = values,
            };
            var ctx = new RepContext
            {
                Role = ENetRole.Authority,
                RemoteRole = ENetRole.SimulatedProxy,
                BNetInitial = true,
                BNetOwner = true,
                BNetDirty = true,
                BSkipActorPropertyReplication = true,
            };

            var open = ActorReplicator.BuildOpenRecord(actor);
            var items = ActorReplicator.BuildItems(actor, cache, ctx);
            var bunches = ActorReplicator.BuildInitialBunches(actor, cache, ctx, chIndex: 3);

            Console.WriteLine($"### {cls}   (archetype CDO flat netidx {(cdo >= 0 ? cdo.ToString() : "?")}, "
                + $"GetMaxIndex {cache.GetMaxIndex()})");
            Console.WriteLine($"  open record : archetype ref + compressed Location{(actor.BNetInitialRotation ? " + Rotation" : "")}"
                + $"  = {open.BitLength} bits");
            Console.WriteLine($"  property block ({items.Count} item(s)):");
            foreach (var it in items)
                Console.WriteLine($"    h{it.Handle,-3} {it.Name}{(it.Element is int e ? $"[{e}]" : ""),-6}  {it.BitLength} bits");
            int totalBits = bunches.Sum(b => b.Data.BitLength);
            Console.WriteLine($"  -> {bunches.Count} bunch(es), {totalBits} payload bits total "
                + $"(cap {OutBunch.MaxPayloadBits}/bunch)\n");
        }
        return 0;
    }

    // --- diagnostic: build the post-JOIN ArenaSession from the real shipped script
    // (m4 step 7) and dry-run it: Pump once (opens the channels), simulate the
    // client acking every open packet, Pump again (sends the deferred cross-refs).
    // Prints the channel plan and every bunch that would go on the wire.
    internal static int SessionReport(string scriptDir, string[] pick)
    {
        if (!Directory.Exists(scriptDir))
        {
            Console.Error.WriteLine($"script dir not found: {scriptDir}");
            return 1;
        }
        Console.WriteLine($"script dir: {scriptDir}\n");
        using var set = new ScriptPackageSet(scriptDir);
        var actors = ArenaActors.Build(set, pick);

        var wire = new List<byte[]>();
        var conn = new NetConnection { SendPacket = wire.Add };
        var session = new ArenaSession(conn, actors) { Log = m => Console.WriteLine($"  {m}") };

        Console.WriteLine("channel plan: " + string.Join(" -> ", session.Channels.Select(c => $"ch{c.Channel}:{c.Name}")));
        Console.WriteLine("\n-- Pump 1 (open channels) --");
        int before = wire.Count;
        session.Pump();
        DumpWire(wire, before);

        Console.WriteLine("\n-- client acks every open packet --");
        for (int id = 0; id < wire.Count; id++)
            conn.OnAck(id);

        Console.WriteLine("\n-- Pump 2 (deferred cross-refs) --");
        before = wire.Count;
        session.Pump();
        if (wire.Count == before) Console.WriteLine("  (nothing further to send)");
        else DumpWire(wire, before);

        Console.WriteLine($"\nsession {(session.Complete ? "complete" : "INCOMPLETE")}; "
            + $"{wire.Count} packet(s) total.");
        return session.Complete ? 0 : 1;

        static void DumpWire(List<byte[]> wire, int from)
        {
            for (int i = from; i < wire.Count; i++)
            {
                var p = IncomingPacket.Parse(wire[i]);
                foreach (var b in p.Bunches)
                    Console.WriteLine($"  pkt {p.PacketId,-3} ch{b.ChIndex} seq{b.ChSequence} "
                        + $"{(b.BOpen ? "bOpen " : "")}{(b.BClose ? "bClose " : "")}{b.ChType} "
                        + $"dataBits={b.DataBits} ({b.PayloadBytes.Length}B)");
            }
        }
    }

    // Decode captured PlayerController movement with the same class cache and
    // parameter reader the live server uses. This is the offline proof that each
    // payload consumes exactly its declared bit count before enabling live ACKs.
    internal static int MovementReplay(string scriptDir, string captureDir)
    {
        if (!Directory.Exists(captureDir))
        {
            Console.Error.WriteLine($"capture dir not found: {captureDir}");
            return 1;
        }

        using var set = new ScriptPackageSet(scriptDir);
        var cache = set.GetClassNetCache("GOCombatPlayerController")
            ?? throw new InvalidOperationException("GOCombatPlayerController class cache not found");
        int decoded = 0, rejected = 0, partial = 0, shown = 0;
        var byFunction = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string file in Directory.GetFiles(captureDir, "rx_*.bin").OrderBy(x => x, StringComparer.Ordinal))
        {
            var packet = IncomingPacket.Parse(File.ReadAllBytes(file));
            foreach (var bunch in packet.Bunches.Where(b => b.ChIndex == 3))
            {
                if (MovementRpcDecoder.TryDecodeAll(bunch, cache, out var moves, out var error) && moves.Count > 0)
                {
                    decoded += moves.Count;
                    foreach (var move in moves)
                        byFunction[move.FunctionName] = byFunction.GetValueOrDefault(move.FunctionName) + 1;
                    if (error is not null)
                        partial++;
                    if (shown++ < 12)
                    {
                        var move = moves[^1];
                        Console.WriteLine($"{Path.GetFileName(file)} pkt={packet.PacketId} bits={bunch.DataBits} "
                            + $"{string.Join(" + ", moves.Select(m => m.FunctionName))} "
                            + $"t0={move.TimeStamp0?.ToString("R") ?? "-"} "
                            + $"t={move.TimeStamp?.ToString("R") ?? "-"} "
                            + $"loc={Format(move.ClientLoc)} accel={Format(move.InAccel)} "
                            + $"flags={move.NewFlags?.ToString() ?? "-"} roll={move.ClientRoll?.ToString() ?? "-"} "
                            + $"view={move.View?.ToString() ?? "-"}");
                    }
                }
                else if (error is not null)
                {
                    rejected++;
                    if (rejected <= 12)
                        Console.WriteLine($"REJECT {Path.GetFileName(file)} pkt={packet.PacketId}: {error}");
                }
            }
        }

        Console.WriteLine($"movement replay: {decoded} decoded ({string.Join(", ", byFunction.Select(kv => $"{kv.Key}={kv.Value}"))}), "
            + $"{partial} mixed bunch(es) stopped at a non-movement call, {rejected} malformed movement payload(s)");
        return decoded > 0 && rejected == 0 ? 0 : 1;

        static string Format((float X, float Y, float Z)? v) => v is { } x
            ? $"({x.X:R},{x.Y:R},{x.Z:R})"
            : "-";
    }

    // Pull the replicated-field identifiers out of a decompiled class's replication{}
    // block. The UELib decompiler prints one `if(<condition>)` line per statement
    // followed by indented `Field, Field, ...;` lines; we take identifiers only from
    // the non-`if(` / non-comment lines, so condition identifiers (Role, bNetDirty, …)
    // are excluded. Returns the name set, or null if the .uc is not found.
    static HashSet<string>? ReadReplicationBlockNames(string decompiledDir, string className)
    {
        var file = Directory.EnumerateFiles(decompiledDir, className + ".uc", SearchOption.AllDirectories).FirstOrDefault();
        if (file == null)
            return null;

        var names = new HashSet<string>(StringComparer.Ordinal);
        bool inBlock = false;
        int depth = 0;
        foreach (var raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (!inBlock)
            {
                if (line == "replication" || line.StartsWith("replication ", StringComparison.Ordinal)
                    || line.StartsWith("replication{", StringComparison.Ordinal))
                    inBlock = true;
                else
                    continue;
            }
            depth += line.Count(c => c == '{') - line.Count(c => c == '}');
            if (line.StartsWith("//", StringComparison.Ordinal) || line.Contains("if(") || line.Contains("if ("))
                continue;
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(line, "[A-Za-z_][A-Za-z0-9_]*"))
            {
                if (m.Value is "replication" or "reliable" or "unreliable")
                    continue;
                names.Add(m.Value);
            }
            if (inBlock && depth <= 0 && line.Contains('}'))
                break;
        }
        return names;
    }
}
