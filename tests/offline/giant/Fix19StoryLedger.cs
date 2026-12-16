using System;
using System.Threading;
using dc.cine;
using dc.en.mob.boss;
using dc.pr;
using HarmonyLib;
using HaxeProxy.Runtime;

public static partial class BossReplicaOwnerChecks
{
    static dc.pr.Game? reusedPointerGame;
    static nint reusedPointer;

    static void ClearStoryTransport()
    {
        physicalLobby.GetProperty("NetRef", Any)!.SetValue(null, null);
        Field(Mod, "_net").SetValue(null, null);
    }

    static DookuBeast JoinStoryAwardGuest(int runId, bool hostOn, string live, string run)
    {
        Call("ClearTrackingForLevelChange");
        SetMenu(true);
        BeginMode("existing client");
        EnterStoryGuestRole();
        NewStoryAwardGame(runId, 4091);
        PhysicalHandshake();
        SetMenu(!hostOn);
        var beast = (DookuBeast)MakeReceiptRoom(typeof(DookuBeast));
        NewReceiptEndpoints();
        PhysicalReceive(live, run);
        Require(CoordinatorCall("GetCurrentRemoteDescriptor") != null, "guest descriptor missing");
        return beast;
    }

    static void EnterStoryGuestRole() =>
        Method(physicalLobby, "SetRole").Invoke(null, new object[] { NetRole.Client });

    static void PrepareStoryDisconnect()
    {
        Require(CoordinatorCall("GetCurrentRemoteDescriptor") != null, "disconnect is missing its active launch");
        Method(physicalLobby, "MarkInRun").Invoke(null, null);
    }

    static void DispatchStoryDisconnect()
    {
        Method(physicalLobby, "NotifyRemoteDisconnected").Invoke(null, new object[] { NetRole.Client });
        Require(physicalLobby.GetProperty("NetRef", Any)!.GetValue(null) == null &&
            CoordinatorCall("GetCurrentRemoteDescriptor") == null &&
            (bool)Field(physicalLobby, "_hostDisconnectCountdownActive").GetValue(null)!,
            "disconnect did not clear launch and start the countdown");
    }

    public static void DoubleDropCredits()
    {
        AwardProbeSetup();
        IsolateDisconnectEndpoints();
        var packet = HostWeaponPacket(12810);
        string offLive = EmptyHostOff();
        bool passed = true;
        foreach (bool hostOn in new[] { true, false })
        foreach (bool sameLaunch in new[] { true, false })
        foreach (bool stopBeforeDispatch in new[] { false, true })
        {
            int runId = ++independentAwardRun;
            string run = Guid.NewGuid().ToString("N");
            string live = hostOn ? packet.Live : offLive;
            var beast = JoinStoryAwardGuest(runId, hostOn, live, run);
            var launch = CoordinatorCall("GetCurrentRemoteDescriptor");
            var descriptor = physicalDescriptor;
            var firstGame = ReviewGame;
            string nonce = ConnectionNonce();
            reviewVRequests = 0;
            FinishBeast(beast, true);
            Require(Effects('V') == 1 && reviewVRequests == 0, "first Game did not earn an unpaid award");
            PrepareStoryDisconnect();
            DispatchStoryDisconnect();
            Method(physicalLobby, "ResetHostDisconnectCountdown").Invoke(null, null);

            if (sameLaunch)
            {
                EnterStoryGuestRole();
                resumeDescriptor = descriptor;
                try { RecreateClientRoom(false, false); }
                finally { resumeDescriptor = null; }
                SetMenu(!hostOn);
                NewStoryAwardGame(runId, 4091);
                MakeReceiptRoom(typeof(DookuBeast));
                level.game = ReviewGame;
                PhysicalReceive(live, run);
            }
            else JoinStoryAwardGuest(runId, hostOn, live, Guid.NewGuid().ToString("N"));

            Require(!ReferenceEquals(ReviewGame, firstGame) && ConnectionNonce() != nonce &&
                ReferenceEquals(launch, CoordinatorCall("GetCurrentRemoteDescriptor")) == sameLaunch,
                "the rejoin did not establish the requested Game and launch");
            var credits = Blank<Credits>();
            ReviewGame.curCine = credits;
            Require(Effects('V') == 0 && GiveCreditsAchievements() == 0 && reviewVRequests == 0,
                "the reloaded list should be empty at the first credits payout");
            PrepareStoryDisconnect();
            // The test transport has no Steam connection. Cancel its lifetime as the receive loop would.
            ((CancellationTokenSource)Field(typeof(NetNode), "_cts").GetValue(net)!).Cancel();
            Require(!net.IsAlive, "the rejoined transport did not close");
            if (stopBeforeDispatch) FinishCredits(credits);
            DispatchStoryDisconnect();
            if (!stopBeforeDispatch) FinishCredits(credits);
            int atStop = reviewVRequests;
            int pending = Effects('V');
            var replayedCredits = Blank<Credits>();
            ReviewGame.curCine = replayedCredits;
            FinishCredits(replayedCredits);
            bool row = atStop == (sameLaunch ? 1 : 0) && reviewVRequests == atStop && pending == 0;
            Console.WriteLine($"DOUBLE-DROP hostOn={hostOn} sameLaunch={sameLaunch} stopBeforeDispatch={stopBeforeDispatch} atStop={atStop} " +
                $"afterReplay={reviewVRequests} pending={pending} {(row ? "PASS" : "FAIL")}");
            passed &= row;
            Method(physicalLobby, "ResetHostDisconnectCountdown").Invoke(null, null);
        }
        Require(passed, "second disconnect did not isolate the final credits payout");
    }

