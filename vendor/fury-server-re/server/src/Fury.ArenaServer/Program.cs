using System.Net;
using System.Net.Sockets;
using System.Text;
using Fury.ArenaServer;
using Fury.Net;
using Fury.Packages;

// Fury arena server: a from-scratch UDP server that speaks the UE3 replication
// protocol of the shipped client (build 35256). The decompiled script is the
// specification; research/phase3/re/wire-format.md is the wire layout.
//
// This file is the host: argument parsing, the UDP receive loop, and the
// control-channel reply state machine
//
//   HELLO -> CHALLENGE, LOGIN -> [USES x N] + WELCOME, CRC x 11, JOIN -> actor channels
//
// Reliable delivery lives in Fury.Net.NetConnection, actor replication in
// Fury.Packages.ArenaSession. Offline modes (--selftest, --replay, --packages,
// --classcache, --replicate, --session, --movement-replay) are in SelfTests.cs
// and Reports.cs. Every flag is listed in server/README.md.

const string BindAddress = "127.0.0.1";
const int ArenaPort = 7777;

// The version tuple the server must accept (step-1 capture, DECODE_SUMMARY.txt).
var expectedHello = new Dictionary<string, string>
{
    ["P"] = "1", ["REVISION"] = "0", ["MINVER"] = "2327", ["VER"] = "2797",
};

// Candidate replies. CHALLENGE is confirmed (m2). WELCOME is the probe:
// UT2004-era `WELCOME LEVEL=<url> LNAME=<..> GAME=<class> GNAME=<..>`; early UE3
// `UWorld::WelcomePlayer` sends level name + game class. Try the minimal pair
// first; alternates to try if the client ignores it are noted in the phase log.
const string DefaultChallenge = "CHALLENGE NONCE=0 VER=2797 MINVER=2327";
const string DefaultWelcome = "WELCOME LEVEL=EL1_Mortem GAME=GOGame.GOCombatGameEL1";

if (args.Contains("--replay"))
{
    int i = Array.IndexOf(args, "--replay");
    string dir = i + 1 < args.Length ? args[i + 1] : ".";
    var files = new[] { "cap_*.bin.*", "rx_*.bin", "tx_*.bin" }
        .SelectMany(p => Directory.GetFiles(dir, p))
        .OrderBy(f => f, StringComparer.Ordinal).ToArray();
    Console.WriteLine($"replaying {files.Length} capture file(s) from {dir}");
    foreach (var file in files)
        Console.WriteLine($"{Path.GetFileName(file),-22} {IncomingPacket.Parse(File.ReadAllBytes(file))}");
    return 0;
}

if (args.Contains("--selftest"))
{
    return SelfTests.RunAll();
}

if (args.Contains("--packages"))
{
    int i = Array.IndexOf(args, "--packages");
    string scriptDir = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
        ? args[i + 1]
        : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../GOGame/ScriptFinalRelease"));
    return Reports.PackageMapReport(scriptDir);
}

if (args.Contains("--classcache"))
{
    int i = Array.IndexOf(args, "--classcache");
    var rest = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    string? dirArg = rest.FirstOrDefault(a => a.Contains('/') || a.Contains('\\') || Directory.Exists(a));
    var classArgs = rest.Where(a => a != dirArg).ToArray();
    string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    string scriptDir2 = dirArg ?? Path.Combine(repoRoot, "GOGame/ScriptFinalRelease");
    string decompiledDir = ArgValue(args, "--decompiled") ?? Path.Combine(repoRoot, "research/decompiled");
    return Reports.ClassNetCacheReport(scriptDir2, classArgs, decompiledDir);
}

if (args.Contains("--replicate"))
{
    int i = Array.IndexOf(args, "--replicate");
    var rest = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    string? dirArg = rest.FirstOrDefault(a => a.Contains('/') || a.Contains('\\') || Directory.Exists(a));
    var classArgs = rest.Where(a => a != dirArg).ToArray();
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    string sdir = dirArg ?? Path.Combine(root, "GOGame/ScriptFinalRelease");
    return Reports.ReplicateReport(sdir, classArgs);
}

