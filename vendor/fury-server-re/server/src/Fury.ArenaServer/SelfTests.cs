using Fury.Net;
using Fury.Packages;

namespace Fury.ArenaServer;

/// <summary>
/// Offline checks behind <c>--selftest</c>. The wire-level ones need nothing but
/// this assembly; the ones that read the shipped script packages need a client
/// install (see the README).
/// </summary>
internal static class SelfTests
{
    internal static int RunAll()
    {
        int rc = SelfTest();
        rc |= ReliableSelfTest();
        rc |= PackageMapSelfTest();
        rc |= ClassNetCacheSelfTest();
        rc |= ValueSerializerSelfTest();
        rc |= ActorReplicatorSelfTest();
        rc |= ArenaSessionSelfTest();
        rc |= MovementRpcSelfTest();
        rc |= PackageNegotiationSelfTest();
        return rc;
    }

    // --- offline encoder check: rebuild the client's step-1 HELLO from our encoder ---
    internal static int SelfTest()
    {
        // The exact bytes the unmodified client put on the wire (step-1, PacketId 0).
        const string capturedHex =
            "0080052080c0850a000000521113d31308544f0c88549155d254d293530f0c485" +
            "392935591548fcc8ccc0d885591548fcc4dce0d40";
        byte[] want = Convert.FromHexString(capturedHex);

        // Client HELLO bunch: PacketId 0, bOpen, reliable, ChSequence 1.
        byte[] got = ControlChannel.BuildTextPacket(
            packetId: 0, chSequence: 1,
            text: "HELLO P=1 REVISION=0 MINVER=2327 VER=2797",
            bOpen: true, bClose: false);

        bool ok = got.AsSpan().SequenceEqual(want);
        Console.WriteLine($"want ({want.Length}B): {Convert.ToHexString(want).ToLowerInvariant()}");
        Console.WriteLine($"got  ({got.Length}B): {Convert.ToHexString(got).ToLowerInvariant()}");
        Console.WriteLine(ok
            ? "SELFTEST PASS: encoder reproduces the client's HELLO byte-for-byte."
            : "SELFTEST FAIL: encoder diverges from the captured HELLO.");
        return ok ? 0 : 1;
    }

    // --- offline check: NetConnection reliable-delivery bookkeeping (m4 step 2) ---
    // Drives a synthetic ack/nak stream through NetConnection and asserts OutRec
    // transitions, gap-derived NAK resend, and contiguous release. Also checks the
    // refactored send path is still byte-exact vs the captured HELLO.
    internal static int ReliableSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        // 1. Byte-exactness: the HELLO built through NetConnection == the capture.
        {
            const string capturedHex =
                "0080052080c0850a000000521113d31308544f0c88549155d254d293530f0c485" +
                "392935591548fcc8ccc0d885591548fcc4dce0d40";
            var sent = new List<byte[]>();
            var c = new NetConnection { SendPacket = sent.Add };
            var hello = new OutBunch { ChIndex = 0, ChType = ChannelType.Control, BOpen = true, BReliable = true };
            foreach (byte b in ControlChannel.EncodeFString("HELLO P=1 REVISION=0 MINVER=2327 VER=2797"))
                hello.Data.WriteBits(b, 8);
            c.SendBunch(c.Channel(0, ChannelType.Control), hello);
            Check(sent.Count == 1 && Convert.ToHexString(sent[0]).Equals(capturedHex, StringComparison.OrdinalIgnoreCase),
                "NetConnection send path no longer byte-exact vs the captured HELLO");
        }

        // 2. MakeRelative lifts a wrapped id across the 14-bit boundary.
        Check(NetConnection.MakeRelative(1, 16383, 16384) == 16385, "MakeRelative did not lift 1 across the wrap to 16385");
        Check(NetConnection.MakeRelative(16383, 16384, 16384) == 16383, "MakeRelative mishandled a just-behind id");
        Check(NetConnection.MakeRelative(5, 5, 16384) == 5, "MakeRelative(x,x) != x");

        // 3. OutRec lifecycle: 3 reliable bunches, ack #0, then a gap ack that NAKs #1,
        //    then the tail ack that releases everything.
        {
            var sent = new List<byte[]>();
            var c = new NetConnection { SendPacket = sent.Add };
            var ch = c.Channel(0, ChannelType.Control);

            int[] pid = new int[3];
            for (int i = 0; i < 3; i++)
            {
                var b = new OutBunch { ChIndex = 0, ChType = ChannelType.Control, BOpen = i == 0, BReliable = true };
                foreach (byte x in ControlChannel.EncodeFString($"LINE {i}")) b.Data.WriteBits(x, 8);
                pid[i] = c.SendBunch(ch, b);
            }
            Check(pid is [0, 1, 2], $"packet ids were [{string.Join(",", pid)}], want [0,1,2]");
            Check(ch.UnackedCount == 3, $"OutRec {ch.UnackedCount} after 3 sends, want 3");
            Check(sent.Count == 3, $"{sent.Count} packets on the wire after 3 sends, want 3");

            c.OnAck(0);
            Check(ch.UnackedCount == 2, $"OutRec {ch.UnackedCount} after ack 0, want 2 (front released)");
            Check(ch.OpenAcked, "OpenAcked not set after the open bunch's packet was acked");

            c.OnAck(2);   // client skipped 1 -> NAK 1 -> resend as packet 3
            Check(c.OutPacketsLost == 1, $"OutPacketsLost {c.OutPacketsLost} after the gap, want 1");
            Check(sent.Count == 4, $"{sent.Count} packets after the NAK resend, want 4");
            var resent = IncomingPacket.Parse(sent[3]);
            Check(resent.PacketId == 3, $"resent packet id {resent.PacketId}, want 3");
            Check(resent.Bunches.Count == 1 && resent.Bunches[0].ChSequence == 2,
                "resend did not keep the original ChSequence 2");
            Check(resent.Bunches.Count == 1 && resent.Bunches[0].ControlLines is ["LINE 1"],
                "resend payload changed");
            Check(ch.UnackedCount == 2, $"OutRec {ch.UnackedCount} after the gap ack, want 2 (seq2 re-pending, seq3 acked but not at front)");

            c.OnAck(3);   // the resent packet lands
            Check(ch.UnackedCount == 0, $"OutRec {ch.UnackedCount} after the tail ack, want 0");
        }

        Console.WriteLine(fails.Count == 0
            ? "RELIABLE SELFTEST PASS: OutRec + gap-NAK resend + contiguous release behave per wire-format.md §5."
            : "RELIABLE SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;
    }

