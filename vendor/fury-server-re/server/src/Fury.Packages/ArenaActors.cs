using Fury.Net;

namespace Fury.Packages;

/// <summary>
/// Builds the <see cref="SessionActor"/> set milestone-4 step 7 brings up after
/// <c>JOIN</c>, per the <b>shortcut route</b> (D012): GRI → PRI → PlayerController
/// → Pawn, with the client's own engine spawning + possessing the pawn on the
/// stock path.
///
/// <para><b>The value sets here are a deliberately minimal, provisional starting
/// point for the live probe</b> (the no-guess rule — "which condition releases the
/// client from the load screen" and "which actor set" are open questions settled
/// only against a running client). Each actor carries just its <c>AActor</c>
/// identity (<c>Role</c> / <c>RemoteRole</c>) plus the cross-actor wiring; step
/// 7c grows the sets from what the client accepts.</para>
///
/// <para>Class choices: the GRI and PRI are stock <c>Engine</c> (Fury ships no
/// subclass of either). The PlayerController and Pawn classes are
/// <b>provisional</b> — the real shortcut-route classes are whatever the
/// non-<c>GOCombatGame</c> game class named in <c>WELCOME</c> declares as
/// <c>PlayerControllerClass</c> / <c>DefaultPawnClass</c>, which 7b pins.</para>
/// </summary>
public static class ArenaActors
{
    // GameScore moved last (2026-09-17, phase4a README "init-order race"):
    // live timing showed GOGameScoreELM's PostBeginPlay firing 8ms before the
    // client's own GetClientSystems() cache (DAT_1160df98) is first
    // populated, so its m_gameScore=self assignment lands on a None
    // reference. Opening it after everything else gives the client's own
    // local init strictly more real time to finish first -- an ordering
    // experiment based on that measured race, not a guess at what triggers
    // the cache.
    public static readonly string[] Order = { "GRI", "CombatValues", "PRI", "PC", "Cooldown", "CliCommands", "Pawn", "GameScore" };

    // m4 7o(13): a real spawn point, not a guess (the no-guess rule). The Pawn's
    // Location sat at a placeholder (0,0,0) through every prior pass -- fine for
    // getting the actor channel open, fatal once the client actually simulates
    // physics on it: 0,0,0 on EL1_Mortem is open air, so the Pawn free-falls
    // forever (live-observed, first human playtest, m4 7o(12)/(13) session).
    // Pulled straight off the level file with the UELib fork's own CLI
    // decompiler (`obj decompile`, no parsing of our own, no guessing):
    // EL1_Mortem.fmap places all four GOPlayerStarts on the Deathschool holding
    // platform. The shipped match-start phase path does not teleport players;
    // RestartPlayer keeps selecting one of those same starts. For the focused
    // playable-slice shortcut, use an authored navigation point in the arena
    // proper. It is map evidence of a grounded, traversable location, rather
    // than an invented coordinate:
    //   PathNode'EL1_Mortem.TheWorld.PersistentLevel.PathNode_50'
    //   Location=(X=-3935.7382812,Y=5399.5117188,Z=4511.3891602)
    // The normal server-side teleport primitive would be SetPawnLocation ->
    // ClientSetPawnLocation. Sending the same destination in the dynamic actor
    // open is the smaller D012 shortcut while the game-score actors are absent.
    private static readonly (float X, float Y, float Z) SpawnLocation =
        (-3935.7382812f, 5399.5117188f, 4511.3891602f);
    private static readonly (int Pitch, int Yaw, int Roll) SpawnRotation = (0, 16333, 0);

    private sealed record Spec(string Name, string Package, string ClassName);

