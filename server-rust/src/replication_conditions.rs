//! Replication predicates transcribed by the C# reference's
//! `Fury.Net/ReplicationConditions.cs`, with the per-recipient state from
//! `RepContext.cs`. Only the reference's set of rules is supported.

use std::fmt;

use crate::rep_value::NetRole;

/// State used to decide which properties to send to one recipient. Roles
/// are supplied explicitly; movement and appearance defaults match C#.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RepContext {
    pub role: NetRole,
    pub remote_role: NetRole,
    pub net_initial: bool,
    pub net_owner: bool,
    pub net_dirty: bool,
    pub replicate_movement: bool,
    pub skip_actor_property_replication: bool,
    pub update_simulated_position: bool,
    pub replicate_instigator: bool,
    pub tear_off: bool,
    pub collide_actors: bool,
    pub collide_world: bool,
    pub has_base: bool,
    pub base_is_world_geometry: bool,
    pub view_target_is_pawn: bool,
    pub view_target_is_a_pawn: bool,
    pub has_player_pawn: bool,
    pub recipient_view_target_is_player_pawn: bool,
    pub player_pawn_is_combat_avatar: bool,
    pub recipient_dev_avatar_display: bool,
    pub body_data_complete: bool,
    pub replicate_body_data: bool,
    pub show_leaderboard: bool,
}

impl RepContext {
    pub fn new(role: NetRole, remote_role: NetRole) -> Self {
        Self {
            role,
            remote_role,
            net_initial: false,
            net_owner: false,
            net_dirty: false,
            replicate_movement: true,
            skip_actor_property_replication: false,
            update_simulated_position: true,
            replicate_instigator: false,
            tear_off: false,
            collide_actors: false,
            collide_world: false,
            has_base: false,
            base_is_world_geometry: false,
            view_target_is_pawn: false,
            view_target_is_a_pawn: false,
            has_player_pawn: false,
            recipient_view_target_is_player_pawn: false,
            player_pawn_is_combat_avatar: false,
            recipient_dev_avatar_display: false,
            body_data_complete: false,
            replicate_body_data: true,
            show_leaderboard: false,
        }
    }
}

/// No rule is known for this declaring class and property.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ConditionError {
    pub owner: String,
    pub field: String,
}

impl fmt::Display for ConditionError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "no transcribed replication rule for {}.{}",
            self.owner, self.field
        )
    }
}

impl std::error::Error for ConditionError {}