    // --- offline check: the package-map object-reference wire codec (m4 step 3A) ---
    // Round-trips ObjectRef through PackageMap.WriteRef / ReadRef and checks the bit
    // layout against wire-format.md §4 (UPackageMapLevel::SerializeObject,
    // FUN_1098cdb0): 1 bit bIsChannelRef, then Int(1023) ChIndex or Int(2^31) NetIndex.
    internal static int PackageMapSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        // 7n(3): the client resolves local refs against ExportMap positions, rather
        // than UObject.NetIndex. Pin both the Engine correction and the unchanged
        // GOGame case against the real shipped package set.
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
        string scriptDir = Path.Combine(repoRoot, "GOGame/ScriptFinalRelease");
        // FURY_SCRIPT_DIR points at a client install's GOGame/ScriptFinalRelease when
        // the packages are not checked out next to the server. Without them this one
        // pin is skipped (and says so); the codec checks below need no client files.
        scriptDir = Environment.GetEnvironmentVariable("FURY_SCRIPT_DIR") ?? scriptDir;
        if (!Directory.Exists(scriptDir))
            Console.WriteLine($"PACKAGEMAP SELFTEST: script packages not found at {scriptDir}; skipping the shipped-package index pin.");
        else using (var set = new ScriptPackageSet(scriptDir))
        {
            Check(set.GetCdoIndex("Engine", "GameReplicationInfo") == 6702,
                $"Engine.GameReplicationInfo CDO flat index = {set.GetCdoIndex("Engine", "GameReplicationInfo")}, want 6702");
            int? goCombatAvatarExport = set.GetExportTableIndex("GOGame", "Default__GOCombatAvatar");
            Check(goCombatAvatarExport is int exportIndex
                  && set.GetCdoIndex("GOGame", "GOCombatAvatar") == set.ObjectToIndex("GOGame", exportIndex),
                "GOGame.GOCombatAvatar CDO index did not equal its export-table position");
        }

        static (ObjectRef value, int bits, byte[] bytes) Encode(ObjectRef r)
        {
            var w = new BitWriter();
            PackageMap.WriteRef(w, r);
            return (r, w.BitLength, w.ToArray());
        }

        static ObjectRef RoundTrip(ObjectRef r, out int readBits)
        {
            var w = new BitWriter();
            PackageMap.WriteRef(w, r);
            var reader = new BitReader(w.ToArray());
            var back = PackageMap.ReadRef(reader);
            readBits = reader.BitPos;
            return back;
        }

        // 1. NULL: bit 1 (channel form) + Int(0, 1023) = 1 + 10 zero bits = 11 bits,
        //    bytes [0x01, 0x00].
        {
            var (_, bits, bytes) = Encode(ObjectRef.Null);
            Check(bits == 11, $"NULL ref encoded {bits} bits, want 11");
            Check(bytes.Length == 2 && bytes[0] == 0x01 && bytes[1] == 0x00,
                $"NULL ref bytes {Convert.ToHexString(bytes)}, want 0100");
            var back = RoundTrip(ObjectRef.Null, out int rb);
            Check(back.IsNull && rb == 11, "NULL ref did not round-trip");
        }

        // 2. Channel ref #2: bit 1 + Int(2, 1023). Value 2 in the 10-bit LSB-first
        //    field -> bit2 set -> byte0 = 0b00000101 = 0x05.
        {
            var (_, bits, bytes) = Encode(ObjectRef.FromChannel(2));
            Check(bits == 11, $"channel ref #2 encoded {bits} bits, want 11");
            Check(bytes.Length == 2 && bytes[0] == 0x05 && bytes[1] == 0x00,
                $"channel ref #2 bytes {Convert.ToHexString(bytes)}, want 0500");
        }

        // 3. Channel refs round-trip across the range, 0 (== NULL) to the ceiling.
        foreach (uint ci in new uint[] { 0, 1, 2, 511, 512, 1022 })
        {
            var back = RoundTrip(ObjectRef.FromChannel(ci), out _);
            Check(back.IsChannelRef && back.ChannelIndex == ci,
                $"channel ref #{ci} round-tripped to {back}");
            Check(back.IsNull == (ci == 0), $"channel ref #{ci} IsNull wrong");
        }

        // 4. Net-index ref: bit 0 + Int(x, 2^31) = 1 + 31 bits = 32 for value 0.
        {
            var (_, bits, _) = Encode(ObjectRef.FromNetIndex(0));
            Check(bits == 32, $"net-index ref 0 encoded {bits} bits, want 32");
        }
        foreach (uint ni in new uint[] { 0, 1, 42, 1234567, 0x3FFF_FFFF, 0x7FFF_FFFF })
        {
            var back = RoundTrip(ObjectRef.FromNetIndex(ni), out int rb);
            Check(!back.IsChannelRef && back.NetIndex == ni && rb == 32,
                $"net-index ref {ni} round-tripped to {back} in {rb} bits");
        }

        // 5. Out-of-range guards.
        Check(Throws(() => ObjectRef.FromChannel(1023)), "FromChannel(1023) did not throw (>= MAX_CHANNELS)");
        Check(Throws(() => ObjectRef.FromNetIndex(0x8000_0000)), "FromNetIndex(2^31) did not throw (31-bit field)");

        Console.WriteLine(fails.Count == 0
            ? "PACKAGEMAP SELFTEST PASS: object-ref codec matches wire-format.md §4 (bit layout + round-trip)."
            : "PACKAGEMAP SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;

        static bool Throws(Action a) { try { a(); return false; } catch (ArgumentOutOfRangeException) { return true; } }
    }

    // --- offline check: the FClassNetCache handle-space arithmetic (m4 step 4) ---
    // A synthetic 3-class chain — no packages needed. Checks root-first FieldsBase
    // accumulation, GetMaxIndex, and GetFromIndex resolution across the chain.
    internal static int ClassNetCacheSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        static NetFieldEntry P(int h, string n, string owner) =>
            new(h, n, owner, NetFieldKind.Property, "UIntProperty", 1, true, false);

        // root: 2 fields (handles 0,1)
        var root = new ClassNetCache("Root", null, new[] { P(0, "a", "Root"), P(1, "b", "Root") });
        // mid: 3 fields (handles 2,3,4)
        var mid = new ClassNetCache("Mid", root, new[] { P(2, "c", "Mid"), P(3, "d", "Mid"), P(4, "e", "Mid") });
        // leaf: 1 field (handle 5)
        var leaf = new ClassNetCache("Leaf", mid, new[] { P(5, "f", "Leaf") });

        Check(root.FieldsBase == 0 && root.GetMaxIndex() == 2, $"root base/max = {root.FieldsBase}/{root.GetMaxIndex()}, want 0/2");
        Check(mid.FieldsBase == 2 && mid.GetMaxIndex() == 5, $"mid base/max = {mid.FieldsBase}/{mid.GetMaxIndex()}, want 2/5");
        Check(leaf.FieldsBase == 5 && leaf.GetMaxIndex() == 6, $"leaf base/max = {leaf.FieldsBase}/{leaf.GetMaxIndex()}, want 5/6");

