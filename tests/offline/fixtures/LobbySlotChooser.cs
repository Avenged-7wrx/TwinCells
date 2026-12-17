using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.pr;
using SaveChoice = dc.ui.SaveChoice;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using TwinCells.Difficulty;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Kind = DeadCellsMultiplayerMod.LobbySession.MultiplayerSaveMenuKind;

// Drive the shipped menu hooks, queues, launch coordinator and filename hook.
// The title, slot list, file contents, rendering and Steam endpoints are managed doubles.
public static class LobbySlotChooser
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Harmony Hooks = new("TwinCells.Offline.LobbySlotChooser");
    static readonly TitleScreen Title = Blank<TitleScreen>();
    static readonly SaveChoice Choice = Blank<SaveChoice>();
    static readonly Dictionary<string, string> skins = new();
    static int checks, failures, draws, launches, preparations, loads, slot;
    static string root, path, skin, launched;

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static object Session(string method, params object[] args) =>
        typeof(SessionTeardown).GetMethod(method, All).Invoke(null, args);
    static void Patch(Type type, string name, string prefix = nameof(Skip)) =>
        Hooks.Patch(type.GetMethod(name, All), new HarmonyMethod(typeof(LobbySlotChooser), prefix));
    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {detail}");
    }

    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Draw() { draws++; return false; }
    static bool SaveRoot(ref string __result) { __result = root; return false; }
    static bool Current(int? __0, ref int __result) { __result = __0 ?? slot; return false; }
    static bool Select(int __0) { slot = __0; return false; }
    static bool Source(ref int __1, ref bool __result) { __1 = 1; return Yes(ref __result); }
    static bool Target(ref int __1, ref bool __result) { __1 = 2; return Yes(ref __result); }
    static bool Copy(int __0, int __1, ref bool __result)
    {
        skins[Lobby.GetMultiplayerSaveRelativeFilePath(__1)] = skins[Lobby.GetOriginalSaveRelativeFilePath(__0)];
        return Yes(ref __result);
    }
    static bool NativeString(string __0, ref dc.String __result)
    {
        path = __0;
        __result = Blank<dc.String>();
        return false;
    }
    static string FileName()
    {
        path = null;
        Lobby.Hook__Save_fileName(s => { path = Lobby.GetOriginalSaveRelativeFilePath(s); return Blank<dc.String>(); }, null);
        return path;
    }
    static bool LoadSkin(ref dc.User __result)
    {
        loads++;
        skins.TryGetValue(FileName(), out skin);
        __result = Blank<dc.User>();
        return false;
    }
    static void Preparing() => preparations++;
    static bool Launch(MethodBase __originalMethod, object[] __args)
    {
        launches++;
        launched = __originalMethod.Name switch
        {
            "TryLaunchContinue" => "Continue",
            "TryLaunchNewGame" => (bool)__args[1] ? "Custom" : "Normal",
            "customModeMenu" => "Custom",
            _ => throw new InvalidOperationException(__originalMethod.Name)
        };
        return false;
    }

    static bool Accepted(MethodBase __originalMethod, object[] __args, ref bool __result)
    {
        __result = true;
        return Launch(__originalMethod, __args);
    }

    static void Install(string folder)
    {
        root = folder;
        Session("Install");
        foreach (var type in new[] { typeof(Lobby), typeof(MUser) })
        {
            Patch(type, "GetSaveRootPath", nameof(SaveRoot));
            Patch(type, "ResolveSaveSlotNumber", nameof(Current));
        }
        Patch(typeof(TitleScreen), "saveMenu");
        Patch(typeof(TitleScreen), "customModeMenu", nameof(Launch));
        Patch(typeof(ConnectionUI), "NotifyConnectionsChanged");
        Patch(typeof(TwinCells.UI.GameLanguage), "IsRussian");
        Patch(typeof(_ConnectionUI), "TryLoadLocalUserSkinOnce", nameof(LoadSkin));
        Patch(typeof(CoopDifficultyHooks), "BeginClientRun");
        Patch(typeof(CoopDifficultyHooks), "BeginHostRun");
        foreach (var name in new[] { "TryRebuildSaveChoice", "ConfigureMultiplayerSaveChoice",
            "ConfigureOriginalSourceSaveChoice", "EnsureValidSaveChoiceSelection", "TryGetStreamEnabled",
            "ResolveCurrentSaveIsCustom", "StartHostServerOnly", "TrySendContinueLaunchPrerequisites",
            "SendLocalCosmeticsToRemote", "NotifyRunLaunchPhaseForSaveGuard" })
            Patch(typeof(Lobby), name);
        Patch(typeof(Lobby), "MakeHLString", nameof(NativeString));
        Patch(typeof(Lobby), "SetCurrentSaveSlot", nameof(Select));
        Patch(typeof(Lobby), "TryGetSelectedSourceSaveSlot", nameof(Source));
        Patch(typeof(Lobby), "TryResolveImportTargetSlot", nameof(Target));
        Patch(typeof(Lobby), "CopyOriginalSaveIntoMultiplayerSlot", nameof(Copy));
        Patch(typeof(Lobby), "HasLocalContinueSaveState", nameof(Yes));
        Patch(typeof(Lobby), "TryWriteLocalCustomGameDataJson", nameof(Yes));
        Patch(typeof(Lobby), "EnsureCustomModeScreenUser", nameof(Yes));
        Patch(typeof(Lobby), "PrepareHostDifficultyLaunch", nameof(Preparing));
        Patch(typeof(Lobby), "TryLaunchContinue", nameof(Accepted));
        Patch(typeof(Lobby), "TryLaunchNewGame", nameof(Accepted));
        Patch(typeof(Lobby), "ShowHostStatusMenu", nameof(Draw));
        Patch(typeof(Lobby), "ShowClientWaitingMenu", nameof(Draw));
        typeof(Lobby).GetField("_hostDifficultyLoaded", All).SetValue(null, true);
        CoopDifficultyHooks.Session.TrySelect(CoopDifficulty.Normal, 0);
    }

    static NetNode Start(NetRole role)
    {
        if (Lobby.NetRef != null) Lobby.StopNetworkFromMenu();
        Lobby.ResetOriginalMainMenuUiState();
        slot = 2;
        if (!MUser.SetCoopId("world")) throw new Exception("fixture slot");
        var node = (NetNode)Session("Start", role);
        Lobby.StoreTitleScreen(Title);
        Lobby._menuSelection = role;
        Lobby._inHostStatusMenu = role == NetRole.Host;
        Lobby._inClientWaitingMenu = role == NetRole.Client;
        Lobby.SetLocalReady(true, false, false);
        MainThreadPump.ProcessMainThreadQueue();
        draws = launches = preparations = 0;
        return node;
    }

    static void Open(bool copy)
    {
        Lobby.OpenMultiplayerSlotMenu(Title);
        if (copy) Lobby.Hook_SaveChoice_onCopy(null, Choice);
        if (Lobby._multiplayerSaveMenuKind != (copy ? Kind.OriginalSourceSelection : Kind.MultiplayerSlots))
            throw new Exception("chooser not opened");
    }

    static void Leave() => Lobby.Hook_TitleScreen_onLeavingSaveMenu(_ => { }, Title);

    static void Refresh(NetRole role, bool copy, bool queuedFirst)
    {
        var node = Start(role);
        var peer = role == NetRole.Host ? 2 : 1;
        if (!queuedFirst) Open(copy);
        node.HandleLine($"READY|{peer}|1", peer, out _);
        var due = DateTime.UtcNow.AddSeconds(-11);
        Lobby._lastRoomStatusAutoRefresh = due;
        Lobby.RefreshRoomStatusMenuIfVisible();
        if (queuedFirst) Open(copy);
        MainThreadPump.ProcessMainThreadQueue();
        var label = $"L04 {role} copy={copy} queuedFirst={queuedFirst}";
        bool scheduled = Lobby._lastRoomStatusAutoRefresh != due;
        Check(draws == 0 && Lobby._localReady && scheduled == queuedFirst,
            $"{label} READY + periodic scheduled={scheduled} draws={draws}");
        if (role == NetRole.Host)
        {
            draws = 0;
            Lobby.NotifyProtocolMismatch("fixture", 108, "fixture", BuildInfo.NetworkProtocolVersion, role);
            MainThreadPump.ProcessMainThreadQueue();
            Check(draws == 0 && !string.IsNullOrEmpty(Lobby._hostRefusalNotice), $"{label} retained refusal draws={draws}");
        }
        draws = 0;
        if (role == NetRole.Host) Lobby.NotifyRemoteDisconnected(role);
        else Lobby.NotifyClientConnectAttempt(2);
        Lobby.NotifyRemoteConnected(role);
        int direct = draws;
        MainThreadPump.ProcessMainThreadQueue();
        Check(draws == 0, $"{label} reconnect direct={direct} total={draws}");
        if (copy) Lobby.Hook_SaveChoice_onCancel(null, Choice);
        draws = 0;
        Lobby.ReceiveRemoteReady(peer, false);
        MainThreadPump.ProcessMainThreadQueue();
        Check(draws == 0 && Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots, $"{label} still modal draws={draws}");
        draws = 0;
        Leave();
        Check(draws == 1 && Lobby._multiplayerSaveMenuKind == Kind.None, $"{label} leave restores lobby draws={draws}");
        MainThreadPump.ProcessMainThreadQueue();
        Lobby._lastRoomStatusAutoRefresh = due;
        Lobby.RefreshRoomStatusMenuIfVisible();
        MainThreadPump.ProcessMainThreadQueue();
        Check(draws == 3, $"{label} queued and periodic resume draws={draws - 1}");
    }

    static void Host(bool copy, bool chooserFirst, string mode, Action<TitleScreen> click)
    {
        var node = Start(NetRole.Host);
        // Offer the action before the guest acknowledges it. Reuse the real warmup peer.
        var action = mode == "Continue" ? PendingLaunchAction.LoadSave : PendingLaunchAction.NewGame;
        typeof(Lobby).GetMethod("PrepareHostDifficultyLaunch", All).Invoke(null, new object[] { action, mode == "Custom", false });
        var peers = (Dictionary<int, NetNode.SteamClientConnection>)typeof(NetNode).GetField("_steamClients", All).GetValue(node);
        peers[2].TryCompleteHandshake();
        node.HandleLine("COOPID|2|world|1", 2, out _);
        if (chooserFirst) Open(copy);
        node.HandleLine(CoopDifficultyRules.EncodeAck(CoopDifficultyHooks.Session.Revision), 2, out _);
        node.HandleLine("READY|2|1", 2, out _);
        if (!chooserFirst) Open(copy);
        MainThreadPump.ProcessMainThreadQueue();
        if (!Lobby.AllPlayersReady()) throw new Exception("host launch control not ready");
        preparations = 0;
        click(Title);
        var label = $"L04 host {mode} copy={copy} chooserFirst={chooserFirst}";
        Check(preparations == 0 && launches == 0, $"{label} preparations={preparations} launches={launches}");
        Leave();
        preparations = launches = 0;
        click(Title);
        Check(preparations == 1 && launches == 1 && launched == mode,
            $"{label} after close preparations={preparations} launches={launches} action={launched}");
    }

    static void Guest(string mode, bool copy, bool chooserFirst, bool lateData, bool mismatch = false,
        bool latePair = false)
    {
        var node = Start(NetRole.Client);
        bool resume = mode == "Continue", custom = mode == "Custom";
        var id = Guid.NewGuid();
        var desc = new RunLaunchDescriptor(id, 1, 1, BuildInfo.NetworkProtocolVersion, 404,
            resume ? RunLaunchDescriptor.ContinueKind : RunLaunchDescriptor.NewGameKind, "PrisonStart", null,
            0, 0, false, 0, 0, 0, 0, 0, "", "", 0, "PrisonStart", 2, 0);
        void Data()
        {
            node.HandleLine("BOSSRUNE|0", 1, out _);
            node.HandleLine("GEN|{\"launchAction\":\"" + (resume ? "LoadSave" : "NewGame") +
                "\",\"launchCustom\":" + (custom ? "true" : "false") +
                ",\"coopId\":\"world\",\"hostHasContinueSave\":true,\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}", 1, out _);
            if (custom) node.HandleLine("CGDATA|e30=", 1, out _);
            if (!resume && !latePair)
            {
                GameDataSync.ReceiveLevelSeed(node, "PrisonStart|7|77");
                GameDataSync.ReceiveLevelGraph(node, "{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
            }
        }
        if (chooserFirst) Open(copy);
        if (!lateData) Data();
        node.HandleLine(RunLaunchWireCodec.BuildCommitLine(desc).TrimEnd(), 1, out _);
        node.HandleLine(RunLaunchWireCodec.BuildExecuteLine(new(id, 1, 1)).TrimEnd(), 1, out _);
        if (lateData) Data();
        Session("Drain");
        if (latePair) Lobby._clientLevelGraphWaitStartedTicks = Environment.TickCount64 - 6000;
        if (!chooserFirst) Open(copy);
        MainThreadPump.ProcessMainThreadQueue();
        var label = $"L04 guest {mode} copy={copy} chooserFirst={chooserFirst} lateData={lateData} mismatch={mismatch}" +
            (latePair ? " pair after grace" : "");
        Lobby.TickMenu(0);
        Lobby.TickMenu(0);
        Check(launches == 0 && Lobby._clientLaunchPhase == Lobby.ClientLaunchPhase.Armed && !Lobby._autoStartTriggered,
            $"{label} open launches={launches} phase={Lobby._clientLaunchPhase}");
        if (copy && chooserFirst)
        {
            Lobby.Hook_SaveChoice_onCancel(null, Choice);
            Lobby.TickMenu(0);
            Check(launches == 0 && Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots,
                $"{label} back from Copy launches={launches}");
        }
        if (mismatch)
        {
            slot = 1;
            if (!MUser.SetCoopId("other-world")) throw new Exception("fixture changed world");
        }
        int before = launches;
        // A dispose without the title callback must also release the hold.
        if (copy && !chooserFirst) Lobby.Hook_SaveChoice_onDispose(_ => { }, Choice);
        else Leave();
        if (latePair)
        {
            Lobby.TickMenu(0);
            GameDataSync.ReceiveLevelSeed(node, "PrisonStart|7|77");
            Lobby.TickMenu(0);
            Check(Lobby._clientLevelGraphWaitExpired && launches == 0 && !Lobby._autoStartTriggered &&
                Lobby._clientLaunchPhase == Lobby.ClientLaunchPhase.Armed, $"{label} seed only launches={launches}");
            GameDataSync.ReceiveLevelGraph(node, "{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
        }
        Lobby.TickMenu(0);
        int firstTick = launches - before;
        Lobby.TickMenu(0);
        Check(mismatch ? launches == 0 && !Lobby._autoStartTriggered :
            firstTick == 1 && launches == 1 && launched == mode && Lobby._autoStartTriggered,
            $"{label} firstTick={firstTick} total={launches} phase={Lobby._clientLaunchPhase}");
    }

    static void Reconnect()
    {
        var old = Start(NetRole.Client);
        Open(true);
        old.HandleLine("GEN|{\"launchAction\":\"NewGame\",\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}", 1, out _);
        old.HandleLine("BOSSRUNE|0", 1, out _);
        Session("Deliver", Guid.NewGuid(), 1, false);
        GameDataSync.ReceiveLevelSeed(old, "PrisonStart|7|77");
        GameDataSync.ReceiveLevelGraph(old, "{\"LevelId\":\"PrisonStart\",\"Seq\":7,\"Nodes\":[{\"Uid\":\"root\"}]}");
        if (!Lobby._pendingAutoStart) throw new Exception("missing pre-disconnect launch");
        Lobby.NotifyRemoteDisconnected(NetRole.Client);
        Lobby.Hook_SaveChoice_onDispose(_ => { }, Choice);
        var next = Start(NetRole.Client);
        Lobby.TickMenu(0);
        Check(old != next && launches == 0 && !Lobby._pendingAutoStart && !Lobby._autoStartTriggered &&
            FileName() == "MSave/user_2.dat", $"L04 reconnect stale launches={launches} file={path}");
    }

    static void Dispose(NetRole role, bool exceptional)
    {
        Start(role);
        Open(true);
        var source = FileName();
        try { Lobby.Hook_SaveChoice_onDispose(_ => { if (exceptional) throw new IOException(); }, Choice); }
        catch (IOException) when (exceptional) { }
        var restored = FileName();
        Check(source == "user_2.dat" && restored == "MSave/user_2.dat" && Lobby._multiplayerSaveMenuKind == Kind.None &&
            Lobby._multiplayerSaveImportTargetSlot == null,
            $"L04 {role} dispose throw={exceptional} kind={Lobby._multiplayerSaveMenuKind} file={source}->{restored}");
        Leave();
    }

    static void Import(NetRole role, bool originalTargetExists)
    {
        Start(role);
        slot = 0;
        skins.Clear();
        skins["user_1.dat"] = "imported";
        skins["MSave/user_2.dat"] = "previous";
        if (originalTargetExists) skins["user_2.dat"] = "unrelated";
        Open(true);
        loads = 0;
        Lobby.Hook_SaveChoice_onValidate(null, Choice);
        Check(loads == 1 && skin == "imported" && path == "MSave/user_2.dat" && slot == 2 &&
            Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots && Lobby._multiplayerSaveImportTargetSlot == null,
            $"L05 {role} originalTarget={originalTargetExists} loads={loads} file={path} skin={skin ?? "absent"}");
        Leave();
    }

    static readonly ManualResetEventSlim resolving = new(), complete = new();
    static int polls, joins;
    static bool Friends(ref List<SteamConnect.FriendLobbyInfo> __result)
    {
        __result = new() { new() { LobbyId = (ulong)++polls, PersonaName = "friend" } };
        return false;
    }
    static bool Resolve(ulong __0, ref SteamConnect.JoinLobbyResult __1, ref bool __result)
    {
        resolving.Set();
        if (!complete.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        __1 = new() { Success = true, LobbyId = __0, HostSteamId = 303 };
        return Yes(ref __result);
    }
    static bool Connect() { joins++; return false; }
    static void Poll()
    {
        Lobby._nextSteamFriendLobbyRefreshTicks = 0;
        MainThreadPump.ProcessMainThreadQueue();
    }

    static void Overlay()
    {
        Lobby.StopNetworkFromMenu();
        Lobby.ResetOriginalMainMenuUiState();
        Patch(typeof(SteamConnect), "GetJoinableFriendLobbies", nameof(Friends));
        Patch(typeof(SteamConnect), "TryOpenFriendsOverlay", nameof(Yes));
        Patch(typeof(SteamConnect), "TryResolveJoinEndpointFromLobbyId", nameof(Resolve));
        Patch(typeof(Lobby), "PrepareSteamJoinConnectionUiOnly");
        Patch(typeof(Lobby), "ApplySteamPersonaUsername");
        Patch(typeof(Lobby), "StartNetwork", nameof(Connect));
        Patch(typeof(Lobby), "ShowJoinTransportMenu", nameof(Draw));
        Lobby._steamFriendJoinPageActive = true;
        Lobby.OpenSteamFriendsJoinOverlay(Title);
        Poll();
        Check(polls == 1 && Lobby._steamFriendJoinPageActive, $"L09 overlay dismissed polls={polls}");
        Lobby._titleScreenRef = null;
        Lobby.HandleSteamOverlayJoinRequest(101);
        Poll();
        Check(!Lobby._steamFriendJoinPageActive && Lobby._pendingOverlayJoinLobbyId == 101 && polls == 1, $"L09 deferred polls={polls}");
        Lobby.StoreTitleScreen(Title);
        Lobby._steamFriendJoinPageActive = true;
        Lobby.ProcessPendingOverlayJoinRequest(Title);
        if (!resolving.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("no overlay resolver");
        draws = 0;
        Poll();
        Check(!Lobby._steamFriendJoinPageActive && draws == 0, $"L09 resolving polls={polls} redraws={draws}");
        complete.Set();
        if (!SpinWait.SpinUntil(() => { MainThreadPump.ProcessMainThreadQueue(); return joins == 1; }, 5000))
            throw new TimeoutException("no overlay result");
        draws = 0;
        Poll();
        Check(!Lobby._steamFriendJoinPageActive && draws == 0 && polls == 1, $"L09 joined polls={polls} redraws={draws}");
        draws = 0;
        Lobby._steamFriendJoinPageActive = true;
        Poll();
        Check(draws == 1, $"L09 explicit return redraws={draws}");
    }

    public static void Run(string folder)
    {
        Install(folder);
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        foreach (bool first in new[] { false, true })
        {
            Refresh(role, false, first);
            Refresh(role, true, first);
            Dispose(role, first);
            Import(role, first);
        }
        foreach (bool copy in new[] { false, true })
        foreach (bool first in new[] { false, true })
        {
            Host(copy, first, "Normal", Lobby.StartHostRunNormalMode);
            Host(copy, first, "Custom", Lobby.OpenHostCustomMode);
            Host(copy, first, "Continue", Lobby.ContinueHostRun);
        }
        Reconnect();
        foreach (var mode in new[] { "Normal", "Custom", "Continue" })
        foreach (bool copy in new[] { false, true })
        foreach (bool first in new[] { false, true })
        foreach (bool late in new[] { false, true })
            Guest(mode, copy, first, late);
        Guest("Continue", true, true, true, mismatch: true);
        Guest("Normal", false, false, false, latePair: true);
        Guest("Custom", true, true, true, latePair: true);
        Overlay();
        Console.WriteLine($"LobbySlotChooser checks={checks} failed={failures}");
        if (failures != 0) throw new Exception("lobby slot regressions");
    }
}
