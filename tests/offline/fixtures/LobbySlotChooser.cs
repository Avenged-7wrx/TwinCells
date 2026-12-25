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
        words.Add(__result, __0);
        return false;
    }
    static readonly ConditionalWeakTable<dc.String, string> words = new();
    static string Words(dc.String s) => s != null && words.TryGetValue(s, out var text) ? text : null;

    // The game's question box. Its buttons are the two closures.
    static string question, yesLabel;
    static HaxeProxy.Runtime.HlAction yes, no;
    static bool Asked(dc.String __1, HaxeProxy.Runtime.HlAction __2, HaxeProxy.Runtime.HlAction __3, dc.String __4)
    {
        (question, yes, no, yesLabel) = (Words(__1), __2, __3, Words(__4));
        return false;
    }
    static bool owns = true;
    static string lang = "en";
    static bool Russian(ref bool __result) { __result = lang == "ru"; return false; }
    static bool Lang(ref string __result) { __result = lang; return false; }
    static bool Owns(ref bool __result) { __result = owns; return false; }
    static bool Controls(ref dc.tool.ControllerAccess __result) { __result = Blank<dc.tool.ControllerAccess>(); return false; }
    static bool HasSave(int __0, ref bool __result) { __result = skins.ContainsKey(Lobby.GetMultiplayerSaveRelativeFilePath(__0)); return false; }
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
        Patch(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(Russian));
        Patch(typeof(LobbyText), "get_Lang", nameof(Lang));
        Hooks.Patch(typeof(dc.ui.Confirmation).GetConstructors()[0], new HarmonyMethod(typeof(LobbySlotChooser), nameof(Asked)));
        Hooks.Patch(typeof(SaveChoice).GetMethod("get_controller", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Controls)));
        // The base build does not have these two.
        if (typeof(Lobby).GetMethod("MultiplayerSlotHasSave", All) != null) Patch(typeof(Lobby), "MultiplayerSlotHasSave", nameof(HasSave));
        if (typeof(Lobby).Assembly.GetType("TwinCells.UI.CoopMenuInput") is { } menu) Patch(menu, "Owns", nameof(Owns));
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
        Patch(typeof(Lobby), "ShowJoinTransportMenu", nameof(Draw));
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

    static void Host(bool copy, bool chooserFirst, string mode, Action<TitleScreen> click, bool alone = false)
    {
        var node = Start(NetRole.Host);
        // Offer the action before the guest acknowledges it. Reuse the real warmup peer.
        var action = mode == "Continue" ? PendingLaunchAction.LoadSave : PendingLaunchAction.NewGame;
        typeof(Lobby).GetMethod("PrepareHostDifficultyLaunch", All).Invoke(null, new object[] { action, mode == "Custom", false });
        var peers = (Dictionary<int, NetNode.SteamClientConnection>)typeof(NetNode).GetField("_steamClients", All).GetValue(node);
        if (alone) peers.Clear();
        else
        {
            peers[2].TryCompleteHandshake();
            node.HandleLine("COOPID|2|world|1", 2, out _);
        }
        if (chooserFirst) Open(copy);
        if (!alone)
        {
            node.HandleLine(CoopDifficultyRules.EncodeAck(CoopDifficultyHooks.Session.Revision), 2, out _);
            node.HandleLine("READY|2|1", 2, out _);
        }
        if (!chooserFirst) Open(copy);
        MainThreadPump.ProcessMainThreadQueue();
        if (!Lobby.AllPlayersReady()) throw new Exception("host launch control not ready");
        preparations = 0;
        click(Title);
        // Two players cannot continue a manual slot, even with one co-op id on both PCs.
        bool starts = mode != "Continue" || alone;
        var label = $"L04 host {mode} copy={copy} chooserFirst={chooserFirst}" + (alone ? " alone" : "");
        Check(preparations == 0 && launches == 0, $"{label} preparations={preparations} launches={launches}");
        Leave();
        preparations = launches = 0;
        click(Title);
        Check(preparations == 1 && (starts ? launches == 1 && launched == mode : launches == 0),
            $"{label} after close preparations={preparations} launches={launches} action={launched}");
    }

    // The host plays a slot save alone. The guest leaves at once, also from the save chooser, and never
    // loads its own file. The reason waits until the chooser is closed.
    static void GuestOfSoloContinue(bool copy, bool chooserFirst, bool lateData)
    {
        var node = Start(NetRole.Client);
        var id = Guid.NewGuid();
        var desc = new RunLaunchDescriptor(id, 1, 1, BuildInfo.NetworkProtocolVersion, 404, RunLaunchDescriptor.ContinueKind,
            "PrisonStart", null, 0, 0, false, 0, 0, 0, 0, 0, "", "", 0, "PrisonStart", 2, 0);
        var notice = typeof(Lobby).GetField("_pendingRefusal", All);
        void Offer() => node.HandleLine("GEN|{\"launchAction\":\"LoadSave\",\"coopId\":\"world\",\"hostHasContinueSave\":true," +
            "\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}", 1, out _);
        if (chooserFirst) Open(copy);
        node.HandleLine("BOSSRUNE|0", 1, out _);
        if (!lateData) Offer();
        Lobby.TickMenu(0);
        var label = $"A1 guest of a solo Continue copy={copy} chooserFirst={chooserFirst} lateData={lateData}";
        Check(Lobby.NetRef == node && notice.GetValue(null) == null, label + " stays in a lobby without a committed run");
        node.HandleLine(RunLaunchWireCodec.BuildCommitLine(desc).TrimEnd(), 1, out _);
        if (lateData) Offer();
        Session("Drain");
        if (!chooserFirst) Open(copy);
        draws = 0;
        Lobby.TickMenu(0);
        MainThreadPump.ProcessMainThreadQueue();
        Check(Lobby.NetRef == null && !node.IsAlive && launches == 0 && draws == 0 && notice.GetValue(null) != null &&
            !Lobby.ClosingClientWorld, $"{label} left before RUNEXEC launches={launches} draws={draws}");
        Leave();
        Check(draws == 1 && launches == 0 && notice.GetValue(null) != null, $"{label} chooser closed to the join menu draws={draws}");
        Lobby.StopNetworkFromMenu();
    }

    static void Guest(string mode, bool copy, bool chooserFirst, bool lateData, bool latePair = false)
    {
        var node = Start(NetRole.Client);
        bool custom = mode == "Custom";
        var id = Guid.NewGuid();
        var desc = new RunLaunchDescriptor(id, 1, 1, BuildInfo.NetworkProtocolVersion, 404,
            RunLaunchDescriptor.NewGameKind, "PrisonStart", null,
            0, 0, false, 0, 0, 0, 0, 0, "", "", 0, "PrisonStart", 2, 0);
        void Data()
        {
            node.HandleLine("BOSSRUNE|0", 1, out _);
            node.HandleLine("GEN|{\"launchAction\":\"NewGame\",\"launchCustom\":" + (custom ? "true" : "false") +
                ",\"coopId\":\"world\",\"hostHasContinueSave\":true,\"levelDesc\":{\"LevelId\":\"PrisonStart\"}}", 1, out _);
            if (custom) node.HandleLine("CGDATA|e30=", 1, out _);
            if (!latePair)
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
        var label = $"L04 guest {mode} copy={copy} chooserFirst={chooserFirst} lateData={lateData}" +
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
        Check(firstTick == 1 && launches == 1 && launched == mode && Lobby._autoStartTriggered,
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
        yes = null;
        Lobby.Hook_SaveChoice_onValidate(null, Choice);
        yes?.Invoke();
        Check(loads == 1 && skin == "imported" && path == "MSave/user_2.dat" && slot == 2 &&
            Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots && Lobby._multiplayerSaveImportTargetSlot == null,
            $"L05 {role} originalTarget={originalTargetExists} loads={loads} file={path} skin={skin ?? "absent"}");
        Leave();
    }

    static readonly Dictionary<string, string> buttons = new();
    static bool occupied;
    static bool Window(ref dc.ui.SaveWindow __1, ref bool __result) { __1 = Blank<dc.ui.SaveWindow>(); return Yes(ref __result); }
    static bool Info(MethodBase __originalMethod, ref object __result)
    {
        __result = RuntimeHelpers.GetUninitializedObject(((MethodInfo)__originalMethod).ReturnType);
        return false;
    }
    static bool Occupied(ref bool __result) { __result = occupied; return false; }

    // C49. Importing over a co-op save asks first, says what is lost and keeps a copy.
    static void Replace()
    {
        const string target = "MSave/user_2.dat";
        void Begin(bool occupied)
        {
            Start(NetRole.Host);
            skins.Clear();
            skins["user_1.dat"] = "imported";
            if (occupied) skins[target] = "previous";
            Open(true);
            (question, yes, no, yesLabel) = (null, null, null, null);
            Lobby.Hook_SaveChoice_onValidate(null, Choice);
        }
        // The older texts of this chooser are packaged in the first four. Every other language gets the English text.
        foreach (var (code, coop, solo, lost, replace, button) in new[]
        {
            ("en", "Co-op slot 3", "Solo slot 2", "the unlocks and the run", "Replace", "Replace"),
            ("ru", "кооператива 3", "Одиночный слот 2", "открытия и забег", "Заменить", "Заменить"),
            ("zh", "合作槽位 3", "单人槽位 2", "解锁内容和进行中的游戏", "替换", "替换"),
            ("es", "ranura cooperativa 3", "ranura individual 2", "los desbloqueos y la partida", "Reemplazar", "Reemplazar"),
            ("de", "Co-op slot 3", "Solo slot 2", "the unlocks and the run", "Replace", "Replace")
        })
        {
            lang = code;
            Begin(true);
            Check(question != null && skins[target] == "previous", $"C49 occupied slot asks before it is replaced {code} question={question != null} slot={skins[target]}");
            var all = question ?? "";
            Check(all.Contains(coop) && all.Contains(solo) && all.Contains(lost) && all.Contains("MSave/backup") && yesLabel == replace,
                $"C49 the question names both slots, what is lost and the copy {code}: {all.Replace("\n", " ")} [{yesLabel}]");
            no?.Invoke();
            Check(skins[target] == "previous" && Lobby._multiplayerSaveMenuKind == Kind.OriginalSourceSelection, $"C49 No keeps the slot and the list {code}");
            yes?.Invoke();
            Check(question != null && skins[target] == "imported" && Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots, $"C49 Yes imports {code}");
            Leave();
            buttons[code] = button;
        }
        lang = "en";
        Begin(false);
        Check(question == null && skins[target] == "imported", "C49 a free slot is filled without a question");
        Leave();
        Begin(true);
        Leave();
        yes?.Invoke();
        Check(skins[target] == "previous", "C49 Yes after the list has closed changes nothing");
        // The button says which of the two it does.
        var label = typeof(Lobby).GetMethod("ImportLabelText", All);
        Patch(typeof(Lobby), "TryGetSelectedSaveWindow", nameof(Window));
        Hooks.Patch(typeof(dc.ui.SaveWindow).GetMethod("get_si", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Info)));
        Hooks.Patch(typeof(dc.ui.SaveWindow).GetProperty("si", All).PropertyType.GetMethod("get_exists", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Occupied)));
        foreach (var code in buttons.Keys)
        foreach (bool full in new[] { false, true })
        {
            (lang, occupied) = (code, full);
            var shown = label?.Invoke(null, new object[] { Choice }) as string ?? "";
            Check(shown == (full ? buttons[code] : "Copy your save in that slot"), $"C49 button of a {(full ? "full" : "free")} slot {code}: {shown}");
        }
        lang = "en";
        // X while the game asks about deleting: its Yes would then delete the solo save under the cursor.
        Start(NetRole.Host);
        Open(false);
        owns = false;
        Lobby.Hook_SaveChoice_onCopy(null, Choice);
        Check(Lobby._multiplayerSaveMenuKind == Kind.MultiplayerSlots, "C49 the copy button waits while a question is open");
        owns = true;
        Lobby.Hook_SaveChoice_onCopy(null, Choice);
        Check(Lobby._multiplayerSaveMenuKind == Kind.OriginalSourceSelection, "C49 and works afterwards");
        Leave();
    }

    static string importLabel;
    static bool Caption(ref dc.ui.Text __result) { __result = Blank<dc.ui.Text>(); return false; }
    static bool Said(dc.String __0) { importLabel = Words(__0); return false; }
    static bool Selected(ref int __result) { __result = 2; return false; }

    // The delete button only opens the game's question. The co-op id goes when the file goes.
    static void Delete()
    {
        Start(NetRole.Host);
        Open(false);
        Patch(typeof(Lobby), "TryGetSelectedSaveSlot", nameof(Target));
        Lobby.Hook_SaveChoice_onDelete(_ => { }, Choice);
        Check(MUser.GetCoopIdForSlot(2) == "world", "Delete, then No: the slot keeps its co-op id");
        // The label of the copy button, refreshed by the chooser's own update.
        foreach (var name in new[] { "EnsureCurrentSaveChoiceTitle", "IsActionPressed", "IsLiteralXPressed" }) Patch(typeof(Lobby), name);
        Hooks.Patch(typeof(SaveChoice).GetMethod("get_curSaveId", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Selected)));
        Hooks.Patch(typeof(dc.ui.Process).GetMethod("get_fControlLabel", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Skip)));
        Hooks.Patch(typeof(dc.ui.ControlLabel).GetMethod("get_tfLabel", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Caption)));
        Hooks.Patch(typeof(dc.ui.ControlLabel).GetMethod("reflow", All), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Skip)));
        Hooks.Patch(typeof(dc.ui.Text).GetMethod("set_text", All, null, new[] { typeof(dc.String) }, null), new HarmonyMethod(typeof(LobbySlotChooser), nameof(Said)));
        Lobby._multiplayerSaveImportControlLabel = Blank<dc.ui.ControlLabel>();
        occupied = true;
        Lobby.Hook_SaveChoice_update(_ => { }, Choice);
        Check(importLabel == "Replace", $"Delete: the copy button of the full slot: {importLabel}");
        int deleted = 0;
        typeof(Lobby).GetMethod("HookStoryDelete", All).Invoke(null, new object[] { (dc.tool.Hook__Save.orig_delete)(_ => deleted++), 2 });
        Check(deleted == 1 && MUser.GetCoopIdForSlot(2) == null, $"Delete, then Yes: file and co-op id are gone files={deleted}");
        // The game redraws the list and keeps the same slot selected.
        occupied = false;
        Lobby.Hook_SaveChoice_update(_ => { }, Choice);
        Check(importLabel == "Copy your save in that slot", $"Delete, then Yes: the copy button no longer speaks of a save to replace: {importLabel}");
        Leave();
    }

    static readonly dc.tool._File Files = Blank<dc.tool._File>();
    static readonly Dictionary<string, dc.haxe.io.Bytes> disk = new();
    static readonly Dictionary<object, byte[]> content = new(ReferenceEqualityComparer.Instance);
    static bool FileClass(ref dc.tool._File __result) { __result = Files; return false; }
    static bool Exists(ref HaxeProxy.Runtime.HlFunc<bool, dc.String> __result) { __result = s => disk.ContainsKey(Words(s)); return false; }
    static bool Read(ref HaxeProxy.Runtime.HlFunc<dc.haxe.io.Bytes, dc.String> __result) { __result = s => disk.GetValueOrDefault(Words(s)); return false; }
    static bool full, story;
    static bool Written(ref HaxeProxy.Runtime.HlAction<dc.String, dc.haxe.io.Bytes> __result)
    {
        __result = (s, b) => { if (full) throw new IOException("disk full"); disk[Words(s)] = b; };
        return false;
    }
    // As ManualStorySlot.ReplaceProfile: it throws after its journal has the new save, and finishes at the next access.
    static bool Journal(ref bool __result) { if (full && story) throw new IOException("live file is held"); __result = false; return false; }
    static bool Managed(object __0, ref byte[] __result) { __result = content[__0]; return false; }
    static dc.haxe.io.Bytes Bytes(params byte[] data) { var b = Blank<dc.haxe.io.Bytes>(); content[b] = data; return b; }

    static void Backup()
    {
        const string target = "MSave/user_2.dat";
        Start(NetRole.Host);
        Patch(typeof(dc.tool.File), "get_Class", nameof(FileClass));
        Patch(typeof(dc.tool._File), "get_exists", nameof(Exists));
        Patch(typeof(dc.tool._File), "get_getBytes", nameof(Read));
        Patch(typeof(dc.tool._File), "get_saveBytes", nameof(Written));
        Patch(typeof(TwinCells.Story.V35StoryUsers), "Copy", nameof(Managed));
        Patch(typeof(TwinCells.Story.ManualStoryRuntime), "Replaced", nameof(Journal));
        // Last: the restored method is compiled at once and would keep an unpatched getter inside it.
        Hooks.Unpatch(typeof(Lobby).GetMethod("CopyOriginalSaveIntoMultiplayerSlot", All), HarmonyPatchType.Prefix, Hooks.Id);
        var folder = Path.Combine(root, "MSave", "backup");
        string[] Kept(string kind) => Directory.Exists(folder) ? Directory.GetFiles(folder, "user_2.*" + kind) : Array.Empty<string>();
        bool Import() => (bool)typeof(Lobby).GetMethod("CopyOriginalSaveIntoMultiplayerSlot", All).Invoke(null, new object[] { 1, 2 });

        var solo = disk["user_1.dat"] = Bytes(1, 2, 3);
        Check(Import() && disk[target] == solo && Kept(".dat").Length == 0, "C49 import into a free slot leaves no copy");
        MUser.SetCoopId("world");
        disk[target] = Bytes(7, 8, 9);
        Check(Import() && disk[target] == solo && MUser.GetCoopIdForSlot(2) == null, "C49 import replaces the slot");
        var copies = Kept(".dat");
        Check(copies.Length == 1 && File.ReadAllBytes(copies[0]).AsSpan().SequenceEqual(new byte[] { 7, 8, 9 }) &&
            Kept(".coop.json").Length == 1 && File.ReadAllText(Kept(".coop.json")[0]).Contains("world"),
            $"C49 the old save and its co-op id are kept ({copies.Length} files)");
        // No copy, no import.
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        File.WriteAllText(folder, "not a folder");
        var old = disk[target] = Bytes(4, 5, 6);
        MUser.SetCoopId("world");
        Check(!Import() && disk[target] == old && MUser.GetCoopIdForSlot(2) == "world", "C49 a failed copy stops the import");
        // The message after a failure. Only a failure before the write leaves the slot as it was.
        string Failed()
        {
            Open(true);
            Lobby.Hook_SaveChoice_onValidate(null, Choice);
            question = null;
            yes?.Invoke();
            var shown = question ?? "";
            Leave();
            return shown;
        }
        skins[target] = "previous";
        var text = Failed();
        Check(text.Contains("slot is unchanged"), $"C49 no copy, no import: {text}");
        File.Delete(folder);
        foreach (var journaled in new[] { true, false })
        {
            (full, story) = (true, journaled);
            foreach (var code in new[] { "en", "ru", "zh", "es" })
            {
                lang = code;
                text = Failed();
                Check(text.Contains("MSave/backup") && text.Contains('3') && !text.Contains("unchanged") && !text.Contains("не изменён"),
                    $"C49 write failed after the copy, {(story ? "story slot" : "plain slot")} {code}: {text.Replace("\n", " ")}");
            }
            lang = "en";
            disk.Remove(target);
            text = Failed();
            Check(text.Contains("did not finish") && !text.Contains("backup"), $"C49 write into an empty slot failed: {text}");
            disk[target] = old;
            full = false;
        }
        Check(Failed() == "" && disk[target] == solo, "C49 and the next import works");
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
            Host(copy, first, "Continue", Lobby.ContinueHostRun, alone: true);
        }
        Replace();
        Delete();
        Backup();
        Reconnect();
        foreach (bool copy in new[] { false, true })
        foreach (bool first in new[] { false, true })
        foreach (bool late in new[] { false, true })
        {
            foreach (var mode in new[] { "Normal", "Custom" }) Guest(mode, copy, first, late);
            GuestOfSoloContinue(copy, first, late);
        }
        Guest("Normal", false, false, false, latePair: true);
        Guest("Custom", true, true, true, latePair: true);
        Overlay();
        Console.WriteLine($"LobbySlotChooser checks={checks} failed={failures}");
        if (failures != 0) throw new Exception("lobby slot regressions");
    }
}