        Check(leaf.GetFromIndex(0)?.Name == "a", "leaf.GetFromIndex(0) should walk to Root.a");
        Check(leaf.GetFromIndex(3)?.Name == "d", "leaf.GetFromIndex(3) should walk to Mid.d");
        Check(leaf.GetFromIndex(5)?.Name == "f", "leaf.GetFromIndex(5) should be Leaf.f");
        Check(leaf.GetFromIndex(6) == null, "leaf.GetFromIndex(6) should be out of range (== GetMaxIndex)");
        Check(leaf.GetFromIndex(-1) == null, "leaf.GetFromIndex(-1) should be null");

        var all = leaf.AllFields().ToArray();
        Check(all.Length == 6 && all.Select(f => f.Handle).SequenceEqual(Enumerable.Range(0, 6)),
            $"AllFields handles = [{string.Join(",", all.Select(f => f.Handle))}], want [0..5]");
        Check(all.Select(f => f.Name).SequenceEqual(new[] { "a", "b", "c", "d", "e", "f" }), "AllFields order wrong");

        Console.WriteLine(fails.Count == 0
            ? "CLASSNETCACHE SELFTEST PASS: FieldsBase accumulation + GetMaxIndex + GetFromIndex per wire-format.md §2.1."
            : "CLASSNETCACHE SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;
    }

    // --- offline check: the per-type replicated-value serializers (m4 step 5) ---
    // Round-trips every wire form in wire-format.md §2.2 (+ the compressed
    // vector/rotator from §1) through ValueSerializer and asserts bit widths where
    // the spec pins them exactly.
    internal static int ValueSerializerSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        static (T value, int writeBits, int readBits) Trip<T>(Action<BitWriter> write, Func<BitReader, T> read)
        {
            var w = new BitWriter();
            write(w);
            var r = new BitReader(w.ToArray());
            var v = read(r);
            return (v, w.BitLength, r.BitPos);
        }

        // 1. appCeilLogTwo — the enum-width primitive (wire-format.md §0/§2.2).
        (uint arg, int want)[] clog =
        {
            (0, 0), (1, 0), (2, 1), (3, 2), (4, 2), (5, 3), (7, 3), (8, 3),
            (9, 4), (16, 4), (17, 5), (255, 8), (256, 8), (257, 9),
        };
        foreach (var (arg, want) in clog)
            Check(ValueSerializer.AppCeilLogTwo(arg) == want,
                $"AppCeilLogTwo({arg}) = {ValueSerializer.AppCeilLogTwo(arg)}, want {want}");

        // 2. bool — 1 inline bit.
        foreach (bool b in new[] { true, false })
        {
            var (v, wb, rb) = Trip(w => ValueSerializer.WriteBool(w, b), ValueSerializer.ReadBool);
            Check(v == b && wb == 1 && rb == 1, $"bool {b} round-trip ({wb}/{rb} bits)");
        }