if (args.Contains("--funcflags"))
{
    int i = Array.IndexOf(args, "--funcflags");
    var rest = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    if (rest.Length < 2)
    {
        Console.Error.WriteLine("--funcflags <ClassName> <FunctionName> [ScriptDir]");
        return 1;
    }
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    string sdir3 = rest.Length > 2 ? rest[2] : Path.Combine(root, "GOGame/ScriptFinalRelease");
    return Reports.FuncFlagsReport(sdir3, rest[0], rest[1]);
}

if (args.Contains("--session"))
{
    int i = Array.IndexOf(args, "--session");
    var rest = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    string? dirArg = rest.FirstOrDefault(a => a.Contains('/') || a.Contains('\\') || Directory.Exists(a));
    var pick = rest.Where(a => a != dirArg).SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    if (pick.Length == 0) pick = new[] { "all" };
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    string sdir = dirArg ?? Path.Combine(root, "GOGame/ScriptFinalRelease");
    return Reports.SessionReport(sdir, pick);
}

if (args.Contains("--movement-replay"))
{
    int i = Array.IndexOf(args, "--movement-replay");
    string dir = i + 1 < args.Length ? args[i + 1] : ".";
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));
    string sdir = ArgValue(args, "--script") ?? Path.Combine(root, "GOGame/ScriptFinalRelease");
    return Reports.MovementReplay(sdir, dir);
}

bool observeOnly = args.Contains("--observe-only");
bool noAck = args.Contains("--no-ack");
string challenge = ArgRest(args, "--challenge") ?? ArgRest(args, "--reply")
    ?? Environment.GetEnvironmentVariable("FURY_CHALLENGE") ?? DefaultChallenge;
string welcome = ArgRest(args, "--welcome")
    ?? Environment.GetEnvironmentVariable("FURY_WELCOME") ?? DefaultWelcome;
