namespace Fury.Net;

/// <summary>
/// The actor state a <c>replication{}</c> predicate reads, so
/// <see cref="ReplicationConditions"/> can evaluate the decompiled blocks as
/// plain C# instead of running UnrealScript bytecode
/// (<c>research/phase3/re/wire-format.md</c> §3 — "the <c>replication{}</c>
/// conditions are evaluated by running the class's UnrealScript bytecode ...
/// which means our own decompiled <c>replication{}</c> blocks are the
/// authoritative condition list").
///
/// <para>Field names mirror the UnrealScript identifiers. Defaults are the
/// engine class-default values for the actors milestone 4 replicates
/// (<c>bReplicateMovement</c>, <c>bUpdateSimulatedPosition</c> true;
/// <c>bReplicateInstigator</c> false). <see cref="Role"/> / <see cref="RemoteRole"/>
/// have no default — the caller must set the server-side values.</para>
///
/// <para><b>Initial bunch to the owning client</b> (<c>wire-format.md</c> §3):
/// <c>BNetInitial</c>, <c>BNetOwner</c>, <c>BNetDirty</c> all true and
/// <c>Role == Authority</c> — every <c>if(Role==ROLE_Authority …)</c> block
/// fires, including the <c>bNetOwner</c>-only ones, and every <c>if(bNetInitial! …)</c>
/// (negated) block does not.</para>
/// </summary>
public sealed record RepContext
{
    // --- the three replication phase flags (wire-format.md §3) --------------

    /// <summary><c>Actor.bNetInitial</c> — true until the channel-open bunch is
    /// acked (<c>Channel.OpenPacketId == -1</c>), so it can hold across several
    /// bunches.</summary>
    public bool BNetInitial { get; init; }

    /// <summary><c>Actor.bNetOwner</c> — this connection owns the actor's net
    /// owner.</summary>
    public bool BNetOwner { get; init; }

    /// <summary><c>Actor.bNetDirty</c> — a replicated property changed since the
    /// last update. The whole condition pass is gated on this in the engine; the
    /// initial bunch always has it set.</summary>
    public bool BNetDirty { get; init; }

    // --- roles ------------------------------------------------------------

    /// <summary>The server-side <c>Role</c> (normally <c>ROLE_Authority</c>).</summary>
    public required ENetRole Role { get; init; }

    /// <summary>The server-side <c>RemoteRole</c> — what the client's actor
    /// <c>Role</c> becomes after <c>SpawnActor</c>'s role exchange
    /// (<c>ROLE_AutonomousProxy</c> for the owning client's PC / pawn,
    /// <c>ROLE_SimulatedProxy</c> otherwise).</summary>
    public required ENetRole RemoteRole { get; init; }

    // --- Actor.uc movement-block inputs ---------------------------------

    public bool BReplicateMovement { get; init; } = true;
    public bool BSkipActorPropertyReplication { get; init; }
    public bool BUpdateSimulatedPosition { get; init; } = true;
    public bool BReplicateInstigator { get; init; }
    public bool BTearOff { get; init; }
    public bool BCollideActors { get; init; }
    public bool BCollideWorld { get; init; }

    /// <summary><c>Base == none</c> is <c>!HasBase</c>.</summary>
    public bool HasBase { get; init; }

    /// <summary><c>Base.bWorldGeometry</c> (only meaningful when
    /// <see cref="HasBase"/>).</summary>
    public bool BaseIsWorldGeometry { get; init; }

    // --- Controller / PlayerController view-target inputs ---------------

    /// <summary><c>ViewTarget == Pawn</c> in <c>PlayerController.uc</c>'s
    /// <c>TargetViewRotation</c> block (the block wants it <b>false</b>).</summary>
    public bool ViewTargetIsPawn { get; init; }

    /// <summary><c>Pawn(ViewTarget) != none</c> — the same block wants this
    /// true.</summary>
    public bool ViewTargetIsAPawn { get; init; }

    // --- GOPlayerReplicationInfo.groupTeamInfo predicate inputs --------

    /// <summary><c>PlayerPawn != none</c> in the <c>groupTeamInfo</c> block.</summary>
    public bool HasPlayerPawn { get; init; }

    /// <summary><c>bNetRecipient.ViewTarget == PlayerPawn</c>.</summary>
    public bool RecipientViewTargetIsPlayerPawn { get; init; }

    /// <summary><c>GOCombatAvatar(PlayerPawn) != none</c>.</summary>
    public bool PlayerPawnIsCombatAvatar { get; init; }

    /// <summary><c>GODynamicPlayerController(bNetRecipient).bDevAvatarDisplay</c>.</summary>
    public bool RecipientDevAvatarDisplay { get; init; }

    // --- GOStitchedPawn appearance (GOStitchedPawn.uc replication{}) ------
    public bool BIsBodyDataComplete { get; init; }
    public bool BDoesReplicateBodyData { get; init; } = true;

    // --- GOGameScore.uc replication{} ------------------------------------
    /// <summary><c>GOGameScore.bShowLeaderboard</c> — never set by the minimal
    /// arena actor, so <c>topTeams</c>/<c>topTokens</c> stay unreplicated.</summary>
    public bool BShowLeaderboard { get; init; }

    // --- derived --------------------------------------------------------

    public bool IsAuthority => Role == ENetRole.Authority;
}