    public static void ReuseStoryGamePointer(object __instance, ref nint __result)
    {
        if (ReferenceEquals(__instance, reusedPointerGame)) __result = reusedPointer;
    }

    public static void StoryAwardAddressReuse()
    {
        AwardProbeSetup();
        Hooks.Patch(Method(typeof(HaxeProxyBase), "get_HashlinkPointer"),
            postfix: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(ReuseStoryGamePointer)));
        var packet = HostWeaponPacket(12820);
        string offLive = EmptyHostOff();
        bool passed = true;
        foreach (bool hostOn in new[] { true, false })
        foreach (string scenario in new[] { "coop-to-solo", "solo-to-coop", "credits-stopped", "without-save-data" })
        {
            reusedPointerGame = null;
            int runId = ++independentAwardRun;
            string live = hostOn ? packet.Live : offLive;
            bool noData = scenario == "without-save-data";
            bool creditsFirst = scenario == "credits-stopped";
            bool soloFirst = scenario == "solo-to-coop" || noData;
            if (soloFirst)
            {
                ClearStoryTransport();
                NewStoryAwardGame(runId, 777);
            }
            else JoinStoryAwardGuest(runId, hostOn, live, Guid.NewGuid().ToString("N"));
            if (noData) ReviewGame.data = null!;
            reviewVRequests = 0;
            if (creditsFirst) PayHostCredits();
            else FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            Require(reviewVRequests == 0 && Effects('V') == (creditsFirst ? 0 : 1), "first Game was not qualified");
            var firstGame = ReviewGame;
            reusedPointer = firstGame.HashlinkPointer;

            if (scenario == "solo-to-coop") JoinStoryAwardGuest(runId, hostOn, live, Guid.NewGuid().ToString("N"));
            else
            {
                ClearStoryTransport();
                NewStoryAwardGame(runId, 777);
            }
            if (noData) ReviewGame.data = null!;
            reusedPointerGame = ReviewGame;
            Require(!ReferenceEquals(ReviewGame, firstGame) && ReviewGame.HashlinkPointer == reusedPointer &&
                ReviewGame.user.userId == firstGame.user.userId && (noData || ReviewGame.data.curRunId == firstGame.data.curRunId),
                "fixture requires distinct Games at the same address with matching save identity");

            if (creditsFirst) FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            int atKill = reviewVRequests;
            int pending = Effects('V');
            PayHostCredits();
            int atCredits = reviewVRequests - atKill;
            int expected = creditsFirst ? 1 : 0;
            bool row = atKill == 0 && pending == expected && atCredits == expected;
            Console.WriteLine($"ADDRESS-REUSE hostOn={hostOn} scenario={scenario} atKill={atKill} " +
                $"pending={pending} atCredits={atCredits} {(row ? "PASS" : "FAIL")}");
            passed &= row;
        }
        Require(passed, "an award or credits flag survived native address reuse");
    }

    public static void SoloSideModeAwards()
    {
        AwardProbeSetup();
        bool passed = true;
        foreach (bool bossRush in new[] { true, false })
        foreach (string mainStory in new[] { "unearned", "earned", "credits-stopped" })
        {
            BeginMode("existing client");
            PhysicalLevel();
            ClearStoryTransport();
            int runId = ++independentAwardRun;
            NewStoryAwardGame(runId, 777);
            reviewVRequests = 0;
            if (mainStory == "earned") FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            if (mainStory == "credits-stopped") PayHostCredits();
            Require(reviewVRequests == 0, "main Game paid before the side mode");

            // These native launch variants can reuse UserStats.runs with a fresh Game and award list.
            NewStoryAwardGame(runId, 888);
            if (bossRush) storyBossRushGame = ReviewGame;
            else storyTrainingGame = ReviewGame;
            FinishBeast((DookuBeast)MakeReceiptRoom(typeof(DookuBeast)), true);
            int sideRequests = reviewVRequests;
            int sidePending = Effects('V');

            storyBossRushGame = storyTrainingGame = null;
            NewStoryAwardGame(runId, 777);
            PayHostCredits();
            int mainCredits = reviewVRequests - sideRequests;
            bool row = sideRequests == 0 && sidePending == 1 && mainCredits == (mainStory == "earned" ? 1 : 0);
            Console.WriteLine($"SIDE-MODE bossRush={bossRush} mainStory={mainStory} sideRequests={sideRequests} " +
                $"sidePending={sidePending} mainCredits={mainCredits} {(row ? "PASS" : "FAIL")}");
            passed &= row;
        }
        Require(passed, "the side Game shared the main story ledger");
    }
}