// --actors [GRI,PRI,PC,Pawn | all] — after JOIN, open one actor channel per
// listed actor (dependency order GRI -> PRI -> PC -> Pawn) and replicate a
// minimal, deliberately-provisional value set (m4 step 7). Absent -> the m3
// control-channel-only behaviour is unchanged. Bare --actors -> "GRI".
string[]? actorSel = null;
if (args.Contains("--actors"))
{
    string raw = ArgRest(args, "--actors") ?? "GRI";
    actorSel = raw.Equals("all", StringComparison.OrdinalIgnoreCase)
        ? new[] { "GRI", "PRI", "PC", "Pawn" }
        : raw.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

// --uses — m4 step 7c: after the first LOGIN, emit one `USES VERSIONID=… PKG=…
// FLAGS=… SIZE=… GEN=… BASEPKG=…` control line per script package, in
// ScriptPackageSet.DefaultOrder, BEFORE WELCOME, so the client seeds the same
// PackageList the server computed (wire-format.md §4). Not gated on the client's
// HAVE replies (m3 showed it travels on WELCOME alone) — those are logged.
// --basepkg <self|empty> overrides the BASEPKG value (probe knob).
//
// 2026-09-10: 7c–7e's "USES rejected outright" was RE'd in 7g — the client's
// VERSIONID parser hard-gates on strlen == 40 (5 dwords, %08X x5), and we were
// sending the bare 32-hex FGuid, so every probe failed identically (7g).
// 7l RE: the 5 dwords are { FGuid.A..D, <the uint32 right after the GUID in the
// .u> } -- i.e. the 32-hex FGuid with the Fury post-GUID dword APPENDED (the
// client's modern-format summary reader FUN_10D401C0 pulls five raw dwords). 7k's
// "d0 = FGuid.A^B^C^D prefix" was the legacy < 0x18 branch, live-refuted 7l.
// PackageNegotiation emits the trailer form by default. --uses-d0 overrides:
// trailer | guidxor | version | postguid | zero | none | <8-hex> (all the
// prefix values were refuted 7c-7l).
bool usesEnabled = args.Contains("--uses");
var basePkgMode = PackageNegotiation.ParseBasePkgMode(ArgValue(args, "--basepkg"));
int? usesGenOverride = int.TryParse(ArgValue(args, "--uses-gen"), out int ug) ? ug : null;   // 7e probe knob
string usesIdKey = ArgValue(args, "--uses-key") ?? "VERSIONID";                                // 7e probe knob
string? usesD0Arg = ArgValue(args, "--uses-d0");                                               // 7h/7k/7l probe knob
var usesD0Mode = PackageNegotiation.D0Mode.TrailerPostGuid;
uint? usesD0Override = null;
if (usesD0Arg is not null)
{
    if (uint.TryParse(usesD0Arg, System.Globalization.NumberStyles.HexNumber,
                      System.Globalization.CultureInfo.InvariantCulture, out uint d0hex))
        usesD0Override = d0hex;
    else
        usesD0Mode = PackageNegotiation.ParseD0Mode(usesD0Arg);
}

string scriptDirArg = ArgValue(args, "--script")
    ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../GOGame/ScriptFinalRelease"));

// Actor bunches (and the 11 USES lines) add up fast — give the send budget more
// headroom when replicating or negotiating packages.
int maxSends = int.TryParse(ArgValue(args, "--max-sends"), out int ms)
    ? ms
    : (actorSel is null && !usesEnabled ? 24 : int.MaxValue);

string? captureDir = ArgValue(args, "--capture");
if (captureDir is not null)
{
    Directory.CreateDirectory(captureDir);
    foreach (var stale in Directory.GetFiles(captureDir, "rx_*.bin").Concat(Directory.GetFiles(captureDir, "tx_*.bin")))
        File.Delete(stale);
}
int rxSaved = 0, txSaved = 0;
void SaveRx(ReadOnlySpan<byte> d) { if (captureDir is not null) File.WriteAllBytes(Path.Combine(captureDir, $"rx_{++rxSaved:D3}.bin"), d.ToArray()); }
void SaveTx(byte[] d) { if (captureDir is not null) File.WriteAllBytes(Path.Combine(captureDir, $"tx_{++txSaved:D3}.bin"), d); }

using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
// Windows reports an ICMP port-unreachable from an earlier SendTo as
// WSAECONNRESET (10054) on the next ReceiveFrom. Once keepalives outlive the
// client (m4 7o(9) run) that killed the server. SIO_UDP_CONNRESET off = ignore it.
if (OperatingSystem.IsWindows())
    socket.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null);
socket.Bind(new IPEndPoint(IPAddress.Parse(BindAddress), ArenaPort));

Log($"listening on udp://{BindAddress}:{ArenaPort}");
Log(observeOnly
    ? "mode: observe-only (no reply)"
    : $"mode: reply state machine  (ACK={(noAck ? "off" : "on")}, "
      + $"{(maxSends == int.MaxValue ? "no send cap" : $"cap {maxSends} sends")})\n" +
      $"        HELLO -> \"{challenge}\"\n" +
      (usesEnabled ? $"        LOGIN -> USES x N (BASEPKG={basePkgMode}, d0={(usesD0Override is uint d0v ? d0v.ToString("X8") : usesD0Mode.ToString())}), then:\n" : "") +
      $"        LOGIN -> \"{welcome}\"  [first LOGIN only]");

var buffer = new byte[2048];
EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
int packetCount = 0;
string? clientEndpoint = null;

// Outgoing connection state — one UE3 UNetConnection: packet-id counter, the
// reliable channels, ack/nak bookkeeping (Fury.Net.NetConnection).
const long RetransmitTimeoutMs = 1000;   // mirrors the client's observed ~1 s reliable resend (step-1)
// m4 7o(9): BaseEngine.ini:194 KeepAliveTime=0.2 — the client's own cadence. It
// drops us ConnectionTimeout=45.0 s (:191) after our last packet otherwise.
const long KeepAliveMs = 200;
long lastSendMs = 0;
int keepAlives = 0;