/// Evaluate a property using its declaring class, not an actor subclass.
/// `Ok(false)` means a known rule suppressed the field; `Err` means there is
/// no transcribed rule. The three controller-wide rules match the reference.
pub fn should_replicate(owner: &str, field: &str, c: &RepContext) -> Result<bool, ConditionError> {
    let authority = c.role == NetRole::Authority;
    let owner_authority = authority && c.net_owner;
    let dirty_authority = authority && c.net_dirty;
    let initial_authority = authority && c.net_initial;
    let remote_sim = c.remote_role == NetRole::SimulatedProxy;
    let remote_below_authority = (c.remote_role as u8) < NetRole::Authority as u8;

    Ok(match (owner, field) {
        ("Actor", field) => {
            let skip_or_initial = !c.skip_actor_property_replication || c.net_initial;
            let movement = skip_or_initial && c.replicate_movement;
            let remote_auto = c.remote_role == NetRole::AutonomousProxy;
            match field {
                "Location" | "Rotation" => {
                    (movement && remote_auto && c.net_initial)
                        || (remote_sim && c.net_initial)
                        || (c.update_simulated_position && !c.has_base)
                        || (c.has_base && c.base_is_world_geometry)
                }
                "Base" => movement && remote_sim,
                "RelativeLocation" | "RelativeRotation" => {
                    (movement && c.net_initial)
                        || (c.update_simulated_position
                            && remote_sim
                            && c.has_base
                            && !c.base_is_world_geometry)
                }
                "Physics" | "Velocity" => {
                    (movement && remote_sim && c.net_initial) || c.update_simulated_position
                }
                "bHardAttach" | "RemoteRole" | "Role" | "bNetOwner" | "bTearOff" => {
                    skip_or_initial && authority
                }
                "bHidden" | "DrawScale" | "bCollideActors" | "bCollideWorld" => {
                    skip_or_initial && dirty_authority
                }
                "bBlockActors" | "bProjTarget" => {
                    (skip_or_initial && dirty_authority && c.collide_actors) || c.collide_world
                }
                "Instigator" => skip_or_initial && dirty_authority && c.replicate_instigator,
                "Owner" => owner_authority && !c.skip_actor_property_replication && c.net_dirty,
                "bSyncJustZNegativeToRBPhysics" => authority,
                _ => return Err(unknown(owner, field)),
            }
        }
        ("Controller", "Pawn" | "PlayerReplicationInfo") => dirty_authority,
        ("PlayerController", "TargetEyeHeight" | "TargetViewRotation") => {
            owner_authority && !c.view_target_is_pawn && c.view_target_is_a_pawn
        }
        ("PlayerController", "ClientNetMoveModifier") => owner_authority,
        (
            "Pawn",
            "DrivenVehicle" | "HitDamageType" | "TakeHitLocation" | "bIsWalking"
            | "bSimulateGravity",
        ) => dirty_authority,
        (
            "Pawn",
            "AccelRate" | "AirControl" | "AirSpeed" | "Controller" | "GroundSpeed" | "JumpZ"
            | "WaterSpeed",
        ) => dirty_authority && c.net_owner,
        ("Pawn", "bIsCrouched") => dirty_authority && !c.net_owner,
        ("Pawn", "TearOffMomentum") => c.tear_off && dirty_authority,
        ("Pawn", "RemoteViewPitch") => !c.net_owner && authority,
        (
            "GameReplicationInfo",
            "MatchID" | "Teams" | "bMatchHasBegun" | "bMatchIsOver" | "bStopCountDown",
        ) => dirty_authority,
        ("GameReplicationInfo", "RemainingMinute") => !c.net_initial && dirty_authority,
        ("GameReplicationInfo", "ElapsedTime" | "GameClass" | "RemainingTime" | "bTrackStats") => {
            initial_authority
        }
        (
            "PlayerReplicationInfo",
            "PlayerLocationHint" | "StartTime" | "UniqueId" | "bReadyToPlay" | "bWaitingPlayer",
        ) => dirty_authority,
        ("PlayerReplicationInfo", "PacketLoss" | "Ping") => dirty_authority && !c.net_owner,
        ("PlayerReplicationInfo", "bBot") => initial_authority,
        ("GOPlayerReplicationInfo", "pawnCombatValues" | "realmID") => owner_authority,
        ("GOPlayerReplicationInfo", "groupTeamInfo") => {
            owner_authority
                || (c.has_player_pawn && c.recipient_view_target_is_player_pawn)
                || (c.player_pawn_is_combat_avatar && c.recipient_dev_avatar_display)
        }
        (
            "GOPlayerReplicationInfo",
            "PlayerIndex"
            | "avatarID"
            | "bCanSeeRadarCarryable"
            | "bDevImmunity"
            | "bHasAbandoned"
            | "bHasCarryable"
            | "bIsAI"
            | "bIsDead"
            | "bIsLinkdead"
            | "bIsSuperUser"
            | "combatTeamIndex"
            | "guildID"
            | "playerBloodTokens"
            | "playerCrystalAttacks"
            | "playerCrystalDefends"
            | "playerDeathBlows"
            | "playerDeaths"
            | "playerFUNScore"
            | "playerGameSkillRank"
            | "playerKillAssists"
            | "playerKillStreak"
            | "playerKills"
            | "playerNodeAttacks"
            | "playerNodeDefends"
            | "axisPolarity"
            | "currentStance"
            | "currentState"
            | "currentVital"
            | "hackForceReplication"
            | "lastDefensiveAbilityID"
            | "maximumVital"
            | "metagameMirror",
        ) => authority,
        ("GOPlayerController" | "GODynamicPlayerController" | "GOCombatPlayerController", _) => {
            owner_authority
        }
        ("GOStitchedPawn", "gender" | "m_skinColorIndex") => {
            remote_below_authority && c.body_data_complete
        }
        ("GOStitchedPawn", "BodyData" | "bHideHelmGraphic" | "weaponData") => {
            remote_below_authority && c.replicate_body_data && c.body_data_complete
        }
        ("GOStitchedPawn", "armorType" | "weaponType" | "bIsBodyDataComplete") => {
            remote_below_authority
        }
        ("GOPawn", "desiredViewRotationYawNet" | "pawnTargetRaw") => remote_sim,
        ("GOPawn", "bSuppressTargetDecal" | "devScale" | "m_overriddenDisplayNameID") => {
            remote_below_authority
        }
        (
            "GOAvatar",
            "Points"
            | "auctionBidSlots"
            | "auctionSellSlots"
            | "authorityRank"
            | "essence"
            | "gameTypeSkillRanks"
            | "groupLeaderWaypoints"
            | "money"
            | "personaSlotsLevel"
            | "restGold"
            | "securityRole"
            | "serverWaypoints"
            | "subscriptionType"
            | "teamLeaderWaypoints",
        ) => owner_authority,
        ("GOAvatar", "bTrading") => authority,
        (
            "GOAvatar",
            "passiveStateInfo"
            | "avatarTitleID"
            | "personaTitleID1"
            | "personaTitleID2"
            | "subscriptionTypeTitleId",
        ) => remote_below_authority,
        ("GOCombatPawn", "PlayerInfo" | "bDevSpawn") => authority,
        ("GOCombatPawn", "cooldownTimers") => owner_authority,
        ("GOCombatPawn", "bRushing" | "lastAbilityExecution" | "movementModifier") => {
            c.net_dirty && remote_below_authority
        }
        ("GOCombatAvatar", "combatPersona") => owner_authority,
        ("GOCombatAvatar", "currentFUNGameRoleLevel") => authority,
        (
            "GOGameScore",
            "bShowLeaderboard"
            | "bestTeam"
            | "currentPhase"
            | "hackForceReplication"
            | "m_winningTeamIndex"
            | "matchStartTime"
            | "oneRankStandardDeviation"
            | "phaseEndTime"
            | "phaseStartTime",
        ) => authority,
        ("GOGameScore", "topTeams" | "topTokens") => authority && c.show_leaderboard,
        _ => return Err(unknown(owner, field)),
    })
}

fn unknown(owner: &str, field: &str) -> ConditionError {
    ConditionError {
        owner: owner.to_owned(),
        field: field.to_owned(),
    }
}
