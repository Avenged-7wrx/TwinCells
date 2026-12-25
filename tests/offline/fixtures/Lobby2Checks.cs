// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// The same checks run on the frozen DLL. Reuse the two rendered cards and native drawing leaves of MenuPad.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.Pairs;
using TwinCells.UI;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Connection = DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI;
using S = MenuScene;
using LevelInfo = Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_;

public static partial class MenuPadChecks
{
    static object? row;
    static readonly dc.haxe.ds.StringMap levels = S.New<dc.haxe.ds.StringMap>();
    static bool Lookup(dc.haxe.ds.StringMap __instance, dc.String __0, ref object? __result)
    {
        __result = ReferenceEquals(__instance, levels) && S.Words(__0) is "PrisonStart" or "SewerShort" or "Challenge" ? row : null;
        return false;
    }
    static bool VirtualLevel(HaxeProxyBase __instance, ref LevelInfo __result)
    {
        if (!ReferenceEquals(__instance.HashlinkObj, row)) throw new Exception("Different CDB row");
        __result = S.New<LevelInfo>();
        S.Put(__result, "name", "msgid".AsHaxeString());
        return false;
    }
    static bool Translate(dc.String __0, ref dc.String __result)
    {
        if (S.Words(__0) != "msgid") throw new Exception("Not the level name");
        __result = ("translated-" + language).AsHaxeString();
        return false;
    }
    static bool At(HlCode code, int id, int pc, string kind, params int[] args)
    {
        var op = code.GetFunctionById(id).Opcodes[pc];
        return op.Kind.ToString() == kind && op.Parameters.ToArray().SequenceEqual(args);
    }

