using Fury.Net;

namespace Fury.Packages;

/// <summary>
/// One server-side actor <see cref="ArenaSession"/> replicates to the joined
/// client: its identity + spawn info, the replicated values known up front, and
/// the <b>cross-actor references</b> (a property whose value is another
/// replicated actor) that can only go on the wire once the referenced actor's
/// channel is open and acked.
///
/// <para>Split of the value surface:
/// <list type="bullet">
///   <item><see cref="ScalarValues"/> / <see cref="ArrayValues"/> — self-contained,
///     sent on the initial <c>bOpen</c> bunch.</item>
///   <item><see cref="CrossRefs"/> — <c>property name → target actor
///     <see cref="Name"/></c>. <see cref="ArenaSession"/> resolves each to
///     <c>ObjectRef.FromChannel(targetChannel)</c> and sends it — on the initial
///     bunch if the target channel is already <c>OpenAcked</c>, otherwise on a
///     later property-only update bunch (<c>ActorReplicator.BuildUpdateBunches</c>).
///     This mirrors <c>UPackageMapLevel::SerializeObject</c>, which only reports a
///     dynamic-actor ref as resolvable once its channel's <c>OpenAcked</c> is set
///     (<c>research/phase3/re/wire-format.md</c> §4).</item>
/// </list></para>
/// </summary>
public sealed class SessionActor
{
    /// <summary>Stable key used for ordering, logging, and as the
    /// <see cref="CrossRefs"/> target. e.g. <c>"GRI"</c>, <c>"PRI"</c>,
    /// <c>"PC"</c>, <c>"Pawn"</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The actor's class name (a <see cref="ClassNetCache"/> key).</summary>
    public required string ClassName { get; init; }

    /// <summary>The class's reconstructed replication handle space (step 4).</summary>
    public required ClassNetCache Cache { get; init; }

    /// <summary>Net-index reference to the archetype / class-default object that
    /// goes in the channel-open record (<c>wire-format.md</c> §1). The client
    /// spawns <c>Archetype-&gt;GetClass()</c>.</summary>
    public required ObjectRef Archetype { get; init; }

    /// <summary>Every actor milestone 4 creates is a dynamic actor (the actor
    /// channel always spawns <c>bRemoteOwned</c>), so the open record carries a
    /// compressed <see cref="Location"/>. Set false only for a static/level
    /// actor, where the ref <i>is</i> the actor and nothing follows.</summary>
    public bool IsDynamic { get; init; } = true;

    public (float X, float Y, float Z) Location { get; init; }

    /// <summary><c>Archetype-&gt;bNetInitialRotation</c> — emit a compressed
    /// Rotation in the open record.</summary>
    public bool BNetInitialRotation { get; init; }

    public (int Pitch, int Yaw, int Roll) Rotation { get; init; }

    /// <summary>Scalar replicated values known without any cross-actor
    /// dependency (<c>ArrayDim == 1</c>).</summary>
    public IReadOnlyDictionary<string, RepValue> ScalarValues { get; init; }
        = new Dictionary<string, RepValue>();

    /// <summary>Static-array replicated values: name → (element → value).</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<int, RepValue>> ArrayValues { get; init; }
        = new Dictionary<string, IReadOnlyDictionary<int, RepValue>>();

    /// <summary>Object-reference properties whose value is another
    /// <see cref="SessionActor"/>: <c>property name → target
    /// <see cref="Name"/></c>. Resolved + sent by <see cref="ArenaSession"/> once
    /// the target channel is <c>OpenAcked</c>.</summary>
    public IReadOnlyDictionary<string, string> CrossRefs { get; init; }
        = new Dictionary<string, string>();

    /// <summary>One RPC (replicated function) this actor's channel should call
    /// once every one of <see cref="ParamTargets"/> is resolvable — the m4
    /// step 7o(6) mechanism, first use: <c>PC.ClientRestart(Pawn)</c>.</summary>
    /// <param name="FunctionName">A replicated function of <see cref="SessionActor.ClassName"/>
    ///   or a super, in <see cref="SessionActor.Cache"/>.</param>
    /// <param name="ParamTargets">Target actor <see cref="SessionActor.Name"/>s, in the
    ///   function's declared parameter order. All-or-nothing: the call fires only once
    ///   every target's channel is open + acked (this build has no partial RPC bunches
    ///   either — same §6 constraint as a property block).</param>
    /// <param name="LiteralParams">Non-actor parameter values (m4 7o(9), first use:
    ///   <c>OnSendDataToClientComplete(bool)</c>), written after the resolved
    ///   <paramref name="ParamTargets"/>. So the declared order must be actor refs
    ///   first, then literals; no current call mixes them.</param>
    public sealed record PendingRpc(string FunctionName, IReadOnlyList<string> ParamTargets,
        IReadOnlyList<RepValue>? LiteralParams = null);