// m4 7o(11): GODynamicPlayerController.ProcessServerTimeSeconds re-arms itself
// every 15 s (:839-844); the client's PostBeginPlay first arms it after 1 s
// (:522). Without it, PlayerTick's free-running serverTimeSeconds outpaces the
// PC's lastServerTimeSeconds by >20 s and GOHUD.DrawNetConnectionMessage puts up
// "Connection Interrupted" (:251-273) and never clears. Mirrored here rather
// than folded into ArenaSession's once-per-target-resolve RpcCalls model.
const long ServerTimeFirstDelayMs = 1000;
const long ServerTimeIntervalMs = 15000;
long serverStartMs = Environment.TickCount64;
long? nextServerTimeSendMs = null;

var conn = new NetConnection();
IPEndPoint? remoteEp = null;             // learned from the first datagram
int sends = 0;
int helloReplies = 0, loginReplies = 0, haveReplies = 0;
bool welcomeSent = false;

// Post-JOIN actor replication (m4 step 7) + pre-WELCOME package negotiation
// (step 7c). The script set is loaded eagerly at startup — loading 11 .u
// packages takes ~1 s, and both the USES lines (needed at LOGIN) and the actor
// set (needed at JOIN) come off it; doing it mid-flow would stall the receive
// loop. ArenaSession is wired on JOIN and Pump()ed after every packet.
ScriptPackageSet? scriptSet = null;
IReadOnlyList<SessionActor>? preBuiltActors = null;
IReadOnlyList<string>? usesLines = null;
ArenaSession? session = null;
if (actorSel is not null || usesEnabled)
{
    if (!Directory.Exists(scriptDirArg))
    {
        Log($"!! --actors/--uses set but script dir not found: {scriptDirArg} — staying control-channel only");
        actorSel = null;
        usesEnabled = false;
    }
    else
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            scriptSet = new ScriptPackageSet(scriptDirArg);
            if (usesEnabled)
            {
                usesLines = PackageNegotiation.BuildUsesLines(
                    scriptSet, basePkgMode, usesGenOverride, usesIdKey, usesD0Mode, usesD0Override);
                Log($"USES lines built ({usesLines.Count}, order {string.Join(",", ScriptPackageSet.DefaultOrder)}"
                    + $", basepkg={basePkgMode}, gen={(usesGenOverride?.ToString() ?? "real")}, key={usesIdKey}"
                    + $", d0={(usesD0Override is uint v ? v.ToString("X8") : usesD0Mode.ToString())})");
                Log($"   e.g. {usesLines[0]}");
            }
            if (actorSel is not null)
            {
                preBuiltActors = ArenaActors.Build(scriptSet, actorSel);
                Log("actor set: " + string.Join(" -> ", preBuiltActors.Select(a => $"{a.Name}:{a.ClassName}")));
            }
            Log($"script set ready in {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            Log($"!! failed to build the script set: {ex.Message} — staying control-channel only");
            scriptSet?.Dispose();
            scriptSet = null;
            preBuiltActors = null;
            usesLines = null;
            actorSel = null;
            usesEnabled = false;
        }
    }
}

// The one place packets reach the socket. NetConnection builds them (initial
// sends, NAK resends, timed resends); we transmit + capture + honour --max-sends.
conn.SendPacket = pkt =>
{
    if (remoteEp is null) return;
    if (sends >= maxSends) { Log($"     (send cap {maxSends} reached — dropping a {pkt.Length}B packet)"); return; }
    socket.SendTo(pkt, SocketFlags.None, remoteEp);
    SaveTx(pkt);
    sends++;
    lastSendMs = Environment.TickCount64;
};

