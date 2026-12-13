namespace Fury.Net;

/// <summary>
/// The decompiled <c>replication{}</c> blocks, transcribed as C# predicates.
///
/// <para>UE3 evaluates a replicated property's condition by running the class's
/// UnrealScript bytecode (<c>research/phase3/re/wire-format.md</c> §3). Rather
/// than build a bytecode VM, milestone-4 build step 6 hand-transcribes the
/// blocks we have decompiled — "legal, ours, and far cheaper" (wire-format.md,
/// end). Each method below mirrors one class's <c>replication{}</c> block
/// verbatim; the source is quoted above it. UnrealScript operator precedence
/// (<c>&amp;&amp;</c> binds tighter than <c>||</c>) is applied, and the
/// decompiler's <c>X!</c> negation suffix is written <c>!X</c>.</para>
///
/// <para>Only the classes on milestone 4's replication path are transcribed
/// (<c>wire-format.md</c> §2.3): <c>Actor</c>, <c>Controller</c>,
/// <c>PlayerController</c>, <c>Pawn</c>, <c>GameReplicationInfo</c>,
/// <c>PlayerReplicationInfo</c>, <c>GOPlayerReplicationInfo</c>, the three GO
/// PlayerController subclasses, <c>GOPawn</c>, <c>GOAvatar</c>,
/// <c>GOCombatPawn</c>, <c>GOCombatAvatar</c> and <c>GOGameScore</c>. A replicated field whose declaring class is not here
/// throws (the no-guess rule — no guessed conditions): the caller should only be
/// populating values it has a transcribed rule for.</para>
/// </summary>
public static class ReplicationConditions
{
    /// <summary>Does <paramref name="field"/>, declared on <paramref name="ownerClass"/>,
    /// replicate under <paramref name="c"/>? <paramref name="ownerClass"/> is the
    /// <see cref="Fury.Packages.ClassNetCache"/> entry's <c>OwnerClass</c> (the
    /// class whose <c>replication{}</c> block owns the field).</summary>
    public static bool ShouldReplicate(string ownerClass, string field, RepContext c) => ownerClass switch
    {
        "Actor" => Actor(field, c),
        "Controller" => Controller(field, c),
        "PlayerController" => PlayerController(field, c),
        "Pawn" => Pawn(field, c),
        "GameReplicationInfo" => GameReplicationInfo(field, c),
        "PlayerReplicationInfo" => PlayerReplicationInfo(field, c),
        "GOPlayerReplicationInfo" => GOPlayerReplicationInfo(field, c),
        "GOPlayerController" => c.IsAuthority && c.BNetOwner,          // cliCommands, dbAvatarID
        "GODynamicPlayerController" => c.IsAuthority && c.BNetOwner,   // whole block: Role==Authority && bNetOwner
        "GOCombatPlayerController" => c.IsAuthority && c.BNetOwner,    // whole block: Role==Authority && bNetOwner
        "GOStitchedPawn" => GOStitchedPawn(field, c),
        "GOPawn" => GOPawn(field, c),
        "GOAvatar" => GOAvatar(field, c),
        "GOCombatPawn" => GOCombatPawn(field, c),
        "GOCombatAvatar" => GOCombatAvatar(field, c),
        "GOGameScore" => GOGameScore(field, c),
        _ => throw new NotSupportedException(
            $"no transcribed replication{{}} for class '{ownerClass}' (field '{field}'). "
            + "Add its block to ReplicationConditions — do not guess (the no-guess rule)."),
    };

    // GOStitchedPawn.uc:61-83. The completion flag itself is not gated on
    // completion; appearance values are. No owner-only restriction here.
    private static bool GOStitchedPawn(string field, RepContext c) => field switch
    {
        "gender" or "m_skinColorIndex" =>
            c.RemoteRole < ENetRole.Authority && c.BIsBodyDataComplete,
        "BodyData" or "bHideHelmGraphic" or "weaponData" =>
            c.RemoteRole < ENetRole.Authority && c.BDoesReplicateBodyData && c.BIsBodyDataComplete,
        "armorType" or "weaponType" or "bIsBodyDataComplete" =>
            c.RemoteRole < ENetRole.Authority,
        _ => throw UnknownField("GOStitchedPawn", field),
    };