    private static readonly Dictionary<string, Spec> Specs = new(StringComparer.Ordinal)
    {
        ["GRI"] = new("GRI", "Engine", "GameReplicationInfo"),
        // Gate 4's real blocker (research/phase4a/README.md "GOCLI_P_HotKey itself
        // bails"): GOCLI_P_HotKey refuses every hotkey unless
        // GetGameScoreObject(GOAvatar.GetGameInstance()).IsGameplayInProgress()
        // is true. GOGameSystems.GetGameScoreObject's server branch is dead code
        // in this client build (`if(false)`, GOGameSystems.uc:85-95); the live
        // path unconditionally returns
        // GOSingletons.GetClientSystems().CLIENTGAMEINSTANCE.m_gameScore, a
        // client-local singleton field. GOGameScore.PostBeginPlay is a
        // `simulated event` that unconditionally (`if(true)`) sets that field to
        // itself the moment the actor exists on the client -- so the whole
        // dependency is "one more replicated actor", not a working
        // GOGameInstance/GOGameTeams object graph. GOCombatGameELM (Mortem's
        // game class; GOCombatGameEL1 doesn't override this) declares
        // m_gameScoreClass=GOGameType.GOGameScoreELM (GOCombatGameELM.uc:250);
        // GOGameScoreELM adds only server-only round-scoring functions over the
        // base class, no defaultproperties/replication/PostBeginPlay override,
        // so spawning it is faithful to the real game type. currentPhase below
        // is the one field IsGameplayInProgress() reads.
        ["GameScore"] = new("GameScore", "GOGameType", "GOGameScoreELM"),
        ["CombatValues"] = new("CombatValues", "GOGame", "GOCombatValues"),
        // GOGameInfo.defaultproperties: PlayerReplicationInfoClass=GOPlayerReplicationInfo
        // (GOGameInfo.uc:2889). It has to be this class, not stock Engine: the
        // Pawn's PlayerInfo is typed GOPlayerReplicationInfo, and the client's
        // object-ref reader nulls any ref that fails IsA(PropertyClass)
        // (wire-format.md §2.2 row "object ref" + §4 gate 2). m4 7o(9).
        ["PRI"] = new("PRI", "GOGame", "GOPlayerReplicationInfo"),
        // GOCombatGame.defaultproperties: PlayerControllerClass / DefaultPawnClass,
        // inherited unchanged by GOCombatGameELM -> GOCombatGameEL1. The mid-
        // hierarchy bases (GODynamicPlayerController, GOPawn) are declared
        // `abstract`, so the client's UWorld::SpawnActor rejects them
        // (ClassFlags & CLASS_Abstract) and silently drops the actor channel
        // (m4 7n(10): SE-4, direct Frida observation). These concrete classes
        // are what the arena game actually spawns.
        ["PC"] = new("PC", "GOGame", "GOCombatPlayerController"),
        ["Cooldown"] = new("Cooldown", "GOGame", "GOCooldownTimer"),
        // GOPlayerController.PostBeginPlay only spawns this client-side behind a
        // dead `if(false)` branch; the shipped path is server Spawn + replicate
        // (GOPlayerController.uc:162-167 replication block: bNetOwner &&
        // Role==Authority -> cliCommands). GOCombatGame.uc:1220 sets
        // cliCommandClassName="GOCLI.GOCombatCLICommands" for this gametype.
        // Live-confirmed missing (research/phase4a/README.md gate 4): with no
        // server-replicated cliCommands, CLIInternal("HotKey N") hands the
        // native PrivateCLICommand a null executor and the hotkey call goes
        // nowhere before ever reaching CheckUseItem.
        ["CliCommands"] = new("CliCommands", "GOCLI", "GOCombatCLICommands"),
        ["Pawn"] = new("Pawn", "GOGame", "GOCombatAvatar"),
    };

    /// <summary>Build the requested actors, always in <see cref="Order"/> and
    /// always including every dependency of a requested actor (asking for
    /// <c>PC</c> pulls in <c>GRI</c>, <c>PRI</c>).</summary>
    public static IReadOnlyList<SessionActor> Build(ScriptPackageSet set, IEnumerable<string> requested)
    {
        var want = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        if (want.Remove("all"))
            foreach (var k in Order) want.Add(k);
        foreach (var bad in want.Where(w => !Specs.ContainsKey(NormalizeKey(w))).ToArray())
            throw new ArgumentException($"unknown actor '{bad}' (known: {string.Join(", ", Order)})");
        var keys = want.Select(NormalizeKey).ToHashSet(StringComparer.Ordinal);

        // Dependency closure: PC/Pawn need GRI + PRI ahead of them so their
        // cross-refs have a channel to point at.
        if (keys.Contains("PC") || keys.Contains("Pawn"))
        {
            keys.Add("GRI");
            keys.Add("PRI");
        }
        if (keys.Contains("PRI"))
            keys.Add("CombatValues");
        if (keys.Contains("Pawn"))
        {
            keys.Add("PC");
            keys.Add("Cooldown");
            keys.Add("GameScore");
        }
        if (keys.Contains("PC"))
            keys.Add("CliCommands");

        int? netRoles = set.GetEnumValueCount("ENetRole");
        if (netRoles is not int roleCount)
            throw new InvalidOperationException("could not read ENetRole.NumEnums() from the script set");

        var actors = new List<SessionActor>();
        foreach (var key in Order.Where(keys.Contains))
            actors.Add(BuildOne(set, Specs[key], roleCount, keys));
        return actors;
    }