// Keepalives go straight to the socket: exempt from --max-sends (they are
// time-bounded, not a runaway) and not captured (one per 0.2 s would bury the
// interesting tx_*.bin files). Only after WELCOME, so the handshake is unchanged.
void KeepAliveIfIdle()
{
    if (remoteEp is null || !welcomeSent) return;
    long now = Environment.TickCount64;
    if (now - lastSendMs < KeepAliveMs) return;
    socket.SendTo(conn.BuildKeepAlivePacket(), SocketFlags.None, remoteEp);
    lastSendMs = now;
    if (++keepAlives == 1)
        Log("     -> first keepalive (PacketId + terminator, every 0.2 s while idle; not logged further)");
}

// m4 7o(11): send ClientSetServerTime(WorldInfo.TimeSeconds-equivalent, 0, 0f)
// on the PC's channel once it's OpenAcked, then every ServerTimeIntervalMs —
// the C# equivalent of the script's self-rearming timer (see the const block
// above). logdate/logtime just feed a debug SetSystemLogTime stamp
// (GODynamicPlayerController.uc:846-856); 0 is a placeholder, not load-bearing.
void SendServerTimeIfDue()
{
    if (session is null) return;
    long now = Environment.TickCount64;
    nextServerTimeSendMs ??= now + ServerTimeFirstDelayMs;
    if (now < nextServerTimeSendMs) return;

    double serverTimeSeconds = (now - serverStartMs) / 1000.0;
    bool sent = session.TryFireRpc("PC", "ClientSetServerTime", new RepValue[]
    {
        new RepValue.DoubleValue(serverTimeSeconds),
        new RepValue.IntValue(0),
        new RepValue.FloatValue(0f),
    });
    nextServerTimeSendMs = now + (sent ? ServerTimeIntervalMs : ServerTimeFirstDelayMs);
}
conn.OnResend = (ch, rec, why) =>
    Log($"     -> RESEND ({why}) ch{ch.ChIndex} seq {rec.Bunch.ChSequence} as pkt {rec.PacketId & (NetConnection.MaxPacketId - 1)}  (resend #{rec.Resends})");

NetChannel Ch0() => conn.Channel(0, ChannelType.Control);

void SendControl(string text, bool bOpen)
{
    var bunch = new OutBunch
    {
        ChIndex = 0,
        ChType = ChannelType.Control,
        BOpen = bOpen,
        BClose = false,
        BReliable = true,
    };
    foreach (byte b in ControlChannel.EncodeFString(text))
        bunch.Data.WriteBits(b, 8);
    int pid = conn.SendBunch(Ch0(), bunch);
    Log($"     -> \"{text}\"  (seq {bunch.ChSequence}, pkt {pid & (NetConnection.MaxPacketId - 1)})");
}

void SendAck(uint ackedPacketId)
{
    if (noAck) return;
    byte[] pkt = conn.BuildAckPacket((int)ackedPacketId);
    conn.SendPacket?.Invoke(pkt);
    Log($"     -> ACK {ackedPacketId}  ({pkt.Length}B  {Hex(pkt)})");
}