    /// <summary>RPCs to fire once their target(s) resolve. Sent as reliable,
    /// non-open continuation bunches on this actor's own channel, once this
    /// actor's channel-open bunch <b>and every one of its cross-actor refs</b>
    /// have been sent, so a call never reaches the client ahead of the state it
    /// reads (<c>OnLoadingCompleteCheck</c> uses the Pawn's <c>Controller</c>).</summary>
    public IReadOnlyList<PendingRpc> RpcCalls { get; init; } = Array.Empty<PendingRpc>();

    /// <summary>Condition context for the initial <c>bOpen</c> bunch —
    /// <c>bNetInitial</c> / <c>bNetOwner</c> / <c>bNetDirty</c> all true for a
    /// freshly spawned owned actor (<c>wire-format.md</c> §3).</summary>
    public required RepContext InitialContext { get; init; }

    /// <summary>Condition context for a later property-only update bunch.
    /// Defaults to <see cref="InitialContext"/> with <c>bNetInitial=false</c>
    /// (the channel-open bunch has been acked by then).</summary>
    public RepContext UpdateContext { get; init; } = null!;

    internal RepContext EffectiveUpdateContext =>
        UpdateContext ?? InitialContext with { BNetInitial = false };
}

/// <summary>
/// Milestone-4 step 7: opens one actor channel per <see cref="SessionActor"/> in
/// dependency order (GRI → PRI → PlayerController → Pawn), drives
/// <see cref="ActorReplicator"/> to fill each, and defers every cross-actor
/// reference until the referenced channel is open + acked.
///
/// <para>Transport-agnostic: it only talks to a <see cref="NetConnection"/>.
/// <see cref="Pump"/> is idempotent and cheap — the host calls it after every
/// received packet (once the packet's ACKs have been fed to
/// <c>NetConnection.OnAck</c>) and on the idle-retransmit tick.</para>
///
/// <para><b>Channel indexing:</b> actor channels are numbered from
/// <see cref="FirstChannel"/> (default 1) in list order. The shortcut route
/// (D012) has no <c>GOBulkDataManager</c> traffic, so channels 1..N should be
/// clear; if a live probe shows the client reserving low indices this is the one
/// knob to turn (the no-guess rule — assumption, not a baked-in guess).</para>
/// </summary>
public sealed class ArenaSession
{
    private sealed class Entry
    {
        public required SessionActor Actor { get; init; }
        public required int Channel { get; init; }
        public bool OpenSent { get; set; }
        public readonly HashSet<string> RefsSent = new(StringComparer.Ordinal);
        public readonly HashSet<string> RpcSent = new(StringComparer.Ordinal);
    }

    private readonly NetConnection _conn;
    private readonly List<Entry> _entries;

    public int FirstChannel { get; }

    /// <summary>Host logging hook (channel opened, ref resolved, …).</summary>
    public Action<string>? Log { get; set; }

    public ArenaSession(NetConnection conn, IEnumerable<SessionActor> actors, int firstChannel = 1)
    {
        _conn = conn;
        FirstChannel = firstChannel;

        _entries = new List<Entry>();
        int ch = firstChannel;
        foreach (var a in actors)
        {
            if ((uint)ch >= OutBunch.MaxChannels)
                throw new InvalidOperationException(
                    $"actor channel index {ch} for '{a.Name}' >= MAX_CHANNELS ({OutBunch.MaxChannels})");
            _entries.Add(new Entry { Actor = a, Channel = ch });
            ch++;
        }

        // Fail fast on a dangling CrossRefs target rather than mid-Pump.
        var names = _entries.Select(e => e.Actor.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var e in _entries)
        {
            foreach (var (prop, target) in e.Actor.CrossRefs)
                if (!names.Contains(target))
                    throw new InvalidOperationException(
                        $"'{e.Actor.Name}.{prop}' references actor '{target}', which is not in the session");
            foreach (var rpc in e.Actor.RpcCalls)
                foreach (var target in rpc.ParamTargets)
                    if (!names.Contains(target))
                        throw new InvalidOperationException(
                            $"'{e.Actor.Name}.{rpc.FunctionName}' targets actor '{target}', which is not in the session");
        }
    }