    private static string NormalizeKey(string s) =>
        Order.FirstOrDefault(o => o.Equals(s, StringComparison.OrdinalIgnoreCase)) ?? s;

    private static SessionActor BuildOne(ScriptPackageSet set, Spec spec, int roleCount, HashSet<string> inSession)
    {
        var cache = set.GetClassNetCache(spec.ClassName)
            ?? throw new InvalidOperationException($"no class-net-cache for {spec.ClassName}");
        long cdo = set.GetCdoIndex(spec.Package, spec.ClassName);
        if (cdo < 0)
            throw new InvalidOperationException(
                $"could not resolve the CDO net index for {spec.Package}.{spec.ClassName}");

        var owned = cache.AllFields()
            .Where(f => f.Kind == NetFieldKind.Property)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.Ordinal);

        // The owning client's PlayerController must arrive as an AutonomousProxy
        // for the client's engine to adopt it as the local PC; everything else is
        // a SimulatedProxy (wire-format.md §1). `remoteRole` is the actor's real,
        // server-side value — also what the transcribed replication{} conditions
        // (ReplicationConditions.cs) gate on below, so it must stay the server's
        // own authoritative value, not a wire trick.
        var remoteRole = spec.Name == "PC" ? ENetRole.AutonomousProxy : ENetRole.SimulatedProxy;

        // AActor identity — every replicated actor carries these on the initial
        // bunch (Actor.uc:405, condition (!bSkip || bNetInitial) && Role==Authority).
        //
        // m4 7o(11) thread C: the *wire* values for Role/RemoteRole are not just
        // "the server's own values" (the old comment here: "the client's SpawnActor
        // exchanges Role<->RemoteRole, so we send the server-side values"). That
        // exchange (UWorld::SpawnActor, bRemoteOwned) runs *before* the property
        // loop in ReceivedBunch and gets fully overwritten by whatever these two
        // properties carry on the wire (function-map.md's ReceivedBunch branch
        // order) — so the swap never survives to matter, and the wire values are
        // the client's final ones, full stop. Disassembly of
        // AActor::ProcessRemoteFunction (FUN_10B48050, research/phase3/README.md
        // this pass) shows why sending the server's own Role=Authority to the
        // owning connection is fatal: whenever the *calling* actor's own Role ==
        // ROLE_Authority(3), outbound "reliable server" RPCs take an extra,
        // viewport/demo-gated branch that is false on a normal single-viewport
        // client and silently drops the call before it ever reaches ProcessEvent
        // or SendBunch — exactly the "the call that never leaves" symptom. Any
        // other Role value skips that gate and resolves NetDriver->ServerConnection
        // directly. So the *wire* pair for the owning client's own PC must be
        // swapped relative to the server's real values above: Role=AutonomousProxy,
        // RemoteRole=Authority — matching what a real server sends only to an
        // actor's owning connection for these two properties specifically.
        bool isOwnPc = spec.Name == "PC";
        var wireRole = isOwnPc ? ENetRole.AutonomousProxy : ENetRole.Authority;
        var wireRemoteRole = isOwnPc ? ENetRole.Authority : remoteRole;

        var values = new Dictionary<string, RepValue>(StringComparer.Ordinal);
        if (owned.Contains("RemoteRole"))
            values["RemoteRole"] = RepValue.NetRole(wireRemoteRole, roleCount);
        if (owned.Contains("Role"))
            values["Role"] = RepValue.NetRole(wireRole, roleCount);

        if (spec.Name == "PRI" && owned.Contains("currentState"))
        {
            // GOCombatPawn.AttachToPRI uses COMBATSTATE_COMBAT (1) to call
            // SetUseCombatAnimations(true). That unsheathes the weapon pair
            // from TYPE_1HA_SH's pelvis/spine storage sockets onto the authored
            // b_Bip01_Prop1/Prop2 hand bones. Without the normal GOCombatGame
            // instance on the D012 shortcut, the CDO's state leaves them
            // visibly sheathed even though their meshes load correctly.
            int combatStateValues = set.GetEnumValueCount("GOCombatStateEnum")
                ?? throw new InvalidOperationException("GOCombatStateEnum enum not found");
            values["currentState"] = new RepValue.EnumValue(1, combatStateValues);
        }