// m4 step 7: on JOIN, wire the pre-built actor set to the connection and open
// the channels. The heavy lifting (loading the script) already happened at
// startup, so this is instant.
void StartArenaSession()
{
    if (session is not null || preBuiltActors is null) return;
    try
    {
        session = new ArenaSession(conn, preBuiltActors) { Log = m => Log($"     [session] {m}") };
        Log($"     actor replication armed: {string.Join(" -> ", session.Channels.Select(c => $"ch{c.Channel}:{c.Name}"))}");
        session.Pump();
    }
    catch (Exception ex)
    {
        Log($"     !! actor session failed to start: {ex.Message} — connection stays control-channel only");
        session = null;
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    while (!cts.IsCancellationRequested)
    {
        SocketReceiveFromResult result;
        try
        {
            // Per-iteration timeout so timed reliable resends still fire while the
            // client is quiet (it only retransmits its own unacked bunches, not ours).
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            idle.CancelAfter(TimeSpan.FromMilliseconds(KeepAliveMs));
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, idle.Token);
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested)
            {
                if (!observeOnly) { conn.ResendTimedOut(RetransmitTimeoutMs); session?.Pump(); KeepAliveIfIdle(); SendServerTimeIfDue(); }
                continue;
            }
        }
        catch (OperationCanceledException) { break; }

        packetCount++;
        var datagram = buffer.AsSpan(0, result.ReceivedBytes);
        SaveRx(datagram);
        var packet = IncomingPacket.Parse(datagram);
        var target = (IPEndPoint)result.RemoteEndPoint;
        remoteEp = target;
        string from = target.ToString();
        clientEndpoint ??= from;

        Log($"#{packetCount:D3} <- {from}  {packet}");
        if (packet.ParseIncomplete)
            Log($"     !! parse incomplete: {packet.ParseNote}");

        if (observeOnly)
            continue;

        // Consume the client's ACKs of our packets — releases retained reliable
        // bunches, and a gap in the stream re-sends the missing one (wire-format.md §5).
        int lostBefore = conn.OutPacketsLost;
        foreach (int ackedId in packet.AckedPacketIds)
            conn.OnAck(ackedId);
        if (conn.OutPacketsLost > lostBefore)
            Log($"     (client ack gap — {conn.OutPacketsLost - lostBefore} packet id(s) NAKed, any retained bunch in them resent above; {conn.OutPacketsLost} total)");

        bool ackedThisPacket = false;
        foreach (var bunch in packet.Bunches)
        {
            if (bunch.ChIndex != 0)
            {
                Log($"     (bunch on ch {bunch.ChIndex}{(bunch.BOpen ? " bOpen" : "")}"
                    + $"{(bunch.BClose ? " bClose" : "")}{(bunch.BReliable ? " reliable" : "")}"
                    + $" — {bunch.PayloadBytes.Length}B from the client)");
                // ACK every packet that carried a bunch, including unreliable
                // movement. Fury's ACK record is packet-level, not restricted to
                // retained reliable bunches (wire-format.md §5).
                if (!ackedThisPacket)
                {
                    SendAck((uint)packet.PacketId);
                    ackedThisPacket = true;
                }

                IReadOnlyList<MovementRpc> moves = Array.Empty<MovementRpc>();
                string? moveError = null;
                if (session?.TryDecodeMovement(bunch, out moves, out moveError) == true
                    && moves.LastOrDefault()?.LatestTimeStamp is float latest)
                {
                    var move = moves[^1];
                    Log($"     <- {string.Join(" + ", moves.Select(m => m.FunctionName))} timestamp={latest:R}"
                        + (move.ClientLoc is { } loc ? $" loc=({loc.X:R},{loc.Y:R},{loc.Z:R})" : "")
                        + (move.InAccel is { } accel ? $" accel=({accel.X:R},{accel.Y:R},{accel.Z:R})" : ""));
                    session.TryFireRpc("PC", "ClientAckGoodMove",
                        new RepValue[] { new RepValue.FloatValue(latest) });
                    if (moveError is not null)
                        Log($"     (movement decoded; {moveError})");
                }
                else if (moveError is not null)
                {
                    Log($"     !! movement RPC decode rejected: {moveError}");
                }
                continue;
            }

            // ACK the client's reliable control bunch (once per received packet).
            if (bunch.BReliable && !ackedThisPacket)
            {
                SendAck((uint)packet.PacketId);
                ackedThisPacket = true;
            }

            foreach (var line in bunch.ControlLines)
            {
                string verb = line.Split(' ', 2)[0];
                switch (verb)
                {
                    case "HELLO":
                        ReportHello(line, expectedHello);
                        helloReplies++;
                        SendControl(challenge, bOpen: helloReplies == 1);
                        break;

                    case "NETSPEED":
                        Log($"     client NETSPEED = {ParseKeyValues(line).GetValueOrDefault("_bare", line)}");
                        break;

                    case "LOGIN":
                        Log($"     client LOGIN: {line}");
                        if (!welcomeSent)
                        {
                            welcomeSent = true;
                            loginReplies++;
                            // Step 7c: seed the client's PackageList before WELCOME.
                            // Reliable + ordered on ch0, so WELCOME still arrives after.
                            if (usesLines is not null)
                            {
                                foreach (var u in usesLines)
                                    SendControl(u, bOpen: false);
                                Log($"     ({usesLines.Count} USES line(s) sent before WELCOME)");
                            }
                            SendControl(welcome, bOpen: false);
                        }
                        else
                        {
                            Log("     (LOGIN again — WELCOME already sent; observing, not replying)");
                        }
                        break;

                    case "HAVE":
                    {
                        var have = PackageNegotiation.ParseHave(line);
                        haveReplies++;
                        Log(have is { } h
                            ? $"     client HAVE #{haveReplies}: {(h.UsedVersionIdKey ? "VERSIONID" : "GUID")}={h.Guid} GEN={h.Gen}"
                            : $"     client HAVE #{haveReplies} (unparsed): {line}");
                        if (usesLines is not null && haveReplies == usesLines.Count)
                            Log($"     *** client HAVE'd all {usesLines.Count} packages ***");
                        break;
                    }

                    case "SKIP":
                    case "UNLOAD":
                    case "CRCFAILED":
                    case "NOTAVAILABLE":
                        Log($"     *** client package-negotiation verb \"{verb}\": {line}  (capture this — step 7c) ***");
                        break;

                    case "JOIN":
                        Log($"     *** client JOIN — it accepted WELCOME and travelled. ***");
                        StartArenaSession();
                        break;

                    case "FAILURE":
                        Log($"     *** client FAILURE: {line} ***");
                        break;

                    default:
                        Log($"     *** new verb \"{verb}\": {line}  (capture this) ***");
                        break;
                }
            }
        }

        // Newly-acked actor channels may now let a deferred cross-actor ref go out.
        session?.Pump();
        KeepAliveIfIdle();
        SendServerTimeIfDue();
    }
}
finally
{
    string sessionNote = session is null
        ? ""
        : $"; actor session: {(session.Complete ? "complete" : "in progress")} "
          + $"({string.Join(", ", session.Channels.Select(c => $"ch{c.Channel}:{c.Name}"))})";
    string usesNote = usesLines is null ? "" : $", {usesLines.Count} USES / {haveReplies} HAVE";
    Log($"stopped. {packetCount} packet(s) from {clientEndpoint ?? "(nobody)"}, {sends} send(s): " +
        $"{helloReplies} challenge, {loginReplies} welcome{usesNote}{sessionNote}, {keepAlives} keepalive(s).");
    scriptSet?.Dispose();
}
return 0;