    // ------------------------------------------------------------------ Actor
    // Engine/Actor.uc replication{} (13 blocks). RemoteRole/Role are ENetRole
    // bytes; "< ROLE_Authority" means (int)role < 3.
    private static bool Actor(string field, RepContext c)
    {
        bool skipOrInitial = !c.BSkipActorPropertyReplication || c.BNetInitial;
        bool remoteAuto = c.RemoteRole == ENetRole.AutonomousProxy;
        bool remoteSim = c.RemoteRole == ENetRole.SimulatedProxy;
        // Base.bWorldGeometry: a none-access when Base == none, i.e. false.
        bool baseWorldGeometry = c.HasBase && c.BaseIsWorldGeometry;

        switch (field)
        {
            // Pos:0x000 — Location, Rotation
            case "Location":
            case "Rotation":
                return (skipOrInitial && c.BReplicateMovement && remoteAuto && c.BNetInitial)
                    || (remoteSim && c.BNetInitial)
                    || (c.BUpdateSimulatedPosition && !c.HasBase)
                    || baseWorldGeometry;

            // Pos:0x084 — Base
            case "Base":
                return skipOrInitial && c.BReplicateMovement && remoteSim;

            // Pos:0x0B4 — RelativeLocation, RelativeRotation
            case "RelativeLocation":
            case "RelativeRotation":
                return (skipOrInitial && c.BReplicateMovement && c.BNetInitial)
                    || (c.BUpdateSimulatedPosition && remoteSim && c.HasBase && !c.BaseIsWorldGeometry);

            // Pos:0x11D — Physics, Velocity
            case "Physics":
            case "Velocity":
                return (skipOrInitial && c.BReplicateMovement && remoteSim && c.BNetInitial)
                    || c.BUpdateSimulatedPosition;

            // Pos:0x163 — bHardAttach
            case "bHardAttach":
                return skipOrInitial && c.IsAuthority;

            // Pos:0x188 — bHidden
            case "bHidden":
                return skipOrInitial && c.IsAuthority && c.BNetDirty;

            // Pos:0x1B8 — bBlockActors, bProjTarget
            case "bBlockActors":
            case "bProjTarget":
                return (skipOrInitial && c.IsAuthority && c.BNetDirty && c.BCollideActors)
                    || c.BCollideWorld;

            // Pos:0x1FE — RemoteRole, Role, bNetOwner, bTearOff
            case "RemoteRole":
            case "Role":
            case "bNetOwner":
            case "bTearOff":
                return skipOrInitial && c.IsAuthority;

            // Pos:0x223 — Instigator
            case "Instigator":
                return skipOrInitial && c.IsAuthority && c.BNetDirty && c.BReplicateInstigator;

            // Pos:0x25E — DrawScale, bCollideActors, bCollideWorld
            case "DrawScale":
            case "bCollideActors":
            case "bCollideWorld":
                return skipOrInitial && c.IsAuthority && c.BNetDirty;

            // Pos:0x28E — Owner  (note: unconditional !bSkip, no "|| bNetInitial")
            case "Owner":
                return c.BNetOwner && !c.BSkipActorPropertyReplication && c.IsAuthority && c.BNetDirty;

            // Pos:0x2BE — bSyncJustZNegativeToRBPhysics
            case "bSyncJustZNegativeToRBPhysics":
                return c.IsAuthority;

            default:
                throw UnknownField("Actor", field);
        }
    }

    // ------------------------------------------------------------- Controller
    // Engine/Controller.uc:
    //   if(bNetDirty && int(Role) == int(ROLE_Authority)) Pawn, PlayerReplicationInfo;
    private static bool Controller(string field, RepContext c) => field switch
    {
        "Pawn" or "PlayerReplicationInfo" => c.BNetDirty && c.IsAuthority,
        _ => throw UnknownField("Controller", field),
    };

    // ------------------------------------------------------- PlayerController
    // Engine/PlayerController.uc:
    //   if(bNetOwner && Role==Authority && ViewTarget != Pawn && Pawn(ViewTarget) != none)
    //       TargetEyeHeight, TargetViewRotation;
    //   if(bNetOwner && Role==Authority) ClientNetMoveModifier;
    private static bool PlayerController(string field, RepContext c) => field switch
    {
        "TargetEyeHeight" or "TargetViewRotation"
            => c.BNetOwner && c.IsAuthority && !c.ViewTargetIsPawn && c.ViewTargetIsAPawn,
        "ClientNetMoveModifier" => c.BNetOwner && c.IsAuthority,
        _ => throw UnknownField("PlayerController", field),
    };