    static void LevelTable(HlCode code)
    {
        // Trace the actual sheet loader, allocation and index, not a fictional return type for byId.get.
        var data = (HlTypeWithObj)code.GetFunctionById(6108).LocalVariables[6].Value;
        var index = (HlTypeWithObj)code.GetFunctionById(6104).LocalVariables[0].Value;
        var levelInfo = (HlTypeWithVirtual)code.GetFunctionById(9948).LocalVariables[4].Value;
        static System.Collections.Generic.IEnumerable<HlObjField> Fields(HlTypeWithObj type) =>
            (type.Obj.Super?.Value is HlTypeWithObj parent ? Fields(parent) : Enumerable.Empty<HlObjField>()).Concat(type.Obj.Fields);
        var sheet = (HlTypeWithVirtual)code.GetFunctionById(6104).LocalVariables[3].Value;
        var path = string.Join(".", Fields(data).ElementAt(16).Name, Fields(index).ElementAt(4).Name, sheet.Virtual.Fields[1].Name, levelInfo.Virtual.Fields[18].Name);
        Check(path == "level.byId.lines.name", "L1 pinned fields (Data, IndexId, sheet, level) = " + path);
        Check(At(code,6108,5,"Call2",3,6767,0,5) && At(code,6767,5,"Call1",4,6093,5) &&
            At(code,6093,0,"Call1",1,6094,0) && At(code,6094,353,"New",33) &&
            code.GetFunctionById(6094).LocalVariables[33].Value.Kind.ToString() == "DynObj" &&
            At(code,6094,354,"Mov",9,33) && At(code,6094,404,"Ret",9) &&
            At(code,6108,156,"Call3",7,6107,8,3,4) && At(code,6107,0,"CallN",3,6103,3,0,1,2) &&
            At(code,6103,1,"CallThis",4,0,1,1) && At(code,6104,0,"Call2",2,6102,0,1) &&
            At(code,6108,158,"SetField",6,16,8) && index.Obj.Protos.Any(p => p.Name == "initSheet" && p.FIndex == 6104) &&
            At(code,6104,41,"Field",6,3,1) && At(code,6104,46,"CallMethod",4,0,2,6,13) &&
            At(code,6104,48,"Call2",20,6100,4,17) && At(code,6104,56,"GetThis",5,4) &&
            At(code,6104,58,"Call3",2,294,5,21,4),
            "L1 pinned Data.level: JSON DynObj, sheet.lines -> byId.set(id, same row)");
        Check(At(code,5295,87,"Call2",16,295,26,29) && At(code,5295,88,"ToVirtual",30,16) &&
            At(code,9948,174,"Call2",2,295,5,1) && At(code,9948,175,"ToVirtual",8,2) &&
            At(code,9948,184,"Field",1,4,18) && At(code,9948,186,"Call3",1,6044,10,1,2),
            "L1 pinned HUD/Exit: StringMap.get -> ToVirtual -> name -> Lang.t.get");

        using var gameProxy = Mono.Cecil.AssemblyDefinition.ReadAssembly(typeof(dc.haxe.ds.StringMap).Assembly.Location);
        var mapGet = gameProxy.MainModule.GetType("dc.haxe.ds.StringMap").Methods.Single(m => m.Name == "get");
        Check(mapGet.Body.Instructions.Any(i => i.Operand is Mono.Cecil.GenericInstanceMethod m &&
            m.Name == "GetProxy" && m.DeclaringType.Name == "HaxeProxyHelper" && m.GenericArguments.Single().FullName == "System.Object"),
            "L1 pinned GameProxy StringMap.get calls HaxeProxyHelper.GetProxy<object>");
        using var haxe = Mono.Cecil.AssemblyDefinition.ReadAssembly(typeof(HaxeProxyBase).Assembly.Location);
        using var hl = Mono.Cecil.AssemblyDefinition.ReadAssembly(typeof(HashlinkObj).Assembly.Location);
        var manager = haxe.MainModule.GetType("HaxeProxy.Runtime.Internals.HaxeProxyManager");
        var kinds = manager.Methods.Single(m => m.Name == "GetTypeFromHashlinkType").Body.Instructions;
        Check(hl.MainModule.GetType("Hashlink.Proxy.IExtraData").Methods.Single(m => m.Name == "GetData").Body.Instructions
                .Any(i => i.Operand is Mono.Cecil.MethodReference target && target.Name == "GetOrCreateData") &&
            manager.Methods.Single(m => m.Name == "CreateProxy").Body.Instructions
                .Any(i => i.Operand is Mono.Cecil.MethodReference target && target.Name == "GetTypeFromHashlinkType") &&
            Convert.ToInt32(kinds[2].Operand) == (int)code.GetFunctionById(6094).LocalVariables[33].Value.Kind &&
            kinds[3].OpCode == Mono.Cecil.Cil.OpCodes.Bne_Un_S && kinds[4].Operand is Mono.Cecil.TypeReference dyn &&
            dyn.FullName == typeof(HaxeDynObj).FullName, "L1 pinned proxy factory maps DynObj to HaxeDynObj on demand");
        // Execute the generic return converter used by GameProxy.StringMap.get on the raw HL type from #6094.
        var raw = Blank<HashlinkDynObj>();
        var get = typeof(HaxeProxyBase).Assembly.GetType("HaxeProxy.Runtime.Internals.HaxeProxyHelper", true)!
            .GetMethod("GetProxy", All)!.MakeGenericMethod(typeof(object));
        row = get.Invoke(null, new object[] { raw });
        Check(ReferenceEquals(raw, row) && row is not HaxeDynObj, "L1 real GetProxy<object> returned " + row?.GetType().FullName);
        // Only native memory, hl_to_virtual and the language pack are stand-ins below.
        var proxy = Blank<HaxeDynObj>();
        typeof(HashlinkObj).GetField("dataLock", All)!.SetValue(raw, new ReaderWriterLockSlim());
        typeof(HashlinkObj).GetField("extraData", All)!.SetValue(raw, proxy);
        typeof(HaxeProxyBase).GetField("<HashlinkObj>k__BackingField", All)!.SetValue(proxy, raw);
        var table = S.New<dc._Data_>();
        var level = S.New<dc.cdb.IndexId>();
        S.Static(typeof(dc.Data), "Class", table);
        S.Fields(typeof(dc._Data_), "level"); S.Put(table, "level", level);
        S.Fields(typeof(dc.cdb.IndexId), "byId"); S.Put(level, "byId", levels);
        S.Fields(typeof(LevelInfo), "name");
        S.Prefix(typeof(HaxeProxyBase).GetMethod("ToVirtual", All)!.MakeGenericMethod(typeof(LevelInfo)), nameof(VirtualLevel), typeof(MenuPadChecks));
        var lang = S.New<dc._Lang>();
        S.Static(typeof(dc.Lang), "Class", lang);
        S.Fields(typeof(dc._Lang), "t"); S.Put(lang, "t", S.New<dc.libs.data.GetText>());
        Patch(typeof(dc.libs.data.GetText), "get", nameof(Translate));
        Patch(typeof(dc.haxe.ds.StringMap), "get", nameof(Lookup));
        var map = S.New<dc.level.LevelMap>();
        var portal = S.New<dc.en.inter.Portal>();
        S.Fields(typeof(dc.en.inter.Portal), "destMap"); S.Put(portal, "destMap", map);
        S.Fields(typeof(dc.level.LevelMap), "id"); S.Put(map, "id", "Challenge".AsHaxeString());
        foreach (var langId in new[] { "en", "ru", "es", "zh" })
        {
            language = langId;
            var expected = "translated-" + langId;
            var checkpoint = LobbyUiView.PairSummary(Manifest("PrisonStart"), langId == "ru");
            var kept = LobbyUiView.PairLevel(Manifest("SewerShort"), langId == "ru");
            var exit = typeof(LevelExitSync).GetMethod("ResolveExitDestinationName", All)!.Invoke(null, new[] { portal });
            Check(checkpoint.Contains(expected) && kept == expected && Equals(exit, expected),
                $"L1 {langId} checkpoint={checkpoint}, aside={kept}, portal={exit}");
        }
        Check(LevelNames.Of("UnknownWorkshopLevel") == "UnknownWorkshopLevel", "L1 absent row keeps the fallback");
    }