        if (spec.Name == "GameScore" && owned.Contains("currentPhase"))
        {
            // GOGameScore.IsGameplayInProgress() (GOGameScore.uc:258-267) reads
            // currentPhase directly: true for GAMEPHASE_PROLOGUE(1),
            // ROUND_BEGIN(2), GAMEPLAY(3), or TIEBREAKER(4); false only for the
            // zero-initialized default NONE(0) or the post-round phases (5-7).
            // GAMEPLAY is the steady "a round is live" state gate 4 needs, set
            // through the real script primitive (SetGamePhase, GOGameScore.uc:905)
            // rather than an invented enum ordinal.
            int gamePhaseValues = set.GetEnumValueCount("GOGamePhaseEnum")
                ?? throw new InvalidOperationException("GOGamePhaseEnum enum not found");
            values["currentPhase"] = new RepValue.EnumValue(3, gamePhaseValues);
        }

        // m4 7o(13) continued: explicitly force PHYS_Walking on the Pawn.
        // 7o(13)'s live playtest showed "almost parabolic" movement, consistent
        // with the Pawn staying in whatever Physics the CDO defaults to (nothing
        // in our minimal actor set ever sets it, and native floor-trace code —
        // not script — is what normally flips a falling Pawn to PHYS_Walking).
        // EPhysics's ordinals are decompiled ground truth (Engine/Actor.uc:23),
        // not a guess; only the wire *width* has to come from the package
        // (GetEnumValueCount), same pattern as Role/RemoteRole above. Untested
        // against a live client this session — next action is James at the
        // keyboard, comparing this against the prior CDO-default parabola.
        if (spec.Name == "Pawn" && owned.Contains("Physics"))
        {
            int? physicsValues = set.GetEnumValueCount("EPhysics");
            if (physicsValues is not int physicsCount)
                throw new InvalidOperationException("could not read EPhysics.NumEnums() from the script set");
            values["Physics"] = RepValue.Physics(EPhysics.Walking, physicsCount);
        }

        // Cross-actor references — resolved to a channel index by ArenaSession
        // once the target channel is OpenAcked (wire-format.md §4). Only wired
        // when the target actor is actually in this session.
        var crossRefs = new Dictionary<string, string>(StringComparer.Ordinal);
        void Ref(string prop, string target)
        {
            if (owned.Contains(prop) && inSession.Contains(target)) crossRefs[prop] = target;
        }
        if (spec.Name == "PC")
        {
            Ref("PlayerReplicationInfo", "PRI");
            Ref("Pawn", "Pawn");
            Ref("cliCommands", "CliCommands");
        }
        else if (spec.Name == "PRI")
        {
            // GOPlayerReplicationInfo.Initialise creates this authoritative actor;
            // its repnotify assigns PlayerInfo and lets the Pawn reference the
            // shared combat values. Without it, PreRequestAbility reaches methods
            // through a null pawnCombatValues reference and the native HotKey
            // path rejects activation before any ServerQueueAbility RPC is sent.
            Ref("pawnCombatValues", "CombatValues");
        }
        else if (spec.Name == "Pawn")
        {
            Ref("Controller", "PC");
            // GOCombatPawn.uc:241 (Role == Authority). The client's PlayerTick
            // logs a mismatch every tick until this equals the PC's PRI
            // (GOPlayerController.uc:459-465); ReplicatedEvent runs AttachToPRI.
            Ref("PlayerInfo", "PRI");
            // GOCombatPawn.PostBeginPlay creates this only on Authority. A remote
            // client receives the replicated actor reference instead; CheckUseItem
            // explicitly refuses every hotkey while it is null.
            Ref("cooldownTimers", "Cooldown");
        }