    // -------------------------------------------------------------------- Pawn
    // Engine/Pawn.uc replication{} (5 blocks).
    private static bool Pawn(string field, RepContext c) => field switch
    {
        // Pos:0x000
        "DrivenVehicle" or "HitDamageType" or "TakeHitLocation" or "bIsWalking" or "bSimulateGravity"
            => c.BNetDirty && c.IsAuthority,
        // Pos:0x018
        "AccelRate" or "AirControl" or "AirSpeed" or "Controller" or "GroundSpeed" or "JumpZ" or "WaterSpeed"
            => c.BNetDirty && c.BNetOwner && c.IsAuthority,
        // Pos:0x03B
        "bIsCrouched" => c.BNetDirty && !c.BNetOwner && c.IsAuthority,
        // Pos:0x060
        "TearOffMomentum" => c.BTearOff && c.BNetDirty && c.IsAuthority,
        // Pos:0x083
        "RemoteViewPitch" => !c.BNetOwner && c.IsAuthority,
        _ => throw UnknownField("Pawn", field),
    };

    // ------------------------------------------------------ GameReplicationInfo
    // Engine/GameReplicationInfo.uc replication{}.
    private static bool GameReplicationInfo(string field, RepContext c) => field switch
    {
        // if(bNetDirty && Role==Authority)
        "MatchID" or "Teams" or "bMatchHasBegun" or "bMatchIsOver" or "bStopCountDown"
            => c.BNetDirty && c.IsAuthority,
        // if(!bNetInitial && bNetDirty && Role==Authority)
        "RemainingMinute" => !c.BNetInitial && c.BNetDirty && c.IsAuthority,
        // if(bNetInitial && Role==Authority)
        "ElapsedTime" or "GameClass" or "RemainingTime" or "bTrackStats"
            => c.BNetInitial && c.IsAuthority,
        _ => throw UnknownField("GameReplicationInfo", field),
    };

    // ---------------------------------------------------- PlayerReplicationInfo
    // Engine/PlayerReplicationInfo.uc replication{}.
    private static bool PlayerReplicationInfo(string field, RepContext c) => field switch
    {
        // if(bNetDirty && Role==Authority)
        "PlayerLocationHint" or "StartTime" or "UniqueId" or "bReadyToPlay" or "bWaitingPlayer"
            => c.BNetDirty && c.IsAuthority,
        // if(bNetDirty && Role==Authority && !bNetOwner)
        "PacketLoss" or "Ping" => c.BNetDirty && c.IsAuthority && !c.BNetOwner,
        // if(bNetInitial && Role==Authority)
        "bBot" => c.BNetInitial && c.IsAuthority,
        _ => throw UnknownField("PlayerReplicationInfo", field),
    };

    // -------------------------------------------------- GOPlayerReplicationInfo
    // GOGame/GOPlayerReplicationInfo.uc replication{} (4 blocks).
    private static bool GOPlayerReplicationInfo(string field, RepContext c)
    {
        switch (field)
        {
            // if(Role==Authority && bNetOwner)
            case "pawnCombatValues":
            case "realmID":
                return c.IsAuthority && c.BNetOwner;

            // if(Role==Authority && bNetOwner
            //    || PlayerPawn != none && bNetRecipient.ViewTarget == PlayerPawn
            //    || GOCombatAvatar(PlayerPawn) != none && GODynamicPlayerController(bNetRecipient).bDevAvatarDisplay)
            case "groupTeamInfo":
                return (c.IsAuthority && c.BNetOwner)
                    || (c.HasPlayerPawn && c.RecipientViewTargetIsPlayerPawn)
                    || (c.PlayerPawnIsCombatAvatar && c.RecipientDevAvatarDisplay);

            // if(Role==Authority)  — the big roster block + the metagame block
            case "PlayerIndex":
            case "avatarID":
            case "bCanSeeRadarCarryable":
            case "bDevImmunity":
            case "bHasAbandoned":
            case "bHasCarryable":
            case "bIsAI":
            case "bIsDead":
            case "bIsLinkdead":
            case "bIsSuperUser":
            case "combatTeamIndex":
            case "guildID":
            case "playerBloodTokens":
            case "playerCrystalAttacks":
            case "playerCrystalDefends":
            case "playerDeathBlows":
            case "playerDeaths":
            case "playerFUNScore":
            case "playerGameSkillRank":
            case "playerKillAssists":
            case "playerKillStreak":
            case "playerKills":
            case "playerNodeAttacks":
            case "playerNodeDefends":
            case "axisPolarity":
            case "currentStance":
            case "currentState":
            case "currentVital":
            case "hackForceReplication":
            case "lastDefensiveAbilityID":
            case "maximumVital":
            case "metagameMirror":
                return c.IsAuthority;

            default:
                throw UnknownField("GOPlayerReplicationInfo", field);
        }
    }