    static PairManifest Manifest(string id) => new(1,1,"v35","pair","coop",1,null,true,
        new PairSummary(id,1,1,0,false,DateTimeOffset.UtcNow.ToString("O"),2,0),Array.Empty<PairFile>());
    static string Page(bool host)
    {
        Lobby._role = host ? NetRole.Host : NetRole.Client;
        if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title);
        LobbyUi.PollSoon();
        Frame();
        return string.Join(" | ", Shown().OfType<dc.ui.Text>().Select(t => S.Peek(t,"text") as string));
    }
    static void Cards()
    {
        Lobby._localReady = true; // MenuPad's Ann has the last launch's Ready bit. Bob is local, unready.
        pairView = new(PairCopy.Ready, "partner", Manifest("PrisonStart"));
        partnerPlays = false;
        Check(Page(false).Split(" | ").Contains("Ready"), "L2 ready host at the title");
        partnerPlays = true;
        var busy = Page(false).Split(" | ");
        Check(LobbyModel.Players.Single(p => p.IsHost).Ready && busy.Contains("In a run") &&
            !busy.Contains("Ready") && busy.Contains("Not ready"),
            $"L2 stale Ready while host plays, card={string.Join(", ",busy.Where(t => t is "In a run" or "Ready" or "Not ready"))}");
        partnerPlays = false;
        Check(Page(false).Split(" | ").Contains("Ready"), "L2 lobby Ready available again without changing the model");
        Lobby._localReady = false;
        Check(Page(false).Split(" | ").Count(t => t == "Not ready") == 2, "L2 ready reset after host returns");
    }

    static HeroRecord Hero(PlayerId id) => new(1,id.Value,new(new(1,2,2,new byte[]{1}),Array.Empty<string>(),
        0,1,1,70,100,2,3,4,1,0,0,new(1,3,4,5,6,7,8),new(new byte[]{1},Array.Empty<WorldRef>())));
    static void Saves(string work)
    {
        var ids = new PairIdentity(PlayerId.Lan(Guid.NewGuid()), PlayerId.Lan(Guid.NewGuid()));
        var world = Guid.NewGuid().ToString("N");
        PairSession Bind() { PairMode.Request(); return PairMode.Bind(work, ids, true); }
        var pair = Bind();
        pair.SetWorld(world);
        void Save(string level, bool flush = true)
        {
            pair.Save(new byte[]{1}, new(level,17,4,0,false,DateTimeOffset.UtcNow.ToString("O")), Hero(ids.Local));
            Lobby.ClearStorageNotice(); // PairNativeIO.Save, after capture
            if (flush) pair.Flush();
        }
        bool Warning()
        {
            pairView = PairExchange.Idle(pair);
            return Page(true).Contains("Last save failed");
        }
        Save("PrisonStart");
        pair.ConfirmPeer(ids.Peer,world,4,17,pair.PendingChallenge!.Value,Hero(ids.Peer).Encode());
        pair.Flush();
        var original = pair.Revision;
        pair.PeerDisconnected();
        Lobby.StorageFailure(new IOException("refused"));
        Lobby.ClearStorageNotice();
        Check(original != null && Warning(), "L3 refused after the shared checkpoint");
        Thread.Sleep(20);
        using var writing = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        pair.Store.Checkpoint = step => {
            if (step != "before-waiting") return;
            writing.Set();
            if (!resume.Wait(10000)) throw new TimeoutException("lobby did not return");
        };
        try
        {
            Save("SewerShort", flush:false);
            Check(writing.Wait(10000) && Warning(), "L3 pending write cannot clear a refusal");
        }
        finally { resume.Set(); pair.Flush(); pair.Store.Checkpoint = null; }
        Check(!Warning(), "L3 first later draft clears the warning");
        Thread.Sleep(20);
        pair.Store.RememberRefusal();
        Check(Warning(), "L3 a draft before refusal cannot clear it");
        Thread.Sleep(20);
        Save("Bank");
        Check(!Warning() && pair.HasPending && pair.Revision == original, "L3 later local drafts, HEAD unchanged");
        for (int i=0; i<2; ++i) pair.SetAside(pair.Store.Waiting()!.Hash);
        Check(!Warning() && pair.Store.AsideDrafts().Count == 2 && pair.Revision == original,
            "L3 after setting both aside, same checkpoint");
        PairMode.Leave(); pair = Bind();
        Check(!Warning() && pair.Revision == original, "L3 cold reopen after two saves");
        pair.Store.RememberRefusal();
        Check(Warning(), "L3 a newer refusal remains visible");
        typeof(PairStore).GetField("draftRecoveryNotice",All)!.SetValue(pair.Store,1);
        var recovered = Page(true);
        Check(recovered.Contains("quarantine") && !recovered.Contains("Opened the last confirmed save"),
            "L6 quarantine alone does not say which save opened");
        PairMode.Leave();
    }

    static void Spanish()
    {
        foreach (var id in new[] { "es", "es-es" })
        {
            var table = (System.Collections.IDictionary)typeof(LobbyText).GetField("T",All)!.GetValue(null)!;
            language = "en";
            var en = table.Keys.Cast<string>().ToDictionary(k => k, LobbyText.Get);
            language = id;
            static string Slots(string s) => string.Concat(System.Text.RegularExpressions.Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).Order());
            var missing = en.Where(x => x.Key is not ("pageOf" or "lanHost" or "steamHost" or "lanJoin") &&
                (string.IsNullOrWhiteSpace(LobbyText.Get(x.Key)) || LobbyText.Get(x.Key) == x.Value ||
                    Slots(x.Value) != Slots(LobbyText.Get(x.Key)))).Select(x => x.Key).ToArray();
            Check(en.Count >= 107 && missing.Length == 0, $"L4 {id} keys={en.Count}, missing/format: {string.Join(",",missing)}");
            var buttons = LobbyUiRules.Classify(true,new[] { "Continue (Normal Mode)", "Normal Mode", "Custom Mode",
                "Dificultad: Normal", "Ready: Off", "Guardar: ranura 2", "Progreso en pareja", "Atrás" }, "Atrás");
            Check(LobbyUiPageRules.UseOwnText(id) && buttons[3] == UiButtonKind.Difficulty && buttons[5] == UiButtonKind.Save &&
                buttons[6] == UiButtonKind.Unknown && buttons[7] == UiButtonKind.Back &&
                LobbyUiRules.Classify(true,new[]{"Modo (nueva partida): Estándar"})[0] == UiButtonKind.Mode &&
                LobbyUiRules.ContinueDifficulty("Al continuar: Normal") != null &&
                LobbyUiRules.DifficultyNotice("El anfitrión cambió las opciones. Pulsa Listo otra vez.") != null,
                $"L4 {id} translated fields keep their button roles and hints");
            pairView = new(PairCopy.Ready, "partner", Manifest("PrisonStart"));
            var shown = Page(true);
            Check(shown.Contains("Sala cooperativa") && shown.Contains("Último punto de control") &&
                shown.Contains("Listo: no") && shown.Contains("Anfitrión") && shown.Contains("Nueva partida"),
                $"L4 {id} drawn pair lobby: {shown}");
            Check(LobbyText.Format("players", 2) == "Jugadores: 2 de 2" && LobbyText.Get("hostSave").Contains("anfitrión") &&
                LobbyText.Get("joinGame") == "Unirse" && LobbyText.Get("color.moss") == "Verde", "L4 " + id + " pages, hints and colours");
            var replace = typeof(Lobby).GetProperty("ReplaceLabelText",All)!.GetValue(null);
            Check(Equals(replace,"Reemplazar"), $"L6 {id} occupied slot: {replace}");
        }
        language = "en";
    }

    static void Font()
    {
        var caption = new object?[] { new Connection.PendingButton { Label = "IP: " }, null, null };
        typeof(Connection).GetMethod("SplitFieldCaption",All)!.Invoke(null,caption);
        Check(Equals(caption[1],"IP") && Equals(caption[2],"-"), "L6 empty LAN field uses a hyphen");
        var tc = S.New<dc.ui._Text>();
        S.Static(typeof(dc.ui.Text),"Class",tc); S.Fields(typeof(dc.ui._Text),"COLORS");
        S.Put(tc,"COLORS",S.New<dc.haxe.ds.StringMap>());
        var text = typeof(MultiplayerUI).GetMethod("MakeStatusText",All)!.Invoke(null,
            new object[] { "«Готов» — A\u00a0· B…", S.New<dc.h2d.Flow>() });
        var result = S.Peek(text!,"text") as string;
        Check(result == "\"Готов\" - A - B...", "L6 HUD font: " + result);
        pairView = new(PairCopy.Error,"partner",Detail:"unexpected-internal-code");
        Check(!Page(true).Contains("unexpected-internal-code"), "L6 no internal pair failure detail on the page");
        pairView = new(PairCopy.Error,"partner",Detail:"Both peers lack a recoverable generation");
        Check(Page(true).Contains("Neither player has a recoverable checkpoint"), "L6 missing history in plain language");
    }

    static string? hudNotice;
    static void SawNotice(string __0) => hudNotice = __0;
    static bool SceneActive(Game __instance,ref bool __result)
    {
        __result = S.Peek(__instance,"curCine") != null;
        return false;
    }

    static void Quit(HlCode code, string work)
    {
        Check(At(code,37851,3,"Call1",1,5640,2) && At(code,37851,7,"Call1",1,625,5) &&
            At(code,37851,39,"CallN",4,5648,6,2,15,16,17,18,19) && At(code,5640,6,"Call1",3,247,2) &&
            At(code,247,7,"Call1",3,635,1) && At(code,635,0,"Call1",1,664,0) &&
            At(code,5640,14,"SetThis",28,3) && At(code,5656,21,"Call1",2,5640,0),
            "L5 pinned pause discards writeSave result before Main.transition, retry on Main.update");
        PairMode.Request();
        var pair = PairMode.Bind(work,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
        pair.SetWorld(Guid.NewGuid().ToString("N"));
        var game = S.New<Game>();
        var main = S.New<dc.Main>();
        var user = S.New<dc.User>();
        var gc = S.New<dc.pr._Game>();
        S.Static(typeof(Game),"Class",gc); S.Fields(typeof(dc.pr._Game),"ME"); S.Put(gc,"ME",game);
        S.Fields(typeof(dc.Main),"curProcess","waitToSave"); S.Put(main,"curProcess",game);
        S.Fields(typeof(Game),"user","curCine","wasModalPause"); S.Put(game,"user",user);
        S.Fields(typeof(dc.User),"mainGame","mainGameData"); S.Put(user,"mainGame",game);
        S.Put(game,"curCine",S.New<dc.cine.GiantDisapeared>());
        Patch(typeof(Game),"hasCinematic",nameof(SceneActive));
        S.Hooks.Patch(typeof(MultiplayerUI).GetMethod("PushSystemMessage",All),
            prefix:new HarmonyLib.HarmonyMethod(typeof(MenuPadChecks),nameof(SawNotice)){priority=HarmonyLib.Priority.First});
        var transition = typeof(Lobby).GetMethod("OnClientLaunchTransition",All)!.CreateDelegate<dc.Hook_Main.hook_transition>();
        int titles=0;
        void Attempt(bool deferred)
        {
            S.Put(main,"waitToSave",deferred);
            transition((_,_,_,_,_,_)=>titles++, main,null,()=>title,Ref<bool>.Null,null,default!);
        }
        Lobby._inActualRun = true;
        Lobby.ClearStorageNotice();
        Attempt(true);
        var notice = typeof(Lobby).GetField("_storageNotice",All)!.GetValue(null) as string;
        Check(titles == 0 && main.waitToSave && pair.Captures == 0 &&
            hudNotice == TwinCells.Modes.SharedLoot.SharedLootLobby.SceneNotice(false,false),
            $"L5 Ordinary host scene behind pause: titles={titles}, captures={pair.Captures}, notice={hudNotice ?? notice ?? "(none)"}");
        int before = titles;
        Attempt(true);
        notice = typeof(Lobby).GetField("_storageNotice",All)!.GetValue(null) as string;
        Lobby._inActualRun = false;
        pairView = PairExchange.Idle(pair);
        var page = Page(true);
        Check(titles == before+1 && notice?.Contains("without saving") == true && page.Contains("without saving"),
            "L5 deliberate second quit leaves with an unsaved notice on the lobby page");
        Lobby._inActualRun = true;
        Lobby.ClearStorageNotice();
        before = titles;
        Attempt(true);
        S.Put(game,"curCine",null);
        // Model Main.update's successful retry at the file boundary, then quit normally.
        pair.Save(new byte[]{1}, new("PrisonStart",17,4,0,false,DateTimeOffset.UtcNow.ToString("O")), Hero(pair.Players.Local));
        pair.Flush();
        Lobby.ClearStorageNotice();
        Check(titles == before && pair.Captures == 1 && pair.Store.Waiting()?.Manifest.Summary.Level == "PrisonStart",
            "L5 no title before the retry writes its draft");
        before = titles;
        Attempt(false);
        Check(titles == before+1, "L5 normal exit still proceeds");
        before = titles;
        Attempt(true);
        Check(titles == before+1, "L5 waitToSave without a scene is not held");
        S.Put(game,"curCine",S.New<dc.cine.GiantDisapeared>());
        before = titles;
        S.Put(main,"curProcess",null);
        var forced = typeof(Lobby).GetField("_forcedExit",All)!;
        forced.SetValue(null,true);
        try { Attempt(true); }
        finally { forced.SetValue(null,false); }
        Check(titles == before+1, "L5 a forced transition still proceeds");
        Lobby._inActualRun = false;
        PairMode.Leave();
    }

    public static int RunLobby2(string hlboot, string work)
    {
        using var stream = File.OpenRead(hlboot);
        var code = HlCode.FromStream(stream);
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Sink()).CreateLogger();
        Lobby._log = Serilog.Log.Logger;
        Install();
        language = "en";
        (S.Width, S.Height) = (1280,720);
        Layer(true);
        Lobby.NetRef = Blank<NetNode>();
        (pairOn, linked) = (true,true);
        typeof(Lobby).GetField("_pairOptions",All)!.SetValue(null,true);
        Patch(typeof(CoopSyncFixes),"OutsideHostRun",nameof(Outside));
        Quit(code, work);
        LevelTable(code);
        language = "en";
        Cards();
        Saves(work);
        Spanish();
        Font();
        Console.WriteLine($"Lobby2 checks={checks} failed={failures}");
        return failures;
    }
}