        // m4 step 7o(6): the possession call the client never gets on the m3/m4
        // canned-reply server (research/phase3/README.md 7o(1)/7o(5)) — fire it
        // once Pawn's channel is open + acked, same gate as the Pawn cross-ref
        // above. PlayerController.uc:2296 confirms the signature: one Pawn param.
        var rpcCalls = new List<SessionActor.PendingRpc>();
        if (spec.Name == "PC" && inSession.Contains("Pawn"))
        {
            rpcCalls.Add(new SessionActor.PendingRpc("ClientRestart", new[] { "Pawn" }));

            // GameInfo.RestartPlayer sends ClientSetRotation immediately after
            // possession (Engine/GameInfo.uc:675-678). This calls
            // GODynamicPlayerController.ClientSetRotation and uses
            // ResetCamera/ReturnCamera to restore the camera angles while
            // preserving the current zoom once Pawn is valid. On a clean client
            // cameraDistance therefore remains zero; this RPC is faithful spawn
            // sequencing, not camera initialization (m4-visibility-timeseries).
            // Use the real GOPlayerStart rotation already recovered above; the
            // optional bool still needs its explicit bit in an RPC bunch.
            rpcCalls.Add(new SessionActor.PendingRpc("ClientSetRotation", Array.Empty<string>(), new RepValue[]
            {
                new RepValue.RotatorValue(SpawnRotation.Pitch, SpawnRotation.Yaw, SpawnRotation.Roll),
                new RepValue.BoolValue(false),
            }));
        }

        // m4 7o(10): GODynamicPlayerController.PlayerTick returns early while
        // HUD == none (:1283), before GOTick -> ClientCacheAbilities (:1430).
        // HUD = GOHUD(myHUD) is set only by ClientSetHUD (GOPlayerController.uc:387),
        // which a real server sends from PostLogin right after RestartPlayer
        // (GameInfo.uc:818): ClientSetHUD(HUDType, ScoreBoardType). HUDType is
        // GOGame.GOCombatHUD (GOCombatGame.uc:1224, EL1 -> ELM -> GOCombatGame
        // don't override it); no GO class sets ScoreBoardType, so None.
        if (spec.Name == "PC")
        {
            int hudExport = set.GetExportTableIndex("GOGame", "GOCombatHUD")
                ?? throw new InvalidOperationException("GOGame.GOCombatHUD not found in the script set");
            var hudClass = ObjectRef.FromNetIndex((uint)set.ObjectToIndex("GOGame", hudExport));
            rpcCalls.Add(new SessionActor.PendingRpc("ClientSetHUD", Array.Empty<string>(), new RepValue[]
            {
                new RepValue.ObjectValue(hudClass),
                new RepValue.ObjectValue(ObjectRef.Null),
            }));
        }

        // m4 7o(9): the load screen only drops in GOAvatar.OnSendDataToClientComplete
        // (GOAvatar.uc:2603) -> 0.5 s timer -> OnLoadingCompleteCheck (:2627:
        // OnMapChangeEnd, LoadingScreenDown, NotifyClientDroppedLoadingScreen).
        // A real server sends it from CheckReadyToSendData (:486) after the
        // client's ReadyToReceiveData (called by GOInventory.uc:70) plus
        // SendDataToClient's own RPCs. D012 shortcut: send it straight after the
        // Pawn's refs, bInTraining = IsInTrainingMode() = false in an arena.
        if (spec.Name == "Pawn" && inSession.Contains("PC"))
        {
            rpcCalls.Add(new SessionActor.PendingRpc("OnSendDataToClientComplete",
                Array.Empty<string>(), new RepValue[] { new RepValue.BoolValue(false) }));

            // Focused playable-slice gate 3: populate quickbar slot 1 through
            // GOCombatPawn's own combat-ability replication path. Ability 4216,
            // tier 0 is selected from shipped client data, not from its name:
            // ABI_ClientAbilityData marks isO=1, targetMechanismCode=0
            // (self/no selected target), and chargeGeneration=0; its tier costs
            // zero Ki. The minimal shortcut pawn has visible Axe & Shield meshes,
            // but no inventory seed: GOAvatar.GetWeaponStyle therefore returns
            // style O (0), which is the eligibility check that matters here.
            // Ability 4213 was rejected by live check because chargeGeneration=-4
            // means it consumes four Life charges. Ability 4513 rendered enabled,
            // but clicks never emitted ServerQueueAbility because it requires
            // 1HWSH while the absent inventory seed leaves GetWeaponStyle at O.
            // The script's
            // ReplicatePawnAbilitiesToClient sends 24 fixed entries; its client
            // receiver constructs GOAbilityInstance/GOAbilityTierInstance for
            // instance type 0 at `startAbility + index`. The completion call then
            // runs GOAvatar.OnAbilitiesLoaded, which rebuilds both HUD quickbars.
            var abilityIds = Enumerable.Range(0, 24)
                .Select(i => (RepValue)new RepValue.IntValue(i == 0 ? 4216 : 0)).ToArray();
            var abilityTiers = Enumerable.Range(0, 24)
                .Select(_ => (RepValue)new RepValue.ByteValue(0)).ToArray();
            var abilityInstanceTypes = Enumerable.Range(0, 24)
                .Select(_ => (RepValue)new RepValue.ByteValue(0)).ToArray();
            rpcCalls.Add(new SessionActor.PendingRpc("ClientReceivePawnAbilities",
                Array.Empty<string>(), new RepValue[]
                {
                    new RepValue.IntValue(24),
                    new RepValue.IntValue(0),
                    new RepValue.IntValue(24),
                    new RepValue.StaticArrayValue(abilityIds),
                    new RepValue.StaticArrayValue(abilityTiers),
                    new RepValue.StaticArrayValue(abilityInstanceTypes),
                }));
            rpcCalls.Add(new SessionActor.PendingRpc("ClientReceivePawnAbilitiesComplete",
                Array.Empty<string>()));
        }

