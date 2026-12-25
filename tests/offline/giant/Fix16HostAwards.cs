using System;
using System.Collections;
using dc;
using dc.cine;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.tool;
using HarmonyLib;

public static partial class BossReplicaOwnerChecks
{
    static int independentAwardRun;

    // The detached singleton is reused across histories. Supply the distinct
    // native run identities that separate real host and guest processes.
    static void BeginIndependentAwardRun()
    {
        var data = Blank<GameData>();
        data.gameSeed = 4091;
        data.curRunId = ++independentAwardRun;
        ReviewGame.data = data;
    }

    public static void UnwrittenAwardAcrossLoad()
    {
        AwardProbeSetup();
        IsolateDisconnectEndpoints();
        var guard = Method(physicalLobby, "TrySaveClientWorldBeforeHostAutoExit");
        Hooks.Unpatch(guard, Method(typeof(BossReplicaOwnerChecks), nameof(CheckpointAtDisconnect)));
        Hooks.Patch(guard, transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(DisconnectMainGlobals)));
        var gameData = Sync.Assembly.GetType("DeadCellsMultiplayerMod.GameDataSync", true)!;
        Hooks.Patch(Method(gameData, "ClearRemoteSerializerState"),
            postfix: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(ObservedLocalRestore)));
        var packet = HostWeaponPacket(11110);
        SetMenu(false);
        var offDead = Snapshot();
        var offLive = EmptyHostOff();
        foreach (bool hostOn in new[] { true, false })
        foreach (bool snapshotBeforeStop in new[] { true, false })
        {
            Call("ResetForFullGameDispose", "new independent unwritten award run");
            BeginIndependentAwardRun();
            SetMenu(true);
            BeginMode("existing client");
            PhysicalHandshake();
            SetMenu(!hostOn);
            MakeReceiptRoom(typeof(DookuBeast));
            NewReceiptEndpoints();
            var oldBytes = SerializeAwardField();
            var live = hostOn ? packet.Live : offLive;
            var dead = hostOn ? packet.Dead : offDead;
            string run = Guid.NewGuid().ToString("N");
            string nonce = ConnectionNonce();
            PhysicalReceive(dead, run);
            Require(Effects('V') == 1, "host reward missing before disconnect");

            restoredLocalSerializer = saveAttempts = 0;
            Method(physicalLobby, "SetRole").Invoke(null, new object[] { NetRole.Client });
            Method(physicalLobby, "MarkInRun").Invoke(null, null);
            Method(physicalLobby, "NotifyRemoteDisconnected").Invoke(null, new object[] { NetRole.Client });
            Require(physicalLobby.GetProperty("NetRef", Any)!.GetValue(null) == null &&
                restoredLocalSerializer == 1 && saveAttempts == 0, "guest world did not take the non-persist path");
            Method(physicalLobby, "ResetHostDisconnectCountdown").Invoke(null, null);
            SameHostReload(!hostOn, nonce);
            var beast = (DookuBeast)MakeReceiptRoom(typeof(DookuBeast));
            NewEndgameList();
            UnserializeAwardField(oldBytes);
            int restored = Effects('V');
            PhysicalReceive(snapshotBeforeStop ? dead : live, run);
            Require(beast.life > 0, "host snapshot took over the guest fight");
            FinishBeast(beast, false);

            reviewVRequests = 0;
            var credits = Blank<Credits>();
            ReviewGame.curCine = credits;
            GiveCreditsAchievements();
            FinishCredits(credits);
            int atStop = reviewVRequests;
            RunFrames(180);
            PhysicalReceive(dead, run);
            Console.WriteLine($"UNWRITTEN-AWARD hostOn={hostOn} guestOn={PhysicalSetting} snapshotBeforeStop={snapshotBeforeStop} restored={restored} atStop={atStop} afterResend={reviewVRequests} pending={Effects('V')}");
        }
    }

    static void HostAwardProbeSetup()
    {
        AwardProbeSetup();
        // Host resends read the sprite even when this detached actor has no animation.
        var sprite = typeof(dc.libs.heaps.slib.HSprite);
        Fields(sprite, "_animManager", "lib", "groupName");
        Patch(sprite, "get_anim", nameof(Skip));
    }

    static void BeginStoryAwardHost(bool hostOn)
    {
        Call("ResetForFullGameDispose", "new independent host");
        SetMenu(true);
        BeginMode("existing client");
        net = (NetNode)Activator.CreateInstance(typeof(NetNode), nonPublic: true)!;
        ((IDictionary)Field(typeof(NetNode), "_steamClients").GetValue(net)!).Clear();
        ((IDictionary)Field(typeof(NetNode), "_steamClientIdsBySteam").GetValue(net)!).Clear();
        Field(Mod, "_net").SetValue(null, net);
        physicalLobby.GetProperty("NetRef", Any)!.SetValue(null, net);
        Require(net.IsHost && net.IsAlive, "host transport constructor did not start");
        PhysicalLevel();
        SetMenu(hostOn);
        CoordinatorCall("OnRoleChanged", NetRole.Client, NetRole.Host);
        BeginIndependentAwardRun();
        level.game = ReviewGame;
        NewEndgameList();
        catRequests = reviewVRequests = 0;
    }

    static object CommitHostAwardLaunch() => CoordinatorCall("CreateOrReuseHostDescriptor", 4091, 1, "new", "offline-story",
        0d, 0, 0, (ulong)0, 0, 2, 0, 0, 0, 0, null, null, (ulong)0, null)
        ?? throw new InvalidOperationException("host run descriptor missing");

    static void PayHostCredits()
    {
        var credits = Blank<Credits>();
        ReviewGame.curCine = credits;
        GiveCreditsAchievements();
        FinishCredits(credits);
    }

    public static void HostAwardRuns()
    {
        HostAwardProbeSetup();
        Patch(typeof(InventItem), "getItemKind", nameof(ItemKind));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", nameof(StringValue));
        Patch(typeof(dc.pr.Game), "isBossRush", nameof(Skip));
        Patch(typeof(dc.pr.Game), "isTraining", nameof(Skip));
        itemKind = "SpawnCat";
        foreach (bool hostOn in new[] { true, false })
        {
            BeginStoryAwardHost(hostOn);
            var data = ReviewGame.data;
            int catAfterReplay = 0;
            int vampireAfterReplay = 0;
            int pendingAfterReplay = 0;
            int pendingBeforeNewPayout = 0;
            for (int launch = 1; launch <= 2; launch++)
            {
                if (launch == 2)
                {
                    // Reuse the seed. A fresh launch still has its own paid set.
                    CoordinatorCall("OnRoleChanged", NetRole.Host, NetRole.Client);
                    CoordinatorCall("OnRoleChanged", NetRole.Client, NetRole.Host);
                    data.curRunId++;
                }
                CommitHostAwardLaunch();
                var beast = (DookuBeast)MakeReceiptRoom(typeof(DookuBeast));
                level.game = ReviewGame;
                NewEndgameList();
                FinishBeast(beast, true);
                if (launch == 2) pendingBeforeNewPayout = Effects('V');
                FinishCat((Death)MakeReceiptRoom(typeof(Death)), true);
                PayHostCredits();
                if (launch == 2) break;

                // Reload the same native run with an empty award list. A seed retry in
                // LevelGen.generate #31796 can update gameSeed without starting a new run.
                data.gameSeed++;
                NewEndgameList();
                PhysicalLevel();
                level.game = ReviewGame;
                FinishCat((Death)MakeReceiptRoom(typeof(Death)), true);
                FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
                RunFrames(180);
                catAfterReplay = catRequests;
                vampireAfterReplay = reviewVRequests;
                pendingAfterReplay = Effects('V');
            }
            Console.WriteLine($"HOST-AWARD-RUN hostOn={hostOn} retainedCat={catAfterReplay} retainedVampire={vampireAfterReplay} pendingAfterReplay={pendingAfterReplay} pendingBeforeNewPayout={pendingBeforeNewPayout} newCatTotal={catRequests} newVampireTotal={reviewVRequests}");
        }
    }

    static void NewStoryAwardGame(int runId, int seed)
    {
        var oldGame = ReviewGame;
        ReviewGame = Blank<dc.pr.Game>();
        ReviewGame.hero = Hero;
        ReviewGame.user = awardUser;
        ReviewGame.data = Blank<GameData>();
        ReviewGame.data.curRunId = runId;
        ReviewGame.data.gameSeed = seed;
        level.game = ReviewGame;
        NewEndgameList();
        Require(ReviewGame.HashlinkPointer != oldGame.HashlinkPointer, "launch reused the old native Game");
    }

    // The restart hook reads the native enum parameters before calling User.newGame.
    // A detached enum has no HashLink storage, so preserve both constructor arguments.
    static bool RestartLaunchArgs(LaunchMode.NewGame __instance, bool __0, bool __1)
    {
        __instance.Param0 = __0;
        __instance.Param1 = __1;
        return false;
    }

    public static void HostAwardRestart()
    {
        HostAwardProbeSetup();
        var gameData = Sync.Assembly.GetType("DeadCellsMultiplayerMod.GameDataSync", true)!;
        Patch(typeof(User), "pickDeathItem", nameof(Skip));
        Fields(typeof(LaunchMode.NewGame), "Param0", "Param1");
        Patch(typeof(LaunchMode.NewGame).GetConstructor(new[] { typeof(bool), typeof(bool) })!, nameof(RestartLaunchArgs));
        foreach (var endpoint in new[] { "ResolveCurrentRunIsCustom", "ResolveCurrentRunStreamEnabled",
                                         "SendBossRune", "SendSerializerSync", "SendHeroSkin", "SendHeroHeadSkin" })
            Patch(gameData, endpoint, nameof(Skip));
        foreach (bool hostOn in new[] { true, false })
        foreach (bool synchronized in new[] { false, true })
        foreach (bool creditsFirst in new[] { false, true })
        {
            BeginStoryAwardHost(hostOn);
            var launch = CommitHostAwardLaunch();
            int nativeRun = ReviewGame.data.curRunId;
            if (creditsFirst) PayHostCredits();
            else FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            int firstPending = Effects('V');
            int firstRequests = reviewVRequests;
            RunFrames(30);

            // The guest and host restart paths share this hook. A synchronized restart
            // can reuse both the launch descriptor and the run ID from the saved User.
            if (synchronized)
            {
                Method(gameData, "BeginSameRunRestart").Invoke(null, new object[] { 4091 });
                int launches = 0;
                Hook_User.orig_newGame native = (_, seed, _, stream, custom, mode) =>
                {
                    Require(seed == 4091 && mode is LaunchMode.NewGame, "wrong native restart launch");
                    Require(!custom && stream == creditsFirst, "lost native restart flags");
                    NewStoryAwardGame(nativeRun, seed);
                    launches++;
                };
                Method(gameData, "user_hook_new_game").Invoke(null,
                    new object?[] { native, awardUser, 4091, null, false, false, new LaunchMode.NewGame(false, creditsFirst) });
                Require(launches == 1, "native restart was not run once");
            }
            else NewStoryAwardGame(++independentAwardRun, 4091);
            PhysicalLevel();
            RunFrames(30);

            if (creditsFirst) FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            int secondBeforeCredits = reviewVRequests - firstRequests;
            int secondPending = Effects('V');
            PayHostCredits();
            bool sameLaunch = ReferenceEquals(launch, CoordinatorCall("GetCurrentHostDescriptor"));
            bool sameNativeId = nativeRun == ReviewGame.data.curRunId;
            Console.WriteLine($"HOST-AWARD-RESTART hostOn={hostOn} synchronized={synchronized} creditsFirst={creditsFirst} " +
                $"sameLaunch={sameLaunch} sameNativeId={sameNativeId} firstPending={firstPending} firstRequests={firstRequests} " +
                $"secondBeforeCredits={secondBeforeCredits} secondPending={secondPending} secondAtCredits={reviewVRequests - firstRequests - secondBeforeCredits}");
        }
    }

    public static void CrossModeCarry()
    {
        HostAwardProbeSetup();
        var packet = HostWeaponPacket(12210);
        SetMenu(false);
        string offLive = EmptyHostOff();
        var scenarios = new[]
        {
            ("guest", "earned-unpaid"), ("guest", "credits-stopped"), ("guest", "new-run-id"),
            ("host", "earned-unpaid"), ("host", "credits-stopped"), ("host", "new-run-id"),
            ("guest", "solo-to-coop"), ("guest", "solo-to-coop-new-run-id")
        };
        foreach (var (role, scenario) in scenarios)
        foreach (bool hostOn in new[] { true, false })
        {
            bool sameRunId = !scenario.EndsWith("new-run-id", StringComparison.Ordinal);
            bool soloFirst = scenario.StartsWith("solo-to-coop", StringComparison.Ordinal);
            bool creditsFirst = scenario == "credits-stopped";
            int runId = ++independentAwardRun;
            int secondRunId = sameRunId ? runId : ++independentAwardRun;
            DookuBeast JoinGuest(int id)
            {
                Call("ClearTrackingForLevelChange");
                SetMenu(true);
                BeginMode("existing client");
                NewStoryAwardGame(id, 4091);
                PhysicalHandshake();
                SetMenu(!hostOn);
                var beast = (DookuBeast)MakeReceiptRoom(typeof(DookuBeast));
                NewReceiptEndpoints();
                PhysicalReceive(hostOn ? packet.Live : offLive, Guid.NewGuid().ToString("N"));
                Require(CoordinatorCall("GetCurrentRemoteDescriptor") != null, "guest descriptor missing");
                return beast;
            }
            void LoadSolo(int id)
            {
                physicalLobby.GetProperty("NetRef", Any)!.SetValue(null, null);
                Field(Mod, "_net").SetValue(null, null);
                NewStoryAwardGame(id, 777);
            }

            reviewVRequests = 0;
            DookuBeast? firstBoss = null;
            if (soloFirst) LoadSolo(runId);
            else if (role == "guest") firstBoss = JoinGuest(runId);
            else
            {
                BeginStoryAwardHost(hostOn);
                NewStoryAwardGame(runId, 4091);
                CommitHostAwardLaunch();
            }

            if (creditsFirst) PayHostCredits();
            else FinishBeast(firstBoss ?? (DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            int firstPending = Effects('V');
            int firstRequests = reviewVRequests;

            // Imported slots share the User ID and can repeat curRunId. Model a new native
            // Game at the mode switch, with neither a full-dispose nor a restart reset.
            if (soloFirst) JoinGuest(secondRunId);
            else LoadSolo(secondRunId);
            if (creditsFirst) FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            RunFrames(30);
            int pending = Effects('V');
            int killRequests = reviewVRequests - firstRequests;
            PayHostCredits();
            Console.WriteLine($"CROSS-MODE role={role} scenario={scenario} hostOn={hostOn} sameRunId={sameRunId} " +
                $"firstPending={firstPending} firstRequests={firstRequests} pendingBeforeCredits={pending} " +
                $"killRequests={killRequests} creditsRequests={reviewVRequests - firstRequests - killRequests}");
        }
    }
}