    // ---------------------------------------------------------------- GOPawn
    // GOGame/GOPawn.uc replication{}. "RemoteRole < ROLE_Authority" == (int)RemoteRole < 3.
    private static bool GOPawn(string field, RepContext c)
    {
        bool remoteBelowAuthority = (int)c.RemoteRole < (int)ENetRole.Authority;
        return field switch
        {
            "desiredViewRotationYawNet" or "pawnTargetRaw" => c.RemoteRole == ENetRole.SimulatedProxy,
            "bSuppressTargetDecal" or "devScale" or "m_overriddenDisplayNameID" => remoteBelowAuthority,
            _ => throw UnknownField("GOPawn", field),
        };
    }

    // -------------------------------------------------------------- GOAvatar
    // GOGame/GOAvatar.uc replication{} (4 blocks).
    private static bool GOAvatar(string field, RepContext c)
    {
        bool remoteBelowAuthority = (int)c.RemoteRole < (int)ENetRole.Authority;
        return field switch
        {
            // if(Role==Authority && bNetOwner)
            "Points" or "auctionBidSlots" or "auctionSellSlots" or "authorityRank" or "essence"
                or "gameTypeSkillRanks" or "groupLeaderWaypoints" or "money" or "personaSlotsLevel"
                or "restGold" or "securityRole" or "serverWaypoints" or "subscriptionType"
                or "teamLeaderWaypoints"
                => c.IsAuthority && c.BNetOwner,
            // if(Role==Authority)
            "bTrading" => c.IsAuthority,
            // if(RemoteRole < ROLE_Authority)
            "passiveStateInfo" or "avatarTitleID" or "personaTitleID1" or "personaTitleID2"
                or "subscriptionTypeTitleId"
                => remoteBelowAuthority,
            _ => throw UnknownField("GOAvatar", field),
        };
    }

    // ----------------------------------------------------------- GOCombatPawn
    // GOGame/GOCombatPawn.uc:237-251 replication{} (3 blocks). m4 7o(9).
    private static bool GOCombatPawn(string field, RepContext c) => field switch
    {
        // Pos:0x000  if(Role==Authority)
        "PlayerInfo" or "bDevSpawn" => c.IsAuthority,
        // Pos:0x00D  if(bNetOwner && Role==Authority)
        "cooldownTimers" => c.BNetOwner && c.IsAuthority,
        // Pos:0x025  if(bNetDirty && RemoteRole < ROLE_Authority)
        "bRushing" or "lastAbilityExecution" or "movementModifier"
            => c.BNetDirty && (int)c.RemoteRole < (int)ENetRole.Authority,
        _ => throw UnknownField("GOCombatPawn", field),
    };

    // --------------------------------------------------------- GOCombatAvatar
    // GOGame/GOCombatAvatar.uc replication{}.
    private static bool GOCombatAvatar(string field, RepContext c) => field switch
    {
        "combatPersona" => c.IsAuthority && c.BNetOwner,
        "currentFUNGameRoleLevel" => c.IsAuthority,
        _ => throw UnknownField("GOCombatAvatar", field),
    };

    // ----------------------------------------------------------- GOGameScore
    // GOGame/GOGameScore.uc:45-58 replication{} (2 blocks). GOGameScoreELM
    // (the game-type subclass ArenaActors spawns) declares no replication{}
    // block of its own, so the owner class stays GOGameScore.
    private static bool GOGameScore(string field, RepContext c) => field switch
    {
        // Pos:0x000  if(Role==Authority)
        "bShowLeaderboard" or "bestTeam" or "currentPhase" or "hackForceReplication"
            or "m_winningTeamIndex" or "matchStartTime" or "oneRankStandardDeviation"
            or "phaseEndTime" or "phaseStartTime"
            => c.IsAuthority,
        // Pos:0x00D  if(Role==Authority && bShowLeaderboard)
        "topTeams" or "topTokens" => c.IsAuthority && c.BShowLeaderboard,
        _ => throw UnknownField("GOGameScore", field),
    };

    private static NotSupportedException UnknownField(string cls, string field) => new(
        $"'{field}' is not in {cls}.uc's transcribed replication{{}} block. "
        + "If it is genuinely replicated there, add it; otherwise the caller supplied a "
        + "value for a non-replicated property.");
}