    /// <summary>The assigned <c>(actor name, channel index)</c> map, in
    /// dependency order.</summary>
    public IReadOnlyList<(string Name, int Channel)> Channels =>
        _entries.Select(e => (e.Actor.Name, e.Channel)).ToList();

    /// <summary>True once every actor's channel-open bunch has been sent, every
    /// cross-actor reference has been resolved and sent, and every RPC call has
    /// fired.</summary>
    public bool Complete =>
        _entries.All(e => e.OpenSent && e.RefsSent.Count == e.Actor.CrossRefs.Count
            && e.RpcSent.Count == e.Actor.RpcCalls.Count);

    /// <summary>
    /// Advance the session: open any not-yet-opened channel, send any
    /// cross-actor reference whose target channel has since become
    /// <c>OpenAcked</c>, and fire any RPC call whose target(s) have too.
    /// Idempotent — a call with nothing to do sends nothing.
    /// </summary>
    public void Pump()
    {
        foreach (var e in _entries)
        {
            if (!e.OpenSent)
                OpenChannel(e);
            else
                SendReadyRefs(e);
            SendReadyRpcCalls(e);
        }
    }

    private void OpenChannel(Entry e)
    {
        var a = e.Actor;

        // Start from the self-contained scalars, then fold in any cross-ref whose
        // target channel is already acked (so it rides the initial bunch).
        var values = new Dictionary<string, RepValue>(a.ScalarValues, StringComparer.Ordinal);
        foreach (var (prop, target) in a.CrossRefs)
        {
            if (TryResolveRef(target, out var reference))
            {
                values[prop] = new RepValue.ObjectValue(reference);
                e.RefsSent.Add(prop);
            }
        }

        var actor = new ReplicatedActor
        {
            ClassName = a.ClassName,
            Archetype = a.Archetype,
            IsDynamic = a.IsDynamic,
            Location = a.Location,
            BNetInitialRotation = a.BNetInitialRotation,
            Rotation = a.Rotation,
            Values = values,
            ArrayValues = a.ArrayValues,
        };

        var bunches = ActorReplicator.BuildInitialBunches(actor, a.Cache, a.InitialContext, e.Channel);
        var netCh = _conn.Channel(e.Channel, ChannelType.Actor);
        foreach (var b in bunches)
            _conn.SendBunch(netCh, b);

        e.OpenSent = true;
        int refsInline = e.RefsSent.Count;
        Log?.Invoke($"actor channel {e.Channel} <- {a.Name} ({a.ClassName}): "
            + $"{bunches.Count} bunch(es), {actor.Values.Count} scalar value(s)"
            + (refsInline > 0 ? $", {refsInline} inline ref(s)" : "")
            + (e.RefsSent.Count < a.CrossRefs.Count ? $", {a.CrossRefs.Count - e.RefsSent.Count} ref(s) deferred" : ""));
    }

    private void SendReadyRefs(Entry e)
    {
        var a = e.Actor;
        if (e.RefsSent.Count == a.CrossRefs.Count)
            return;

        var newly = new Dictionary<string, RepValue>(StringComparer.Ordinal);
        foreach (var (prop, target) in a.CrossRefs)
        {
            if (e.RefsSent.Contains(prop))
                continue;
            if (TryResolveRef(target, out var reference))
                newly[prop] = new RepValue.ObjectValue(reference);
        }
        if (newly.Count == 0)
            return;

        var actor = new ReplicatedActor
        {
            ClassName = a.ClassName,
            Archetype = a.Archetype,
            IsDynamic = a.IsDynamic,
            Values = newly,
        };

        var bunches = ActorReplicator.BuildUpdateBunches(actor, a.Cache, a.EffectiveUpdateContext, e.Channel);
        var netCh = _conn.Channel(e.Channel, ChannelType.Actor);
        foreach (var b in bunches)
            _conn.SendBunch(netCh, b);

        foreach (var prop in newly.Keys)
            e.RefsSent.Add(prop);
        Log?.Invoke($"actor channel {e.Channel} ({a.Name}): {bunches.Count} update bunch(es) — "
            + $"ref(s) now resolvable: {string.Join(", ", newly.Keys)}");
    }

