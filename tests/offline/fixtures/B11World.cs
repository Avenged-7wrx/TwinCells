using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using Serilog;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Sync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// Exercise the built callbacks. The session factory has no transport, and all save paths
// and game objects below belong to this isolated process.
public static class B11World
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly Harmony Hooks = new("TwinCells.Offline.B11World");
    static readonly TitleScreen Title = Blank<TitleScreen>();
    static readonly Game Game = Blank<Game>();
    static readonly Mob Actor = Blank<Mob>();
    static readonly dc.Entity Guest = Blank<Hero>();
    static string root;
    static int checks, failures, contacts, draws, dies, skips, errors, joins, native, starts;
    static bool intro, barrier, throwing, opened, transitioning, connecting;
    static HaxeProxy.Runtime.HlFunc<dc.libs.Process> deferred;
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static MethodInfo Method(Type t, string name) => t.GetMethod(name, Any) ?? throw new MissingMethodException(t.Name,name);
    static object Session(string name, params object[] args) => Method(typeof(SessionTeardown),name).Invoke(null,args);
    static object MobCall(string name, params object[] args) => Method(typeof(Sync),name).Invoke(null,args);
    static void Patch(Type t, string name, string handler = nameof(Skip)) =>
        Hooks.Patch(AccessTools.GetDeclaredMember(Method(t,name)), new HarmonyMethod(typeof(B11World),handler) { priority = Priority.First });
    static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
            foreach (var m in type.GetProperty(name,Any).GetAccessors(true))
                Hooks.Patch(AccessTools.GetDeclaredMember(m), transpiler: new HarmonyMethod(typeof(EagerChallengeJoin),nameof(EagerChallengeJoin.PropertyBody)));
    }
    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {detail}");
    }
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool SaveRoot(ref string __result) { __result = root; return false; }
    static bool SaveSlot(int? __0, ref int __result) { __result = __0 ?? 2; return false; }
    static bool Text(string __0, ref string __result) { __result = __0; return false; }
    static bool Bind()
    {
        starts++;
        if (!connecting) throw new IOException("fixture bind/join failed");
        var client = (NetNode)Session("Start",NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",Any).SetValue(client,false);
        return false;
    }
    static bool ErrorPopup() { errors++; return false; }
    static bool JoinMenu() { joins++; return false; }
    static bool GameClass(ref _Game __result) { __result = Blank<_Game>(); return false; }
    static bool CurrentGame(ref Game __result) { __result = Game; return false; }
    static bool Suppress() { skips++; return false; }
    static bool Intro(ref bool __result) { __result = intro; return false; }
    static int storyCalls, endedExits;
    static dc.Main endedMain;
    static bool Story(ref bool __result) { storyCalls++; __result = barrier; return false; }
    static bool EndedUser(ref dc.User __result) { __result = Blank<dc.User>(); return false; }
    static bool ExitQueue(string __0)
    {
        if (__0 != "story:ended-world") return true;
        endedExits++;
        return false;
    }
    static bool Nearby(ref dc.Entity __1, ref bool __result) { __1 = Guest; return Yes(ref __result); }
    static bool Contact(dc.Entity __0) { if (ReferenceEquals(__0,Guest)) contacts++; return false; }
    static bool Resolve(ref Mob __result) { __result = Actor; return false; }
    static bool Draw(ref NetNode.MobDraw __4, ref bool __result)
    {
        __4 = new NetNode.MobDraw(2, 77, false, true, 1);
        return Yes(ref __result);
    }
    static bool Sent(IReadOnlyList<NetNode.MobDraw> __0) { if (opened) draws += __0.Count; return false; }
    static bool Die(Mob __instance)
    {
        if (++dies == 1) throw new InvalidOperationException("fixture death interrupted");
        EagerChallengeJoin.Set(__instance,true,"onDieDone");
        return false;
    }
    static bool StartGame()
    {
        starts++;
        Lobby.OnMainLaunchGame((_,_,_,_) => {
            native++;
            if (transitioning)
            {
                var hook = Method(typeof(Lobby),"OnClientLaunchTransition").CreateDelegate<dc.Hook_Main.hook_transition>();
                hook((_,_,factory,_,_,_) => deferred = factory,null,null,() => null,default,null,null);
            }
            if (throwing) throw new IOException("fixture launch interrupted");
        },endedMain,null,null,null);
        return false;
    }

    static void Save()
    {
        Patch(typeof(Lobby),"InitializeMenuUiHooks");
        var live = Lobby.GetMultiplayerSaveLivePath(2);
        var flag = Lobby.GetMultiplayerSaveGuardSentinelPath();
        if (!live.StartsWith(root + Path.DirectorySeparatorChar) || !flag.StartsWith(root + Path.DirectorySeparatorChar))
            throw new Exception("fixture save root");
        Directory.CreateDirectory(Path.GetDirectoryName(live));
        File.WriteAllText(live,"B");
        File.WriteAllText(live+".bak","B");
        File.WriteAllText(live+".bak2","A");
        File.WriteAllText(flag,"2|2026-01-01T10:00:00Z");
        Lobby.Initialize(Log.Logger);
        Lobby.NotifyRunLaunchPhaseForSaveGuard("Lobby");
        Lobby.NotifyRunLaunchPhaseForSaveGuard("LoadingLevel");
        Check(File.ReadAllText(live) == "B" && File.ReadAllText(live+".bak") == "B" &&
            File.ReadAllText(live+".bak2") == "A" && File.Exists(flag),
            "L01 manual retry keeps live and both backups, bak2=" + File.ReadAllText(live+".bak2"));
        Lobby.NotifyRunLaunchPhaseForSaveGuard("Playing");
        Check(!File.Exists(flag),"L01 Playing disarms the retry");
        File.WriteAllText(live,"new");
        Lobby.NotifyRunLaunchPhaseForSaveGuard("LoadingLevel");
        Check(File.ReadAllText(live+".bak") == "new" && File.ReadAllText(live+".bak2") == "B",
            "L01 rotation resumes after Playing");
        Lobby.NotifyRunLaunchPhaseForSaveGuard("Lobby");
        Check(!File.Exists(flag),"L01 a cancelled fresh launch disarms");
    }

    static void Menus()
    {
        typeof(ModCore.Module<ModCore.Modules.GetText>).GetField("instance",Any).SetValue(null,Blank<ModCore.Modules.GetText>());
        Hooks.Patch(typeof(ModCore.Modules.GetText).GetMethod("GetString",Any,null,new[]{typeof(string)},null),
            new HarmonyMethod(typeof(B11World),nameof(Text)));
        Patch(typeof(TitleScreen),"clearMenu");
        foreach (var name in new[]{"GetIsMainMenu","SetIsMainMenu","RemoveMenuItems","PublishLobbyDifficulty",
            "DrawPairPanel","GetContinueButtonLabel","DrawHostDifficulty","IsHostContinueCompatible","ResolveCurrentSaveIsCustom"})
            Patch(typeof(Lobby),name);
        Patch(typeof(_ConnectionUI),"ShouldAutoHideConnectionUI");
        Patch(typeof(ConnectionUI),"NotifyConnectionsChanged");
        Patch(typeof(TwinCells.UI.GameLanguage),"IsRussian");
        Patch(typeof(ModEntry),"StartHostFromMenu",nameof(Bind));
        Patch(typeof(ModEntry),"StartClientFromMenu",nameof(Bind));
        Patch(typeof(Lobby),"ShowConnectionErrorPopup",nameof(ErrorPopup));
        Patch(typeof(Lobby),"ShowJoinTransportMenu",nameof(JoinMenu));
        Lobby.StoreTitleScreen(Title);
        Lobby._hostRefusalNotice = "Wrong co-op version";
        Lobby.ShowHostStatusMenu(Title);
        var lines = (List<ConnectionUI.PendingInfo>)typeof(ConnectionUI).GetField("PendingInfos",Any).GetValue(null);
        Check(lines.Any(i => i.Text == Lobby._hostRefusalNotice && i.LobbyStatus && i.Color == 0xFF9090),
            "L11 red refusal participates in status layout");
        Lobby._hostRefusalNotice = null;
        Patch(typeof(Lobby),"ShowClientWaitingMenu");
        foreach (var role in new[]{ NetRole.Host, NetRole.Client })
        {
            errors = starts = 0;
            Lobby.ShowConnectionMenu(Title,role);
            var buttons = (List<ConnectionUI.PendingButton>)typeof(ConnectionUI).GetField("PendingButtons",Any).GetValue(null);
            buttons.Single(b => b.Label == (role == NetRole.Host ? "Host" : "Join")).OnClick();
            Check(starts == 1 && errors == 1 && Lobby.NetRef == null && !Lobby._inHostStatusMenu && !Lobby._inClientWaitingMenu,
                $"L06 failed {role} attempts={starts} popups={errors} hostPage={Lobby._inHostStatusMenu}");
        }
        connecting = true;
        errors = 0;
        Lobby.ShowConnectionMenu(Title,NetRole.Client);
        ((List<ConnectionUI.PendingButton>)typeof(ConnectionUI).GetField("PendingButtons",Any).GetValue(null))
            .Single(b => b.Label == "Join").OnClick();
        Check(errors == 0 && Lobby.NetRef is { IsHost:false, IsAlive:false },"L06 TCP still connecting is not a failed join");
        Lobby._inClientWaitingMenu = true;
        Lobby.NotifyRemoteDisconnected(NetRole.Client);
        MainThreadPump.ProcessMainThreadQueue();
        Check(joins == 1 && Lobby.NetRef == null,$"L06 lost host returns guest to join menu, joins={joins}");
    }

    static void Launch()
    {
        // The blank game objects have no native body, and the exit of a world compares them by pointer.
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Patch(typeof(TitleScreen),"startNewGame",nameof(StartGame));
        Patch(typeof(TwinCells.Story.ManualStoryRuntime),"Barrier",nameof(Story));
        Patch(typeof(TwinCells.Difficulty.CoopDifficultyHooks),"BeginClientRun");
        var node = (NetNode)Session("Start",NetRole.Client);
        Lobby.StoreTitleScreen(Title);
        GameDataSync.ReceiveBossRune("0");
        Lobby.ReceiveGeneratePayload("{\"launchAction\":\"NewGame\",\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}");
        var session = Guid.NewGuid();
        Session("Deliver",session,1,false);
        GameDataSync.ReceiveLevelSeed(node,"PrisonStart|7|77");
        GameDataSync.ReceiveLevelGraph(node,"{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
        starts = native = 0;
        barrier = true;
        throwing = true;
        Lobby.TickMenu(0);
        Lobby.TickMenu(0);
        Check(starts == 1 && native == 1 && !Lobby._autoStartTriggered && Lobby._clientLaunchPhase != Lobby.ClientLaunchPhase.Starting &&
            Lobby._autoStartRetryAt > DateTime.UtcNow, $"L03 thrown start calls={starts} native={native} phase={Lobby._clientLaunchPhase}");
        // Isolate the refusal even if the previous check failed.
        Lobby.ReleaseClientAutoStartClaimLocked();
        Lobby._autoStartRetryAt = DateTime.MinValue;
        throwing = barrier = false;
        // The same refused one-shot launch may own both a client claim and an ended world.
        Patch(typeof(Game),"get_Class",nameof(GameClass));
        Patch(typeof(_Game),"get_ME",nameof(CurrentGame));
        Patch(typeof(dc.Main),"get_user",nameof(EndedUser));
        Patch(typeof(dc.User),"get_mainGame");
        Patch(typeof(MainThreadPump),"EnqueueCriticalMainThreadCoalesced",nameof(ExitQueue));
        endedMain = Blank<dc.Main>();
        storyCalls = 0;
        Lobby.TickMenu(0);
        endedMain = null;
        int attempts = (int)typeof(Lobby).GetField("_clientLaunchFailures",Any).GetValue(null);
        Check(storyCalls == 1 && endedExits == 1 && attempts == 2,
            $"FIX4 + L03 story checks={storyCalls} title requests={endedExits} failed attempts={attempts} (was 1)");
        Check(starts == 2 && native == 1 && !Lobby._autoStartTriggered && Lobby._clientLaunchPhase != Lobby.ClientLaunchPhase.Starting,
            $"L03 story refusal calls={starts} native={native} phase={Lobby._clientLaunchPhase}");
        Lobby._autoStartRetryAt = DateTime.MinValue;
        Lobby.TickMenu(0);
        Lobby.TickMenu(0);
        Check(starts == 3 && native == 1 && !Lobby._autoStartTriggered && Lobby._autoStartRetryAt == DateTime.MaxValue,
            $"L03 three failed attempts stop automatic retries, calls={starts} native={native}");
        barrier = true;
        Session("Deliver",session,2,false);
        Lobby.TickMenu(0);
        Lobby.TickMenu(0);
        Check(starts == 4 && native == 2 && Lobby._autoStartTriggered && Lobby._clientLaunchPhase == Lobby.ClientLaunchPhase.Starting,
            $"L03 next commit accepted exactly once, calls={starts} native={native}");
        // The title can also finish its tween after the auto-start call already returned.
        var close = Method(typeof(Lobby),"OnClientTitleClose").CreateDelegate<dc.pr.Hook_TitleScreen.hook_close>();
        HaxeProxy.Runtime.HlAction callback = null;
        close((_,next) => callback = next,Title,() => throw new IOException("fixture delayed launch"));
        bool escaped = false;
        try { callback(); } catch (IOException) { escaped = true; }
        Check(!escaped && !Lobby._autoStartTriggered && Lobby._clientLaunchPhase != Lobby.ClientLaunchPhase.Starting,
            $"L03 deferred title failure escaped={escaped} phase={Lobby._clientLaunchPhase}");
        Lobby.ResetClientLaunchSessionLocked();
        Session("Deliver",session,3,false);
        transitioning = throwing = true;
        Lobby.TickMenu(0);
        Lobby.TickMenu(0);
        Check(deferred != null && starts == 5 && native == 3 && Lobby._autoStartTriggered &&
            Lobby._clientLaunchPhase == Lobby.ClientLaunchPhase.Starting,
            $"L03 no retry after transition took ownership, calls={starts} native={native}");
        deferred?.Invoke();
        Lobby.ResetClientLaunchSessionLocked();
        Lobby.StopNetworkFromMenu();
    }

    static string announced, committed;
    static bool Mode(bool __3, string __4) { announced = __3 ? __4 : null; return false; }
    static bool Commit() { committed = announced; return false; }

    static void ManualIdentity()
    {
        // SaveRoot and SaveSlot point to this process's temporary slot. No transport is opened.
        Patch(typeof(NetNode),"SendLaunchMode",nameof(Mode));
        Patch(typeof(NetNode),"SendRunLaunchCommit",nameof(Commit));
        Patch(typeof(Lobby),"StartHostRunLaunchBeacon");
        Patch(typeof(TwinCells.Difficulty.CoopDifficultyHooks),"BeginHostRun");
        Patch(typeof(Lobby),"IsConfirmedPauseRestart"); // reads the pause menu of the running game
        if (!MUser.SetCoopId("old-world")) throw new Exception("fixture identity");
        Session("Start",NetRole.Host);
        bool title = false;
        Lobby.Hook_TitleScreen_startNewGame((_,_) => title = true,null,false);
        Check(title && MUser.GetCurrentCoopId() == "old-world" && announced == null,
            "L02 host New proposal neither writes nor advertises a prepared id");
        barrier = false;
        int called = 0;
        Lobby.OnMainLaunchGame((_,_,_,_) => called++,null,Blank<dc.LaunchMode.NewGame>(),null,null);
        bool failed = !Lobby.TryLaunchNewGame(null,false,false);
        Lobby.StopNetworkFromMenu();
        Check(called == 0 && failed && MUser.GetCurrentCoopId() == "old-world",
            "L02 refused New, unavailable fallback and disconnect preserve Continue identity");
        barrier = true;
        Session("Start",NetRole.Host);
        Lobby.RememberPendingLaunch(PendingLaunchAction.NewGame,true,false,true,false);
        Check(MUser.GetCurrentCoopId() == "old-world" && announced == null,
            "L02 custom settings alone do not consume the old id");
        Patch(typeof(Lobby),"SendCustomGameDataToRemote");
        bool confirmed = false;
        Lobby.Hook_TitleScreen_confirmNewGame((_,_) => confirmed = true,null,true);
        Check(confirmed && MUser.GetCurrentCoopId() == "old-world" && announced == null,
            "L02 custom confirmation does not write before the native New");
        string kind = RunLaunchDescriptor.NewGameKind;
        int sequence = Lobby.RegisterHostRunSeed(404,kind,"fixture");
        Lobby.CommitHostRunLaunchFromHook(404,sequence,kind);
        var id = MUser.GetCurrentCoopId();
        Check(Guid.TryParseExact(id,"N",out _) && committed == id,
            "L02 accepted manual New publishes its stored id before RUNCOMMIT");
        Lobby.CommitHostRunLaunchFromHook(404,sequence,kind);
        Check(MUser.GetCurrentCoopId() == id && committed == id, "L02 commit replay reuses one id");
        Lobby.StopNetworkFromMenu();
    }

    static void Watchdog()
    {
        Fields(typeof(Game),"curCine","paused");
        Fields(typeof(dc.GameCinematic),"destroyed");
        Patch(typeof(ModEntry),"IsBossOwnedCinematic",nameof(Yes));
        Patch(typeof(ModEntry),"SuppressRemoteBossDeathCineState",nameof(Suppress));
        Patch(typeof(ModEntry),"RestoreViewportToLocalHero");
        var entry = ModEntry.Instance;
        var tick = Method(typeof(ModEntry),"EnforceBossIntroCineControlUnlock");
        var started = typeof(ModEntry).GetField("_watchedBossIntroCineStartTick",Any);
        void Poll() => tick.Invoke(entry,null);
        // Advance the observation without sleeping.
        // One frame counts for at most a second, so advance second by second.
        void Advance(int seconds = 31)
        {
            for (int i = 0; i < seconds; i++) { started.SetValue(entry,Stopwatch.GetTimestamp() - Stopwatch.Frequency); Poll(); }
        }
        Game.curCine = Blank<dc.GameCinematic>();
        Poll(); Advance(); Poll();
        Check(skips == 0,$"P05 solo skips={skips}");
        Session("Start",NetRole.Client);
        skips = 0;
        Game.curCine = Blank<dc.GameCinematic>();
        Poll(); Advance(19); Poll();
        Game.paused = true;
        Poll(); Advance(); Poll();
        Game.paused = false;
        Poll();
        Check(skips == 0,$"P05 paused and resumed skips={skips}");
        skips = 0;
        Advance(12); Poll();
        Check(skips == 1,$"P05 live co-op timeout after 19+12 active seconds, skips={skips}");
        Game.curCine = null;
        Lobby.StopNetworkFromMenu();
    }

    static void Mobs()
    {
        Fields(typeof(dc.Entity),"destroyed","life","onDieDone","dir");
        Fields(typeof(Collector),"phase");
        Patch(typeof(Sync),"IsMobCulledLocally");
        Patch(typeof(Sync),"TryWakeMobForForcedSimulation");
        Patch(typeof(Sync),"MarkClientBossPresentationLease");
        Patch(typeof(ModEntry),"IsLocalBossIntroCineActive",nameof(Intro));
        // W09 needs a phase driven by snapshots. The Collector now moves by skill.
        Fields(typeof(GardenerBoss),"phase");
        var gardener = Blank<GardenerBoss>();
        intro = true;
        MobCall("ApplyAuthoritativeAffectState",77,gardener,"bp:2");
        Check(gardener.phase == 0,"W09 cinematic owns phase");
        intro = false;
        MobCall("ApplyAuthoritativeAffectState",77,gardener,"bp:2");
        Check(gardener.phase == 2,$"W09 identical keyframe after intro phase={gardener.phase}");
        gardener.phase = 3;
        MobCall("ApplyAuthoritativeAffectState",77,gardener,"bp:2");
        Check(gardener.phase == 3,"W09 applied repeats still deduplicate");

        var boss = Blank<Collector>();
        boss.phase = 1;
        MobCall("ApplyAuthoritativeAffectState",78,boss,"bp:2");
        Check(boss.phase == 1,"W09 Collector keeps the native switch input after intro");
        var applied = (Dictionary<int,string>)typeof(Sync).GetField("clientLastAppliedHostAffectPayloadBySyncId",Any).GetValue(null);
        const string wave = "bb:1.bp:2.bcs:1:1";
        intro = true;
        MobCall("ApplyAuthoritativeAffectState",78,boss,wave);
        Check(applied[78] == "bp:2" && boss.phase == 1,"W09 Collector scene defers the complete wave payload");
        intro = false;
        MobCall("ApplyAuthoritativeAffectState",78,boss,wave);
        Check(applied[78] == wave && boss.phase == 1,"W09 identical wave after the scene leaves placement to execute");

        Patch(typeof(Sync),"IsMobHostileToPlayers",nameof(Yes));
        Patch(typeof(Sync),"TryResolveClientDirectPlayerCombatTarget");
        Patch(typeof(Sync),"TryGetCurrentClientAttackTarget",nameof(Nearby));
        Patch(typeof(Sync),"TrySetMobAttackTargetsExact");
        Patch(typeof(Sync),"RegisterClientNetworkAttackExecuted");
        Patch(typeof(Mob),"contactAttack",nameof(Contact));
        void Attack(int id) => MobCall("ProcessClientContactAttack",Actor,
            Activator.CreateInstance(typeof(Sync).GetNestedType("ClientMobAttackIntent",Any),"contact",false,null,id,1));
        Attack(1);
        Check(contacts == 0,$"W04 unresolved addressed contact, guest contacts={contacts}");
        Check(!(bool)MobCall("TryResolveClientExecuteTargetEntity",Actor,1,null),"W04 unresolved addressed skill has no target");
        contacts = 0;
        Attack(0);
        Check(contacts == 1 && (bool)MobCall("TryResolveClientExecuteTargetEntity",Actor,0,null),
            $"W04 untargeted contact/skill, guest contacts={contacts}");

        Patch(typeof(Collector),"onDie",nameof(Die));
        var completed = (HashSet<Mob>)typeof(Sync).GetField("clientCompletedAuthoritativeBossDeaths",Any).GetValue(null);
        void Force() => MobCall("RunClientAuthoritativeBossDeath",boss,"fixture");
        Force();
        Check(dies == 1 && !completed.Contains(boss),"W12 thrown onDie leaves unfinished boss eligible");
        Force(); Force();
        Check(dies == 2 && completed.Contains(boss),"W12 one retry completes and suppresses further death");

        var node = (NetNode)Session("Start",NetRole.Client);
        Patch(typeof(Sync),"ResolveMobBySyncIdLocked",nameof(Resolve));
        Patch(typeof(Sync),"TryBuildClientDrawUpdate",nameof(Draw));
        Patch(typeof(NetNode),"SendMobDrawBatch",nameof(Sent));
        var queue = (Queue<int>)typeof(Sync).GetField("clientDirtyMobQueue",Any).GetValue(null);
        Sync.ClientHitWireAdmission = _ => opened;
        MobCall("EnqueueClientMobDirtyLocked",77,Enum.Parse(typeof(Sync).GetNestedType("ClientMobDirtyFlags",Any),"Draw, ForceDraw"));
        MobCall("FlushClientDirtyMobQueue",node);
        Check(queue.Count == 1,$"W02 before FINISH pending={queue.Count}");
        opened = true;
        MobCall("FlushClientDirtyMobQueue",node);
        MobCall("FlushClientDirtyMobQueue",node);
        Check(draws == 1 && queue.Count == 0,$"W02 after FINISH draws={draws}");
        Sync.ClientHitWireAdmission = null;
        Lobby.StopNetworkFromMenu();
    }

    static bool Pointer(object __instance, ref IntPtr __result)
    {
        __result = RuntimeHelpers.GetHashCode(__instance);
        return false;
    }

    static void Negotiation()
    {
        var node = (NetNode)Activator.CreateInstance(typeof(NetNode),true);
        TwinCells.Pairs.PairMode.Request();
        var blocked = Method(typeof(NetNode),"PairWorldBlocked");
        var allowed = Method(typeof(NetNode),"PairWriteAllowed");
        foreach (var tag in new[]{"CPCOL1","CCMB1","MOBDRAW"})
        {
            var line = tag + "|HI|1|0123456789abcdef\n";
            bool read = !(bool)blocked.Invoke(node,new object[]{null,line});
            bool write = (bool)allowed.Invoke(node,new object[]{0L,null,line});
            Check(read == (tag == "CPCOL1") && write == read,$"NET-05 closed world {tag} read={read} write={write}");
        }
    }

    public static int Run(string folder)
    {
        root = folder;
        Session("Install");
        foreach (var type in new[]{ typeof(Lobby), typeof(MUser) })
        {
            Patch(type,"GetSaveRootPath",nameof(SaveRoot));
            Patch(type,"ResolveSaveSlotNumber",nameof(SaveSlot));
        }
        foreach (var test in new Action[]{ Save, Menus, Launch, Watchdog, Mobs, ManualIdentity, Negotiation })
        {
            try { test(); }
            catch (Exception ex) { failures++; Console.WriteLine($"ERROR {test.Method.Name} {ex.GetBaseException()}"); }
        }
        Console.WriteLine($"B11 world checks={checks} failures={failures}");
        return failures;
    }
}