        // m4 7o(10): GOCombatAvatar.OnLoadingCompleteCheck (:881) waits on
        // PC.m_bHasPrecachedAbilities, set by ClientCacheAbilities once
        // m_unprocessedCacheEntries is non-empty. The real server's 1 s timer
        // (GOCombatPlayerController.uc:86) sends its GameInstance's m_instanceCache,
        // whose first entry is always 0 (GOGameInstance.RegisterGameTypeAbilities
        // :335-337, run from Initialise before anything else registers). First
        // batch: bIsFreshList = (firstEntry == entryCount) = true, entryCount 1,
        // entry[64] a zeroed local with [0] = 0. The game-type/map ability IDs
        // that follow come from the server's DB and are not known (the no-guess rule), so
        // D012 shortcut: send only the seeded entry.
        if (spec.Name == "PC")
        {
            var entries = Enumerable.Range(0, 64).Select(_ => (RepValue)new RepValue.IntValue(0)).ToArray();
            rpcCalls.Add(new SessionActor.PendingRpc("ClientNotificationOfAvailableCacheEntries",
                Array.Empty<string>(), new RepValue[]
                {
                    new RepValue.BoolValue(true),
                    new RepValue.ByteValue(1),
                    new RepValue.StaticArrayValue(entries),
                }));
        }

        var arrayValues = new Dictionary<string, IReadOnlyDictionary<int, RepValue>>();
        if (spec.Name == "Pawn")
        {
            // Minimal local-test appearance, not a recovered account: male,
            // facial/hair/skin IDs 1 from the shipped AVA_* tables. Body slots
            // 2..8 use -1, selecting the client's default equipment meshes
            // (GOStitchedPawn.UpdateBodyDisplay / GetEquipmentDefaultAssetStrings).
            // -2 is NOT an unequipped slot: UpdateAllBodyDisplay skips it.
            // Struct child order independently read from the live client in
            // m4-appearance-baseline: int assetID, byte diffuse, byte gloss.
            // Wire size is 48 bits, not its padded 8-byte in-memory size.
            int genderValues = set.GetEnumValueCount("GOPawnGender")
                ?? throw new InvalidOperationException("GOPawnGender enum not found");
            int weaponTypeValues = set.GetEnumValueCount("GOWeaponType")
                ?? throw new InvalidOperationException("GOWeaponType enum not found");
            values["gender"] = new RepValue.EnumValue(1, genderValues);
            // Shipped EQU_AssetTypes row 43 is Axe & Shield, whose
            // EQU_WeaponTypeCodes mapping selects TYPE_1HA_SH (0). Asset model
            // 299 is the first authored 1HA + shield pair. GOAvatar.OnUpdateWeaponItem
            // copies those decoded seed fields into weaponType/weaponData, and
            // GOStitchedPawn.UpdateWeaponDisplay resolves asset 299 through
            // EQU_AssetModels before attaching both meshes to the live hand bones.
            values["weaponType"] = new RepValue.EnumValue(0, weaponTypeValues);
            values["weaponData"] = new RepValue.StructValue(new RepValue[]
            {
                new RepValue.IntValue(299),
                new RepValue.ByteValue(0),
                new RepValue.ByteValue(0),
            });
            values["m_skinColorIndex"] = new RepValue.ByteValue(1);
            values["bIsBodyDataComplete"] = new RepValue.BoolValue(true);
            arrayValues["BodyData"] = Enumerable.Range(0, 9).ToDictionary(
                i => i, i => (RepValue)new RepValue.StructValue(new RepValue[]
                {
                    new RepValue.IntValue(i < 2 ? 1 : -1),
                    new RepValue.ByteValue(i == 1 ? (byte)1 : (byte)255),
                    new RepValue.ByteValue(255),
                }));
        }