    /// <summary>Fire any of this actor's <see cref="SessionActor.RpcCalls"/> not
    /// yet sent, whose every <see cref="SessionActor.PendingRpc.ParamTargets"/> has
    /// resolved (same gate as <see cref="TryResolveRef"/> — this build has no
    /// partial RPC bunches, so a call with an unresolved target waits, it does not
    /// fire with a NULL ref).</summary>
    private void SendReadyRpcCalls(Entry e)
    {
        var a = e.Actor;
        if (!e.OpenSent || e.RefsSent.Count < a.CrossRefs.Count)
            return;

        foreach (var rpc in a.RpcCalls)
        {
            if (e.RpcSent.Contains(rpc.FunctionName))
                continue;

            var paramValues = new List<RepValue>(rpc.ParamTargets.Count);
            bool allReady = true;
            foreach (var target in rpc.ParamTargets)
            {
                if (!TryResolveRef(target, out var reference))
                {
                    allReady = false;
                    break;
                }
                paramValues.Add(new RepValue.ObjectValue(reference));
            }
            if (!allReady)
                continue;
            if (rpc.LiteralParams is { } literals)
                paramValues.AddRange(literals);

            var bunch = ActorReplicator.BuildFunctionCallBunch(rpc.FunctionName, paramValues, a.Cache, e.Channel);
            var netCh = _conn.Channel(e.Channel, ChannelType.Actor);
            _conn.SendBunch(netCh, bunch);
            e.RpcSent.Add(rpc.FunctionName);
            Log?.Invoke($"actor channel {e.Channel} ({a.Name}): sent RPC "
                + $"{rpc.FunctionName}({string.Join(", ", rpc.ParamTargets.Concat(
                    (rpc.LiteralParams ?? Array.Empty<RepValue>()).Select(v => v.ToString())))})");
        }
    }

    /// <summary>
    /// Fire one RPC on a named actor's channel right now, bypassing the
    /// once-only <see cref="SessionActor.RpcCalls"/> bookkeeping — for calls a
    /// real server repeats on its own timer rather than once at target-resolve
    /// (m4 7o(11): <c>GODynamicPlayerController.ClientSetServerTime</c>, which
    /// the shipped script re-arms every 15 s from <c>ProcessServerTimeSeconds</c>,
    /// <c>GODynamicPlayerController.uc:839-844</c>). Returns false (sends
    /// nothing) if the actor is not in this session or its channel is not yet
    /// <c>OpenAcked</c> — same gate as every other send here.
    /// </summary>
    public bool TryFireRpc(string actorName, string functionName, IReadOnlyList<RepValue> parameters)
    {
        var e = _entries.FirstOrDefault(x => x.Actor.Name == actorName);
        if (e is null || !e.OpenSent)
            return false;
        var ch = _conn.FindChannel(e.Channel);
        if (ch is not { OpenAcked: true })
            return false;

        var bunch = ActorReplicator.BuildFunctionCallBunch(functionName, parameters, e.Actor.Cache, e.Channel);
        var netCh = _conn.Channel(e.Channel, ChannelType.Actor);
        _conn.SendBunch(netCh, bunch);
        Log?.Invoke($"actor channel {e.Channel} ({e.Actor.Name}): sent RPC "
            + $"{functionName}({string.Join(", ", parameters.Select(v => v.ToString()))})  (repeating)");
        return true;
    }

    /// <summary>Decode a confirmed movement RPC arriving on this session's
    /// PlayerController channel. The channel-to-class binding comes from the
    /// session itself, so an actor bunch cannot be interpreted against the wrong
    /// handle table.</summary>
    public bool TryDecodeMovement(IncomingBunch bunch, out IReadOnlyList<MovementRpc> movements, out string? error)
    {
        movements = Array.Empty<MovementRpc>();
        error = null;
        var e = _entries.FirstOrDefault(x => x.Channel == bunch.ChIndex && x.Actor.Name == "PC");
        return e is not null
            && MovementRpcDecoder.TryDecodeAll(bunch, e.Actor.Cache, out movements, out error);
    }

    /// <summary>A cross-actor ref resolves once its target channel exists and its
    /// channel-open bunch has been acked (<c>OpenAcked</c>) — the exact gate
    /// <c>UPackageMapLevel::SerializeObject</c> applies (<c>wire-format.md</c> §4).</summary>
    private bool TryResolveRef(string targetName, out ObjectRef reference)
    {
        reference = ObjectRef.Null;
        var target = _entries.FirstOrDefault(x => x.Actor.Name == targetName);
        if (target is null || !target.OpenSent)
            return false;
        var ch = _conn.FindChannel(target.Channel);
        if (ch is not { OpenAcked: true })
            return false;
        reference = ObjectRef.FromChannel((uint)target.Channel);
        return true;
    }
}