static string? ArgValue(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// Consume every following token that isn't another --flag, so an unquoted
// "CHALLENGE NONCE=0 VER=2797 MINVER=2327" survives shell word-splitting.
static string? ArgRest(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    if (i < 0) return null;
    var parts = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
    return parts.Length > 0 ? string.Join(' ', parts) : null;
}

static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

static void ReportHello(string helloLine, Dictionary<string, string> expected)
{
    var kv = ParseKeyValues(helloLine);
    var mismatches = new List<string>();
    foreach (var (key, want) in expected)
    {
        if (!kv.TryGetValue(key, out var got)) mismatches.Add($"{key}: missing (want {want})");
        else if (got != want) mismatches.Add($"{key}: got {got}, want {want}");
    }
    Log(mismatches.Count == 0
        ? $"     HELLO version tuple OK — {helloLine}"
        : $"     HELLO mismatch: {string.Join("; ", mismatches)}");
}

static Dictionary<string, string> ParseKeyValues(string line)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (tokens.Length > 1 && !tokens[1].Contains('='))
        map["_bare"] = tokens[1];
    foreach (var token in tokens)
    {
        int eq = token.IndexOf('=');
        if (eq > 0) map[token[..eq]] = token[(eq + 1)..];
    }
    return map;
}

static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