        // 3. plain byte — 8 bits.
        foreach (byte b in new byte[] { 0, 1, 127, 128, 255 })
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteByte(w, b), ValueSerializer.ReadByte);
            Check(v == b && wb == 8, $"byte {b} round-trip ({wb} bits)");
        }

        // 4. enum byte — appCeilLogTwo(numEnums - 1) bits, NOT a ranged Int() (m4
        // 7o(11) seventeenth pass, disassembly-confirmed: the _MAX sentinel at index
        // numEnums-1 never gets a wire value, so only indices [0, numEnums-2] are
        // ever written and the width only has to cover those).
        (int numEnums, int width)[] enums = { (1, 0), (2, 0), (3, 1), (4, 2), (5, 2), (256, 8), (257, 8) };
        foreach (var (numEnums, width) in enums)
            for (int val = 0; val < Math.Max(1, numEnums - 1); val++)
            {
                int expect = width == 0 ? 0 : val;   // width 0 forces value 0 back
                var (v, wb, rb) = Trip(
                    w => ValueSerializer.WriteEnum(w, val, numEnums),
                    r => ValueSerializer.ReadEnum(r, numEnums));
                Check(v == expect && wb == width && rb == width,
                    $"enum {val}/{numEnums} -> {v} ({wb}/{rb} bits, want width {width})");
            }

        // 5. int32 — 4 LE bytes = 32 bits.
        foreach (int n in new[] { 0, 1, -1, 42, -12345, int.MinValue, int.MaxValue })
        {
            var (v, wb, rb) = Trip(w => ValueSerializer.WriteInt32(w, n), ValueSerializer.ReadInt32);
            Check(v == n && wb == 32 && rb == 32, $"int32 {n} round-trip ({wb}/{rb} bits)");
        }

        // 6. float — 32 bits, exact.
        foreach (float f in new[] { 0f, 1f, -1.5f, 3.14159f, float.MinValue, float.MaxValue, float.Epsilon })
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteFloat(w, f), ValueSerializer.ReadFloat);
            Check(BitConverter.SingleToUInt32Bits(v) == BitConverter.SingleToUInt32Bits(f) && wb == 32,
                $"float {f} round-trip ({wb} bits)");
        }

        // 6b. double — 64 bits, exact, and the on-wire bytes are little-endian
        // (m4 7o(11): UDoubleProperty::NetSerializeItem, wire-format.md §2.2).
        foreach (double d in new[] { 0d, 1d, -1.5d, 3.14159265358979d, double.MinValue, double.MaxValue, double.Epsilon })
        {
            var w = new BitWriter();
            ValueSerializer.WriteDouble(w, d);
            var wireBytes = w.ToArray();
            var r = new BitReader(wireBytes);
            double v = ValueSerializer.ReadDouble(r);
            Check(BitConverter.DoubleToUInt64Bits(v) == BitConverter.DoubleToUInt64Bits(d) && w.BitLength == 64,
                $"double {d} round-trip ({w.BitLength} bits)");
            Check(wireBytes.Length == 8 && wireBytes.SequenceEqual(BitConverter.GetBytes(d)),
                $"double {d} on-wire bytes != BitConverter.GetBytes (host is little-endian)");
        }

        // 7. FString — empty, ANSI, high-Latin-1 (still ANSI), and non-Latin-1 (UTF-16).
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteFString(w, ""), ValueSerializer.ReadFString);
            Check(v == "" && wb == 32, $"FString \"\" -> \"{v}\" ({wb} bits, want 32)");
        }
        foreach (var s in new[] { "EL1_Mortem", "GOGame.GOCombatGameEL1", "café" })
        {
            var (v, wb, rb) = Trip(w => ValueSerializer.WriteFString(w, s), ValueSerializer.ReadFString);
            Check(v == s && wb == 32 + (s.Length + 1) * 8 && rb == wb,
                $"FString ANSI \"{s}\" -> \"{v}\" ({wb} bits)");
        }
        {
            const string s = "Ω-❤";   // forces the UTF-16 path
            var (v, wb, _) = Trip(w => ValueSerializer.WriteFString(w, s), ValueSerializer.ReadFString);
            Check(v == s && wb == 32 + (s.Length + 1) * 16, $"FString UTF-16 \"{s}\" -> \"{v}\" ({wb} bits)");
        }
        // Pure-ASCII WriteFString must match ControlChannel.EncodeFString byte-for-byte.
        {
            var w = new BitWriter();
            ValueSerializer.WriteFString(w, "HELLO P=1");
            Check(w.ToArray().AsSpan().SequenceEqual(ControlChannel.EncodeFString("HELLO P=1")),
                "WriteFString diverges from ControlChannel.EncodeFString on pure ASCII");
        }

        // 8. object ref — delegates to the step-3A codec.
        foreach (var reference in new[] { ObjectRef.Null, ObjectRef.FromChannel(7), ObjectRef.FromNetIndex(6686) })
        {
            var (v, _, _) = Trip(w => ValueSerializer.WriteObject(w, reference), ValueSerializer.ReadObject);
            Check(v == reference, $"object ref {reference} round-trip -> {v}");
        }

        // 9. compressed vector — truncates to whole units; (0,0,0) is exactly 11 bits
        //    (Int(20) of 0 = 5 bits, then 3 x Int(4) of the biased 0 = 3 x 2 bits).
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteVectorCompressed(w, 0, 0, 0), ValueSerializer.ReadVectorCompressed);
            Check(v == (0f, 0f, 0f) && wb == 11, $"vector (0,0,0) -> {v} ({wb} bits, want 11)");
        }
        foreach (var (x, y, z) in new[] { (100.9f, -50.1f, 12f), (1234.7f, -2000.2f, 0f), (-8000f, 63.5f, 8191.9f) })
        {
            var (v, _, _) = Trip(w => ValueSerializer.WriteVectorCompressed(w, x, y, z), ValueSerializer.ReadVectorCompressed);
            var want = ((float)(int)x, (float)(int)y, (float)(int)z);
            Check(v == want, $"vector ({x},{y},{z}) -> {v}, want (truncated) {want}");
        }

        // 10. compressed rotator — (0,0,0) is 3 bits; zero-low-byte angles round-trip.
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteRotatorCompressed(w, 0, 0, 0), ValueSerializer.ReadRotatorCompressed);
            Check(v == (0, 0, 0) && wb == 3, $"rotator (0,0,0) -> {v} ({wb} bits, want 3)");
        }
        {
            var (v, wb, _) = Trip(w => ValueSerializer.WriteRotatorCompressed(w, 0x1000, 0x2000, 0), ValueSerializer.ReadRotatorCompressed);
            Check(v == (0x1000, 0x2000, 0) && wb == (1 + 8) + (1 + 8) + 1,
                $"rotator (0x1000,0x2000,0) -> {v} ({wb} bits, want 19)");
        }
        foreach (var (p, yw, rl) in new[] { (0x4000, 0x8000, 0xC000), (0xFF00, 0, 0x0100) })
        {
            var (v, _, _) = Trip(w => ValueSerializer.WriteRotatorCompressed(w, p, yw, rl), ValueSerializer.ReadRotatorCompressed);
            Check(v == (p, yw, rl), $"rotator ({p:X},{yw:X},{rl:X}) -> {v}");
        }

        // 11. recursive flat struct — members back to back, no framing: total bits ==
        //     sum of the parts, and each member reads back in Children order.
        {
            var w = new BitWriter();
            ValueSerializer.WriteStruct(w, new Action<BitWriter>[]
            {
                bw => ValueSerializer.WriteVectorCompressed(bw, 0, 0, 0),   // 11 bits
                bw => ValueSerializer.WriteInt32(bw, -7),                    // 32 bits
                bw => ValueSerializer.WriteBool(bw, true),                   // 1 bit
            });
            Check(w.BitLength == 11 + 32 + 1, $"flat struct is {w.BitLength} bits, want 44 (no framing)");

            var r = new BitReader(w.ToArray());
            var vec = ValueSerializer.ReadVectorCompressed(r);
            int n = ValueSerializer.ReadInt32(r);
            bool b = ValueSerializer.ReadBool(r);
            Check(vec == (0f, 0f, 0f) && n == -7 && b && r.BitPos == 44, "flat struct did not read back in order");
        }

        // 12. dynamic array — writes nothing.
        {
            var w = new BitWriter();
            ValueSerializer.WriteDynamicArray(w);
            Check(w.BitLength == 0, $"dynamic array wrote {w.BitLength} bits, want 0 (return-1 stub, wire-format.md §2.2)");
        }

        Console.WriteLine(fails.Count == 0
            ? "VALUESERIALIZER SELFTEST PASS: per-type value forms match wire-format.md §2.2 / §1 (round-trip + bit widths)."
            : "VALUESERIALIZER SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;
    }

    // --- offline check: the ReplicateActor equivalent (m4 step 6) ---
    // Synthetic ClassNetCache + ReplicatedActor, no packages. Exercises the
    // channel-open record (§1), the (handle, element?, value) property block (§2),
    // replication{} condition gating (§3, both polarities), the static-array element
    // byte, and the no-partial-bunch split (§6).
    internal static int ActorReplicatorSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        static NetFieldEntry Prop(int h, string n, string owner, string type, int dim = 1) =>
            new(h, n, owner, NetFieldKind.Property, type, dim, Reliable: true, IsDynamicArray: type == "UArrayProperty");

        // Actor[0..4) + GameReplicationInfo[4..8). Names/owners match
        // ReplicationConditions so the real transcribed predicates run.
        var actorCache = new ClassNetCache("Actor", null, new[]
        {
            Prop(0, "RemoteRole", "Actor", "UByteProperty"),
            Prop(1, "Role", "Actor", "UByteProperty"),
            Prop(2, "Location", "Actor", "UStructProperty"),
            Prop(3, "bHidden", "Actor", "UBoolProperty"),
        });
        var griCache = new ClassNetCache("GameReplicationInfo", actorCache, new[]
        {
            Prop(4, "GameClass", "GameReplicationInfo", "UClassProperty"),
            Prop(5, "MatchID", "GameReplicationInfo", "UIntProperty"),
            Prop(6, "RemainingMinute", "GameReplicationInfo", "UIntProperty"),
            Prop(7, "Teams", "GameReplicationInfo", "UObjectProperty", dim: 2),
        });
        Check(griCache.GetMaxIndex() == 8, $"synthetic GRI GetMaxIndex {griCache.GetMaxIndex()}, want 8");

        const int NetRoles = 4;   // ENetRole, exercised as a 4-value enum here
        var actor = new ReplicatedActor
        {
            ClassName = "GameReplicationInfo",
            Archetype = ObjectRef.FromNetIndex(6686),
            IsDynamic = true,
            Location = (100.9f, -50.1f, 12f),
            BNetInitialRotation = false,
            Values = new Dictionary<string, RepValue>
            {
                ["RemoteRole"] = RepValue.NetRole(ENetRole.SimulatedProxy, NetRoles),
                ["Role"] = RepValue.NetRole(ENetRole.Authority, NetRoles),
                ["bHidden"] = new RepValue.BoolValue(true),
                ["GameClass"] = new RepValue.ObjectValue(ObjectRef.FromNetIndex(1234)),
                ["MatchID"] = new RepValue.IntValue(42),
                ["RemainingMinute"] = new RepValue.IntValue(9),
            },
            ArrayValues = new Dictionary<string, IReadOnlyDictionary<int, RepValue>>
            {
                ["Teams"] = new Dictionary<int, RepValue>
                {
                    [0] = new RepValue.ObjectValue(ObjectRef.FromNetIndex(11)),
                    [1] = new RepValue.ObjectValue(ObjectRef.FromNetIndex(22)),
                },
            },
        };

        var initialCtx = new RepContext
        {
            Role = ENetRole.Authority,
            RemoteRole = ENetRole.SimulatedProxy,
            BNetInitial = true,
            BNetOwner = true,
            BNetDirty = true,
            BSkipActorPropertyReplication = true,   // GRI/PRI class default (Info.uc)
        };

        // 1. open record: archetype ref + compressed Location, round-trips exactly.
        {
            var open = ActorReplicator.BuildOpenRecord(actor);
            var r = new BitReader(open.ToArray());
            var arch = PackageMap.ReadRef(r);
            var (x, y, z) = ValueSerializer.ReadVectorCompressed(r);
            Check(!arch.IsChannelRef && arch.NetIndex == 6686, $"open record archetype ref {arch}, want netidx 6686");
            Check((x, y, z) == (100f, -50f, 12f), $"open record Location {(x, y, z)}, want (100,-50,12) truncated");
            Check(r.BitPos == open.BitLength, $"open record has {open.BitLength - r.BitPos} trailing bits");
        }

        // 2. property block on the initial-owning-client context: RemainingMinute is
        //    gated on !bNetInitial, so it is the one excluded; everything else in.
        {
            var items = ActorReplicator.BuildItems(actor, griCache, initialCtx);
            var seq = items.Select(it => (it.Handle, it.Element)).ToArray();
            var want = new (int, int?)[] { (0, null), (1, null), (3, null), (4, null), (5, null), (7, 0), (7, 1) };
            Check(seq.SequenceEqual(want),
                $"initial item sequence [{string.Join(",", seq)}], want [{string.Join(",", want)}] (RemainingMinute excluded)");

            // decode the packed bunch back: skip the open record, then walk items.
            var bunches = ActorReplicator.BuildInitialBunches(actor, griCache, initialCtx, chIndex: 3);
            Check(bunches.Count == 1, $"{bunches.Count} bunch(es) for the small initial set, want 1");
            Check(bunches[0].BOpen && bunches[0].ChType == ChannelType.Actor && bunches[0].ChIndex == 3,
                "first bunch is not bOpen / ChType=Actor / ChIndex=3");

            var open = ActorReplicator.BuildOpenRecord(actor);
            var rr = new BitReader(bunches[0].Data.ToArray());
            rr.Seek(open.BitLength);
            var got = new List<(int, int?)>();
            int max = griCache.GetMaxIndex();
            for (int k = 0; k < want.Length; k++)
            {
                int h = (int)rr.ReadInt((uint)max);
                var f = griCache.GetFromIndex(h)!;
                int? el = f.ArrayDim > 1 ? (int)rr.ReadBits(8) : null;
                // consume the value so the next handle aligns
                switch (f.Name)
                {
                    case "RemoteRole": case "Role": _ = ValueSerializer.ReadEnum(rr, NetRoles); break;
                    case "bHidden": _ = ValueSerializer.ReadBool(rr); break;
                    case "GameClass": case "Teams": _ = ValueSerializer.ReadObject(rr); break;
                    case "MatchID": _ = ValueSerializer.ReadInt32(rr); break;
                }
                got.Add((h, el));
            }
            Check(got.SequenceEqual(want), $"decoded item sequence [{string.Join(",", got)}], want [{string.Join(",", want)}]");
            Check(rr.BitPos == bunches[0].Data.BitLength,
                $"{bunches[0].Data.BitLength - rr.BitPos} unconsumed bits after the last property (want 0 — no terminator)");
        }

        // 3. condition gating, other polarity: !bNetInitial + bNetDirty -> now
        //    RemainingMinute IS replicated and the bNetInitial-only GameClass is NOT.
        {
            var ctx = initialCtx with { BNetInitial = false };
            var names = ActorReplicator.BuildItems(actor, griCache, ctx).Select(it => it.Name).ToHashSet();
            Check(names.Contains("RemainingMinute"), "RemainingMinute should replicate when !bNetInitial");
            Check(!names.Contains("GameClass"), "GameClass should NOT replicate when !bNetInitial");
            Check(names.Contains("MatchID"), "MatchID (bNetDirty) should still replicate");
        }

        // 4. static-array element byte is really on the wire (handle 7, then a byte).
        {
            var one = new ReplicatedActor
            {
                ClassName = "GameReplicationInfo",
                Archetype = ObjectRef.FromNetIndex(1),
                IsDynamic = false,
                ArrayValues = new Dictionary<string, IReadOnlyDictionary<int, RepValue>>
                {
                    ["Teams"] = new Dictionary<int, RepValue> { [1] = new RepValue.ObjectValue(ObjectRef.FromNetIndex(9)) },
                },
            };
            var items = ActorReplicator.BuildItems(one, griCache, initialCtx);
            Check(items.Count == 1 && items[0].Element == 1, "single Teams[1] item with Element == 1");
            var r = new BitReader(items[0].Bits.ToArray());
            int h = (int)r.ReadInt((uint)griCache.GetMaxIndex());
            int el = (int)r.ReadBits(8);
            var v = ValueSerializer.ReadObject(r);
            Check(h == 7 && el == 1 && v.NetIndex == 9, $"Teams[1] decoded h{h} el{el} -> {v}");
        }

        // 5. no partial bunches (wire-format.md §6): a property block wider than the
        //    ~4015-bit payload cap splits across bunches, never mid-property. Two
        //    GRI-owned props carrying big flat structs (~2240 bits each) force it.
        {
            var big = Enumerable.Range(0, 70).Select(k => (RepValue)new RepValue.IntValue(k)).ToList(); // 70*32 = 2240b
            var inflated = new ReplicatedActor
            {
                ClassName = "GameReplicationInfo",
                Archetype = ObjectRef.FromNetIndex(1),
                IsDynamic = false,
                Values = new Dictionary<string, RepValue>
                {
                    ["GameClass"] = new RepValue.StructValue(big),   // ~2240 bits, passes the bNetInitial && Authority rule
                    ["MatchID"] = new RepValue.StructValue(big),     // ~2240 bits, passes the bNetDirty && Authority rule
                    ["RemainingMinute"] = new RepValue.StructValue(big), // excluded here (!bNetInitial)
                },
            };
            var split = ActorReplicator.BuildInitialBunches(inflated, griCache, initialCtx, chIndex: 5);
            Check(split.Count >= 2, $"~4480 bits of properties should split into >=2 bunches, got {split.Count}");
            Check(split.First().BOpen && split.Skip(1).All(b => !b.BOpen), "split: first bunch bOpen, continuations not");
            Check(split.All(b => b.ChType == ChannelType.Actor && b.ChIndex == 5), "split bunches on the wrong channel");
            Check(split.All(b => b.Data.BitLength <= OutBunch.MaxPayloadBits), "a split bunch exceeds the payload cap");

            // every item lands whole in exactly one bunch (bit totals add up).
            int itemBits = ActorReplicator.BuildItems(inflated, griCache, initialCtx).Sum(it => it.BitLength);
            int openBits = ActorReplicator.BuildOpenRecord(inflated).BitLength;
            Check(split.Sum(b => b.Data.BitLength) == openBits + itemBits,
                "packed bunch bits != open record + sum of item bits (a property was split or dropped)");
        }

        // 6. guards.
        {
            bool typoThrew = false;
            try { ActorReplicator.BuildItems(actor with { Values = new Dictionary<string, RepValue> { ["Nope"] = new RepValue.IntValue(0) } }, griCache, initialCtx); }
            catch (ArgumentException) { typoThrew = true; }
            Check(typoThrew, "an unknown property name should throw ArgumentException");

            bool untranscribedThrew = false;
            try { ReplicationConditions.ShouldReplicate("UntranscribedTestClass", "weaponType", initialCtx); }
            catch (NotSupportedException) { untranscribedThrew = true; }
            Check(untranscribedThrew, "an untranscribed class should throw NotSupportedException (the no-guess rule)");

            Check(!ReplicationConditions.ShouldReplicate("GOStitchedPawn", "BodyData", initialCtx),
                "incomplete appearance must not replicate body data");
            var appearanceCtx = initialCtx with { BIsBodyDataComplete = true };
            Check(ReplicationConditions.ShouldReplicate("GOStitchedPawn", "BodyData", appearanceCtx),
                "complete appearance must replicate body data");
            Check(!ReplicationConditions.ShouldReplicate("GOStitchedPawn", "BodyData",
                appearanceCtx with { BDoesReplicateBodyData = false }),
                "body-data replication opt-out must be respected");
        }

        Console.WriteLine(fails.Count == 0
            ? "ACTORREPLICATOR SELFTEST PASS: open record + (handle,element?,value) block + condition gating + no-partial split (wire-format.md 1-3, 6)."
            : "ACTORREPLICATOR SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;
    }

    // --- offline check: the ArenaSession channel orchestrator (m4 step 7) ---
    // Synthetic cache + SessionActors + a capturing NetConnection, no packages.
    // Exercises: channel indexing from 1 in dependency order; one bOpen ChType=Actor
    // bunch per actor on Pump; a cross-actor ref held back until the target channel
    // is OpenAcked, then sent as a non-open update bunch carrying a channel ref;
    // Pump idempotency; the dangling-target guard.
    internal static int ArenaSessionSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        static NetFieldEntry Prop(int h, string n, string owner, string type) =>
            new(h, n, owner, NetFieldKind.Property, type, 1, Reliable: true, IsDynamicArray: false);

        // Actor[0..2) identity + Controller[2..4) with the cross-ref properties.
        var actorCache = new ClassNetCache("Actor", null, new[]
        {
            Prop(0, "RemoteRole", "Actor", "UByteProperty"),
            Prop(1, "Role", "Actor", "UByteProperty"),
        });
        var ctrlCache = new ClassNetCache("Controller", actorCache, new[]
        {
            Prop(2, "Pawn", "Controller", "UObjectProperty"),
            Prop(3, "PlayerReplicationInfo", "Controller", "UObjectProperty"),
        });

        const int NetRoles = 4;
        var ctx = new RepContext
        {
            Role = ENetRole.Authority,
            RemoteRole = ENetRole.SimulatedProxy,
            BNetInitial = true,
            BNetOwner = true,
            BNetDirty = true,
        };
        SessionActor Actor(string name, ClassNetCache cache, Dictionary<string, string>? refs = null) => new()
        {
            Name = name,
            ClassName = cache.ClassName,
            Cache = cache,
            Archetype = ObjectRef.FromNetIndex(100),
            IsDynamic = true,
            Location = (0f, 0f, 0f),
            ScalarValues = new Dictionary<string, RepValue>
            {
                ["RemoteRole"] = RepValue.NetRole(ENetRole.SimulatedProxy, NetRoles),
                ["Role"] = RepValue.NetRole(ENetRole.Authority, NetRoles),
            },
            CrossRefs = refs ?? new Dictionary<string, string>(),
            InitialContext = ctx,
        };

        // 1. dangling cross-ref target -> ctor throws.
        {
            bool threw = false;
            try
            {
                _ = new ArenaSession(new NetConnection(),
                    new[] { Actor("PC", ctrlCache, new Dictionary<string, string> { ["Pawn"] = "Ghost" }) });
            }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "a cross-ref to an actor not in the session should throw");
        }

        var sent = new List<byte[]>();
        var conn = new NetConnection { SendPacket = sent.Add };
        var session = new ArenaSession(conn, new[]
        {
            Actor("GRI", actorCache),
            Actor("PRI", actorCache),
            Actor("PC", ctrlCache, new Dictionary<string, string> { ["PlayerReplicationInfo"] = "PRI" }),
        });

        // 2. channel indexing: 1,2,3 in dependency order.
        Check(session.Channels.SequenceEqual(new[] { ("GRI", 1), ("PRI", 2), ("PC", 3) }),
            $"channels = [{string.Join(",", session.Channels)}], want [(GRI,1),(PRI,2),(PC,3)]");

        // 3. first Pump opens all three; PC's PRI ref is deferred (PRI not acked).
        session.Pump();
        Check(sent.Count == 3, $"{sent.Count} packet(s) after the first Pump, want 3");
        var opens = sent.Select(p => IncomingPacket.Parse(p)).ToArray();
        for (int i = 0; i < 3; i++)
        {
            var b = opens[i].Bunches.Single();
            Check(b.ChIndex == i + 1 && b.BOpen && b.BReliable,
                $"open bunch {i} is ch{b.ChIndex} bOpen={b.BOpen} reliable={b.BReliable}, want ch{i + 1} bOpen reliable");
        }
        Check(!session.Complete, "session should not be Complete with a deferred ref outstanding");

        // The PC open bunch (packet 2) must NOT contain handle 3 — only Role/RemoteRole.
        {
            var pc = opens[2].Bunches.Single();
            var r = new BitReader(pc.PayloadBytes);
            // open record: archetype ref + compressed Location(0,0,0).
            _ = PackageMap.ReadRef(r);
            _ = ValueSerializer.ReadVectorCompressed(r);
            var handles = new List<int>();
            int max = ctrlCache.GetMaxIndex();
            while (r.BitPos < pc.DataBits && handles.Count <= 4)
            {
                handles.Add((int)r.ReadInt((uint)max));
                _ = ValueSerializer.ReadEnum(r, NetRoles);   // both Role and RemoteRole are enum bytes
            }
            Check(handles.SequenceEqual(new[] { 0, 1 }) && r.BitPos == pc.DataBits,
                $"PC open bunch handles = [{string.Join(",", handles)}], want [0,1] (no deferred ref)");
        }

        // 4. ack the open packets in order (0 = GRI, 1 = PRI) -> PRI channel
        //    OpenAcked -> next Pump sends PC an update bunch carrying
        //    PlayerReplicationInfo = channel ref 2. (Acking 1 without 0 first would
        //    gap-NAK packet 0 — the client acks in order, so mirror that.)
        conn.OnAck(0);
        conn.OnAck(1);
        session.Pump();
        Check(sent.Count == 4, $"{sent.Count} packet(s) after acking PRI + Pump, want 4");
        {
            var upd = IncomingPacket.Parse(sent[3]).Bunches.Single();
            Check(upd.ChIndex == 3 && !upd.BOpen && upd.BReliable,
                $"update bunch is ch{upd.ChIndex} bOpen={upd.BOpen}, want ch3 non-open reliable");
            Check(upd.ChSequence == 2, $"update bunch ChSequence {upd.ChSequence}, want 2 (second reliable on ch3)");
            var r = new BitReader(upd.PayloadBytes);
            int h = (int)r.ReadInt((uint)ctrlCache.GetMaxIndex());
            var reference = PackageMap.ReadRef(r);
            Check(h == 3, $"update bunch handle {h}, want 3 (PlayerReplicationInfo)");
            Check(reference.IsChannelRef && reference.ChannelIndex == 2,
                $"update bunch ref {reference}, want channel ref #2 (PRI's channel)");
            Check(r.BitPos == upd.DataBits, $"{upd.DataBits - r.BitPos} trailing bits in the update bunch, want 0");
        }

        // 5. idempotent + Complete.
        session.Pump();
        Check(sent.Count == 4, $"a no-op Pump sent {sent.Count - 4} extra packet(s)");
        Check(session.Complete, "session should be Complete once every ref is sent");

        Console.WriteLine(fails.Count == 0
            ? "ARENASESSION SELFTEST PASS: channel order + one bOpen bunch/actor + deferred cross-ref -> channel-ref update (wire-format.md §4, step 7)."
            : "ARENASESSION SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;
    }

    // --- offline check: client movement RPC receive path (Phase 4a) -----------
    internal static int MovementRpcSelfTest()
    {
        var cache = new ClassNetCache("PlayerController", null, new[]
        {
            new NetFieldEntry(0, "ServerMove", "PlayerController", NetFieldKind.Function,
                "function", 1, false, false),
            new NetFieldEntry(1, "DualServerMove", "PlayerController", NetFieldKind.Function,
                "function", 1, false, false),
            new NetFieldEntry(2, "ClientAckGoodMove", "PlayerController", NetFieldKind.Function,
                "function", 1, false, false),
        });

        var server = ActorReplicator.BuildFunctionCallBunch("ServerMove", new RepValue[]
        {
            new RepValue.FloatValue(12.5f),
            new RepValue.VectorValue(10, -20, 30),
            new RepValue.VectorValue(-6470, 3197, 4311),
            new RepValue.ByteValue(3),
            new RepValue.ByteValue(4),
            new RepValue.IntValue(unchecked((int)0x89ABCDEF)),
        }, cache, 3);
        var dual = ActorReplicator.BuildFunctionCallBunch("DualServerMove", new RepValue[]
        {
            new RepValue.FloatValue(11.5f),
            new RepValue.VectorValue(1, 2, 3),
            new RepValue.ByteValue(5),
            new RepValue.IntValue(6),
            new RepValue.FloatValue(12.5f),
            new RepValue.VectorValue(10, -20, 30),
            new RepValue.VectorValue(-6470, 3197, 4311),
            new RepValue.ByteValue(7),
            new RepValue.ByteValue(8),
            new RepValue.IntValue(9),
        }, cache, 3);

        // One actor bunch can contain more than one call (seen live in the original
        // m4-7o-recon capture), so exercise the stream loop as well as each signature.
        dual.Data.Append(server.Data);
        var incoming = new IncomingBunch
        {
            ChIndex = 3,
            ChType = ChannelType.None,
            DataBits = dual.DataBits,
            PayloadBytes = dual.Data.ToArray(),
        };
        bool ok = MovementRpcDecoder.TryDecodeAll(incoming, cache, out var moves, out var error)
            && error is null
            && moves.Count == 2
            && moves[0].FunctionName == "DualServerMove"
            && moves[0].TimeStamp0 == 11.5f
            && moves[0].LatestTimeStamp == 12.5f
            && moves[0].ClientLoc == (-6470f, 3197f, 4311f)
            && moves[1].FunctionName == "ServerMove"
            && moves[1].LatestTimeStamp == 12.5f
            && moves[1].NewFlags == 3
            && moves[1].View == unchecked((int)0x89ABCDEF);

        Console.WriteLine(ok
            ? "MOVEMENT RPC SELFTEST PASS: ServerMove + DualServerMove presence-bit parameters and multi-call bunch framing round-trip exactly."
            : $"MOVEMENT RPC SELFTEST FAIL: moves={moves.Count}, error={error ?? "none"}");
        return ok ? 0 : 1;
    }

    // --- offline check: the USES/HAVE package negotiation (m4 step 7c) ---
    // No packages — a synthetic PackageSlice drives FormatUsesLine, and ParseHave is
    // round-tripped against both key spellings (VERSIONID= and GUID=).
    internal static int PackageNegotiationSelfTest()
    {
        var fails = new List<string>();
        void Check(bool cond, string what) { if (!cond) fails.Add(what); }

        const string Guid32 = "78605B61AABBCCDD0011223344556677";
        const string PostGuidHex = "0BADF00D";
        var slice = new PackageSlice(
            Slot: 4, Name: "GOGame", ObjectBase: 12345, ObjectCount: 6789, Generations: 2,
            Guid: Guid32, PackageFlags: 0x00000009, FileSize: 15734924,
            D0Version: 0x00240197, D0PostGuid: 0x0BADF00D);

        // 7g: VERSIONID is 40 hex = 5 dwords. 7l: the default form is the 32-hex FGuid
        // with the Fury post-GUID dword APPENDED (D0Mode.TrailerPostGuid) -- no leading
        // dword. GuidXor is the XOR fold of the four FGuid dwords, kept as a refuted probe.
        const string GuidXor = "969FD3F8";     // 78605B61 ^ AABBCCDD ^ 00112233 ^ 44556677
        Check(PackageNegotiation.GuidXorD0(Guid32) == 0x969FD3F8u, "GuidXorD0 fold wrong");
        string vid = PackageNegotiation.FormatVersionId(slice);
        Check(vid == Guid32 + PostGuidHex, $"default VERSIONID (7l trailer form) wrong: {vid}");
        Check(vid.Length == 40, $"VERSIONID must be exactly 40 hex chars (7g gate), got {vid.Length}");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.TrailerPostGuid) == Guid32 + PostGuidHex,
            "d0=trailer VERSIONID wrong");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.GuidXor) == GuidXor + Guid32,
            "d0=guidxor VERSIONID wrong (refuted 7l, kept as probe)");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.Version) == "00240197" + Guid32,
            "d0=version VERSIONID wrong (refuted 7i, kept as probe)");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.PostGuid) == PostGuidHex + Guid32,
            "d0=postguid VERSIONID wrong (prefix probe; trailer form is the RE'd one)");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.Zero) == "00000000" + Guid32,
            "d0=zero VERSIONID wrong");
        Check(PackageNegotiation.FormatVersionId(slice, PackageNegotiation.D0Mode.None) == Guid32,
            "d0=none VERSIONID should be the bare 32-hex FGuid");
        Check(PackageNegotiation.FormatVersionId(slice, d0Override: 0xDEADBEEF) == "DEADBEEF" + Guid32,
            "d0Override VERSIONID wrong");

        // Default (Omit): no BASEPKG= token at all — sending one corrupts the client's
        // guid compare (FUN_1096F730 aliases BASEPKG onto guid dwords 1/2), step 7e.
        string omit = PackageNegotiation.FormatUsesLine(slice);
        Check(omit == "USES VERSIONID=" + Guid32 + PostGuidHex + " PKG=GOGame FLAGS=9 SIZE=15734924 GEN=2",
            $"USES omit-BASEPKG line wrong: {omit}");
        string self = PackageNegotiation.FormatUsesLine(slice, PackageNegotiation.BasePkgMode.SelfName);
        Check(self == "USES VERSIONID=" + Guid32 + PostGuidHex + " PKG=GOGame FLAGS=9 SIZE=15734924 GEN=2 BASEPKG=GOGame",
            $"USES self-name line wrong: {self}");
        string empty = PackageNegotiation.FormatUsesLine(slice, PackageNegotiation.BasePkgMode.Empty);
        Check(empty.EndsWith(" BASEPKG=", StringComparison.Ordinal), $"USES empty-BASEPKG line wrong: {empty}");

        // FLAGS is %i — the high bit must survive as the same bit pattern.
        var hi = slice with { PackageFlags = 0x80000001 };
        Check(PackageNegotiation.FormatUsesLine(hi).Contains(" FLAGS=-2147483647 "),
            "high-bit PackageFlags did not reinterpret as a signed %i value");

        // 7e/7h probe knobs: GEN= override, the guid key spelling, and d0 = none.
        string genK = PackageNegotiation.FormatUsesLine(
            slice, genOverride: 1, idKey: "GUID", d0Mode: PackageNegotiation.D0Mode.None);
        Check(genK == "USES GUID=" + Guid32 + " PKG=GOGame FLAGS=9 SIZE=15734924 GEN=1",
            $"USES gen/key/d0 override line wrong: {genK}");

        Check(PackageNegotiation.ParseD0Mode(null) == PackageNegotiation.D0Mode.TrailerPostGuid, "default d0 mode should be trailer (7l)");
        Check(PackageNegotiation.ParseD0Mode("trailer") == PackageNegotiation.D0Mode.TrailerPostGuid, "'trailer' d0 mode");
        Check(PackageNegotiation.ParseD0Mode("guidxor") == PackageNegotiation.D0Mode.GuidXor, "'guidxor' d0 mode");
        Check(PackageNegotiation.ParseD0Mode("version") == PackageNegotiation.D0Mode.Version, "'version' d0 mode");
        Check(PackageNegotiation.ParseD0Mode("postguid") == PackageNegotiation.D0Mode.PostGuid, "'postguid' d0 mode");
        Check(PackageNegotiation.ParseD0Mode("zero") == PackageNegotiation.D0Mode.Zero, "'zero' d0 mode");
        Check(PackageNegotiation.ParseD0Mode("none") == PackageNegotiation.D0Mode.None, "'none' d0 mode");
        Check(Throws(() => PackageNegotiation.ParseD0Mode("bogus")), "unknown d0 mode should throw");

        Check(PackageNegotiation.ParseBasePkgMode(null) == PackageNegotiation.BasePkgMode.Omit, "default BASEPKG mode should be omit");
        Check(PackageNegotiation.ParseBasePkgMode("self") == PackageNegotiation.BasePkgMode.SelfName, "'self' BASEPKG mode");
        Check(PackageNegotiation.ParseBasePkgMode("empty") == PackageNegotiation.BasePkgMode.Empty, "'empty' BASEPKG mode");
        Check(Throws(() => PackageNegotiation.ParseBasePkgMode("bogus")), "unknown BASEPKG mode should throw");

        var h1 = PackageNegotiation.ParseHave("HAVE VERSIONID=78605B61AABBCCDD0011223344556677 GEN=2");
        Check(h1 is { Guid: "78605B61AABBCCDD0011223344556677", Gen: 2, UsedVersionIdKey: true }, $"HAVE VERSIONID parse: {h1}");
        var h2 = PackageNegotiation.ParseHave("HAVE GUID=DEADBEEF00000000DEADBEEF00000000 GEN=1");
        Check(h2 is { Guid: "DEADBEEF00000000DEADBEEF00000000", Gen: 1, UsedVersionIdKey: false }, $"HAVE GUID parse: {h2}");
        Check(PackageNegotiation.ParseHave("WELCOME LEVEL=EL1_Mortem") is null, "non-HAVE line should parse to null");
        Check(PackageNegotiation.ParseHave("HAVE GEN=3") is null, "HAVE with no id should parse to null");

        Console.WriteLine(fails.Count == 0
            ? "PACKAGENEGOTIATION SELFTEST PASS: 40-hex VERSIONID (7g) + 7l trailer form + prefix probe modes + BASEPKG modes + HAVE parse (wire-format.md §4)."
            : "PACKAGENEGOTIATION SELFTEST FAIL:\n  - " + string.Join("\n  - ", fails));
        return fails.Count == 0 ? 0 : 1;

        static bool Throws(Action a) { try { a(); return false; } catch (ArgumentException) { return true; } }
    }
}