        // Initial bunch to the owning client: bNetInitial / bNetOwner / bNetDirty
        // all set, Role == Authority (wire-format.md §3). bSkipActorPropertyReplication
        // is the Info.uc class default for GRI/PRI; PC/Pawn keep it false.
        // Info.uc's class default covers GRI/PRI; GOGameScore.uc:1816 sets it
        // directly on its own defaultproperties.
        bool bSkipPropertyReplication = spec.Name is "GRI" or "PRI" or "GameScore";
        var ctx = new RepContext
        {
            Role = ENetRole.Authority,
            RemoteRole = remoteRole,
            BNetInitial = true,
            BNetOwner = true,
            BNetDirty = true,
            BSkipActorPropertyReplication = bSkipPropertyReplication,
            BIsBodyDataComplete = spec.Name == "Pawn",
        };

        // GRI/PRI aren't physical actors (no CollisionComponent, never simulate
        // physics client-side) so (0,0,0) is harmless for them; PC and Pawn spawn
        // at the real player start above.
        bool isSpatial = spec.Name is "PC" or "Pawn";

        // m4 7o(13) continued a sixth time: BNetInitialRotation must mirror the
        // real Archetype's own bNetInitialRotation flag, not our own "is this
        // actor spatial" guess (the no-guess rule) -- wire-format.md §1's disassembly is
        // explicit that the CLIENT decides whether to expect a compressed
        // Rotation *purely from its own already-loaded Template's flags*
        // (`UBOOL bReadRot = (Template->[0x84] >> 23) & 1`), never from anything
        // on the wire. `isSpatial=true` (this code, before this fix) sent one
        // anyway for PC/Pawn. Checked against the decompiled hierarchy, not
        // guessed: `bNetInitialRotation` (Actor.uc:280) is only ever set true in
        // KActor/KAsset/SVehicle's defaultproperties (physics props, vehicles) --
        // never in Pawn/GOStitchedPawn/GOPawn/GOCombatPawn/GOAvatar/GOCombatAvatar
        // or Controller/PlayerController/GOCombatPlayerController's chain, so the
        // real CDO value here is the un-overridden engine default, false. Sending
        // an extra 12 bits (this build's SpawnRotation: 1+1+8+1 for pitch/yaw/roll,
        // wire-format.md's `FRotator::SerializeCompressed`) the client never reads
        // shifts every bit after it -- caught live this session (propapply-probe.js):
        // PC's and Pawn's *entire* initial property block decoded as garbage
        // (a Function-typed class-cache node immediately, or plausible-looking
        // but wrong properties like "bDevSpawn"/"weaponData" at implausible
        // handles) while GRI/PRI, which never set this flag, decoded Role/
        // RemoteRole cleanly. Cross-ref update bunches (Controller, PlayerInfo)
        // decoded fine too -- BuildUpdateBunches never writes a channel-open
        // record at all, so they were never exposed to this misalignment.
        // Trade-off: the Pawn no longer gets its GOPlayerStart-derived facing
        // (SpawnRotation) on the wire this way -- it needs the ordinary
        // replicated "Rotation" property instead, gated by its own
        // replication{} condition (ReplicationConditions.cs), not attempted
        // this session.
        bool bNetInitialRotation = false;

        return new SessionActor
        {
            Name = spec.Name,
            ClassName = spec.ClassName,
            Cache = cache,
            Archetype = ObjectRef.FromNetIndex((uint)cdo),
            IsDynamic = true,
            Location = isSpatial ? SpawnLocation : (0f, 0f, 0f),
            BNetInitialRotation = bNetInitialRotation,
            Rotation = bNetInitialRotation ? SpawnRotation : (0, 0, 0),
            ScalarValues = values,
            ArrayValues = arrayValues,
            CrossRefs = crossRefs,
            RpcCalls = rpcCalls,
            InitialContext = ctx,
        };
    }
}
