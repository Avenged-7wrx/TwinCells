using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using ModCore.Utilities;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using ModCore.Events.Interfaces.Game;
using ModCore.Mods;
using Newtonsoft.Json.Linq;

// CoreQaExtras - the QA-only extras probe of the Twin Cells M1 harness (native harness, H3b; migration design 4.2 row H3, D-M1-27,
// risk K16). Staged as an extra mod on both builds (R: the release base mod + CoopPack; C: TwinCells), so the save steps of a
// SAVE chain are the same code on R and C. Only the armed door timer observes the guest claim. There is no reference to the base mod, the
// pack or TwinCells (its only references are DCCM's ModCore, 0Harmony, Newtonsoft.Json and GameProxy). Active only with
// COOP_PROBE=1 inside one of the two owned audit copies. Requests: <game>\qa\extras\request.json (the same process-bound
// contract as the base probe's qa\request.json: id, action, processId, processStartTicks), answers
// <game>\qa\extras\response.<id>.json. Actions:
//   identity        this probe (own SHA-256) and the loaded assemblies that define the co-op lobby type, by name only;
//   save-digest     read only: the live run's level id, map seed, game seed, cells, money, flask charges, life and the
//                   inventory item kinds, and a SHA-256 over the compared keys (digestKeys);
//   save-quit       the game's own pause-menu "save and quit" path, read once from hlboot.dat (A37869A3; K16):
//                   ui/pause/DefaultPause.hx:165-179 (the Confirmation callback of :164) calls Main.ME.writeSave(), then, only
//                   when Game.ME.isScoring(), ServerApi.saveScore(...), sets the pause process destroyed, and calls
//                   Main.ME.transition(null, () -> new pr.TitleScreen(null), null, null, null). This action refuses a
//                   scoring run (the harness never starts one), has no pause process to destroy, and makes the same two
//                   calls in the same order;
//   harmony-owners  read only: every method Harmony reports as patched, with its owners and patch counts (T12);
//   title-continue  on the title screen: the loaded co-op mod's own continue launch (LobbySession.TryLaunchContinue of
//                   DeadCellsMultiplayerMod on R, of TwinCells' legacy copy on C; same type name), found by name at call
//                   time, never referenced at build time.
public sealed partial class CoreQaExtras : ModBase, IOnFrameUpdate
{
    // Omitted by the original single-source build. See ../b11/Build-B11Extras.ps1.
    partial void TickB11();
    partial void RequestB11(JObject request, JObject result);
    const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags I = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly long Born = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    static readonly string[] DigestKeys = { "level", "mapSeed", "gameSeed", "cells", "money", "flaskMax", "inventory" };
    string root, last = "";
    long nextPoll;
    static string OwnSha;
    static int SaveQuitCalls;

    public CoreQaExtras(ModInfo info) : base(info) { }

    public override void Initialize()
    {
        if (Environment.GetEnvironmentVariable("COOP_PROBE") != "1") return;
        root = Path.Combine(Environment.CurrentDirectory, "qa", "extras");
        Directory.CreateDirectory(root);
        OwnSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(CoreQaExtras).Assembly.Location)));
        File.WriteAllText(Path.Combine(root, "loaded.txt"), "CoreQaExtras loaded " + OwnSha);
    }

    // The two owned audit copies only (the same guard as the base probe's permanent native fixtures): the working folder,
    // the DCCM override paths and the executable must all belong to one of them.
    static void RequireOwnedAuditCopy()
    {
        if (Environment.GetEnvironmentVariable("COOP_PROBE") != "1") throw new InvalidOperationException("CoreQaExtras is isolated QA only");
        string cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
        string allowedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fixture-workspace", "local"));
        string role = Path.GetFileName(cwd);
        if ((role != "Fixture-Audit-Host" && role != "Fixture-Audit-Client") || !string.Equals(Path.GetDirectoryName(cwd), allowedParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("CoreQaExtras acts only inside the two owned audit copies");
        string gameRoot = Environment.GetEnvironmentVariable("DCCM_OverridePath_GAME_ROOT"), saveRoot = Environment.GetEnvironmentVariable("DCCM_OverridePath_SAVE_ROOT");
        if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(saveRoot) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot)), cwd, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(saveRoot)), Path.Combine(cwd, "save"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("CoreQaExtras requires the matching audit game and save overrides");
        string executable = Process.GetCurrentProcess().MainModule.FileName;
        if (!string.Equals(Path.GetFullPath(executable), Path.Combine(cwd, "coremod", "core", "host", "startup", "DeadCellsModding.exe"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("CoreQaExtras: the executable does not belong to the owned audit copy");
    }

    static JToken Token(object value) => value == null ? JValue.CreateNull() : JToken.FromObject(value);
    static object Safe(Func<object> read) { try { return read(); } catch (Exception ex) { return "probe-error: " + ex.GetBaseException().Message; } }

    static JObject Identity()
    {
        var lobby = new JArray();
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type t = null;
            try { t = a.GetType("DeadCellsMultiplayerMod.LobbySession", false); } catch { }
            if (t == null) continue;
            string sha = null;
            try { sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.Location))); } catch { }
            lobby.Add(new JObject { ["assembly"] = a.GetName().Name, ["sha256"] = sha });
        }
        return new JObject { ["mod"] = "CoreQaExtras", ["sha256"] = OwnSha, ["harmony"] = typeof(Harmony).Assembly.GetName().Version?.ToString(), ["lobbyTypeIn"] = lobby, ["saveQuitCalls"] = SaveQuitCalls };
    }

    static MethodInfo refusalEdge;
    static object refusalSession;
    static long refusalExpiry;
    static readonly Harmony refusalHook=new Harmony("TwinCells.QA.PairRefusal");

    static void ClearExpiredRefusal()
    {
        if (refusalEdge!=null && (refusalSession==null || Environment.TickCount64>=refusalExpiry))
        {
            refusalHook.Unpatch(refusalEdge,HarmonyPatchType.Prefix,refusalHook.Id);
            refusalSession=null;refusalEdge=null;
        }
    }

    static JObject ArmRefusedContinue(JObject request)
    {
        if (!LootPermission()) throw new InvalidOperationException("Shared loot QA permission required");
        RequireOwnedAuditCopy();
        if ((string)request["role"]!="host" || dc.pr.Game.Class.ME?.hero is {destroyed:false})
            throw new InvalidOperationException("Arm the refused Continue in the host lobby");
        var asm=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="TwinCells");
        var pair=asm.GetType("TwinCells.Pairs.PairMode",true).GetProperty("Bound",S).GetValue(null);
        if (pair==null || !(bool)pair.GetType().GetField("Host",I).GetValue(pair))
            throw new InvalidOperationException("No bound host pair");
        ClearExpiredRefusal();
        if (refusalEdge!=null) throw new InvalidOperationException("Refusal control already armed");
        var method=pair.GetType().GetMethod("CheckLoadedRun",I);
        refusalHook.Patch(method,prefix:new HarmonyMethod(typeof(CoreQaExtras),nameof(RefuseOnce)));
        refusalEdge=method;refusalSession=pair;refusalExpiry=Environment.TickCount64+60000;
        return new JObject {["armed"]=true};
    }
    static void RefuseOnce(object __instance)
    {
        if (__instance!=refusalSession || Environment.TickCount64>=refusalExpiry) return;
        refusalSession=null;
        throw new InvalidDataException("QA refused pair checkpoint");
    }

    static JArray FloorEquipment(Type run,string[] ids,int x,int y)
    {
        var result=new JArray();var entities=dc.pr.Game.Class.ME?.hero?._level?.entities;
        if (entities==null) return result;
        var lookup=run.GetMethod("TryOccurrence",S);
        JArray Names(dc.hl.types.ArrayObj a)
        {
            if (a==null) return new JArray();
            if (a.length<0 || a.length>64) throw new InvalidDataException("Invalid equipment affixes");
            return new JArray(Enumerable.Range(0,a.length).Select(i=>a.getDyn(i).ToString()));
        }
        for (int i=0;i<entities.length;i++)
            if (entities.getDyn(i) is dc.en.inter.ItemDrop drop && !drop.destroyed && drop.item!=null)
            {
                object[] args={drop,null};
                if (!(bool)lookup.Invoke(null,args) || (ids.Length==0 ? Math.Abs((long)drop.cx-x)>2 || Math.Abs((long)drop.cy-y)>2 : !ids.Contains((string)args[1]))) continue;
                result.Add(new JObject {["id"]=(string)args[1],["kind"]=drop.item.getItemKind().ToString(),
                    ["active"]=Names(drop.item.affixes),["inactive"]=Names(drop.item.inactiveAffixes)});
            }
        return result;
    }

    static JObject SaveDigest()
    {
        var game = dc.pr.Game.Class.ME;
        var hero = game?.hero;
        if (game == null || hero == null || hero.destroyed || hero._level == null) throw new InvalidOperationException("save-digest needs a live run with a hero");
        var data = game.data;
        var heal = Safe(() => hero.mainSkillsManager?.getMainSkill(dc.tool.mainSkills.Heal.Class) as dc.tool.mainSkills.Heal) as dc.tool.mainSkills.Heal;
        var items = new List<string>();
        object inventoryError = null;
        try
        {
            var arr = hero.inventory?.items;
            if (arr != null) for (int i = 0; i < arr.length; i++) { object it = arr.getDyn(i); items.Add(it == null ? "<null>" : (Safe(() => it.GetType().GetMethod("getItemKind", I)?.Invoke(it, null)?.ToString()) ?? it.GetType().FullName)?.ToString()); }
        }
        catch (Exception ex) { inventoryError = ex.GetBaseException().Message; }
        items.Sort(StringComparer.Ordinal);
        var compared = new JObject
        {
            ["level"] = hero._level.map?.id?.ToString(),
            ["mapSeed"] = Token(Safe(() => hero._level.map?.seed)),
            ["gameSeed"] = Token(Safe(() => data?.gameSeed)),
            ["cells"] = Token(Safe(() => hero.cells)),
            ["money"] = Token(Safe(() => data?.money)),
            ["flaskMax"] = Token(Safe(() => heal == null ? null : (object)heal.get_maxHealings())),
            ["inventory"] = new JArray(items)
        };
        var sha = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(compared.ToString(Newtonsoft.Json.Formatting.None))));
        return new JObject
        {
            ["digestKeys"] = new JArray(DigestKeys), ["compared"] = compared, ["digestSha256"] = sha,
            ["info"] = new JObject { ["flaskCharges"] = Token(Safe(() => heal == null ? null : (object)heal.get_healings())), ["life"] = Token(Safe(() => hero.life)), ["maxLife"] = Token(Safe(() => hero.maxLife)), ["gameTimeS"] = Token(Safe(() => data?.gameTimeS)), ["inventoryError"] = Token(inventoryError), ["cine"] = game.curCine?.GetType().FullName }
        };
    }

    // ui/pause/DefaultPause.hx:165-179 (hlboot.dat A37869A3, function 37851): writeSave, the scoring branch, transition.
    static JObject SaveQuit()
    {
        RequireOwnedAuditCopy();
        var main = dc.Main.Class.ME;
        var game = dc.pr.Game.Class.ME;
        if (main == null || game == null || game.hero == null) throw new InvalidOperationException("save-quit needs a live run (Main.ME, Game.ME and a hero)");
        if (game.isScoring()) throw new InvalidOperationException("save-quit refuses a scoring run (the pause menu would also call ServerApi.saveScore)");
        // pr.TitleScreen has one constructor argument, which the pause menu passes as null (function 37853). Its proxy
        // parameter type is a Nullable<> of the runtime core library, so the constructor is bound at run time, not here.
        // Main.transition has five parameters (the pause menu passes null, the closure, null, null, null); some proxy
        // parameter types are Nullable<> of the runtime core library as well, so it is bound at run time too.
        var titleCtor = typeof(dc.pr.TitleScreen).GetConstructors().Where(c => c.GetParameters().Length == 1).ToArray();
        if (titleCtor.Length != 1) throw new InvalidOperationException("pr.TitleScreen has " + titleCtor.Length + " one-argument constructors; save-quit expects exactly one");
        var transition = typeof(dc.Main).GetMethods(I).Where(m => m.Name == "transition" && m.GetParameters().Length == 5).ToArray();
        if (transition.Length != 1) throw new InvalidOperationException("Main has " + transition.Length + " five-argument transition methods; save-quit expects exactly one");
        var make = new HaxeProxy.Runtime.HlFunc<dc.libs.Process>(() => (dc.libs.Process)titleCtor[0].Invoke(new object[] { null }));
        var ps = transition[0].GetParameters();
        if (!ps[1].ParameterType.IsInstanceOfType(make)) throw new InvalidOperationException("Main.transition parameter 2 is " + ps[1].ParameterType.FullName + ", not HlFunc<Process>");
        var before = SaveDigest();
        SaveQuitCalls++;
        var wrote = main.writeSave();
        transition[0].Invoke(main, new object[] { null, make, null, null, null });
        return new JObject { ["writeSave"] = Token(wrote), ["transition"] = "Main.transition(null, () -> new pr.TitleScreen(null), null, null, null)", ["transitionSignature"] = transition[0].ToString(), ["titleConstructor"] = titleCtor[0].ToString(), ["digestBefore"] = before, ["path"] = "ui/pause/DefaultPause.hx:165-179 (hlboot A37869A3 f37851)" };
    }

    static JObject HarmonyOwners()
    {
        var rows = new List<JObject>();
        foreach (var m in Harmony.GetAllPatchedMethods())
        {
            var info = Harmony.GetPatchInfo(m);
            if (info == null) continue;
            rows.Add(new JObject
            {
                ["method"] = (m.DeclaringType?.FullName ?? "?") + "::" + m.Name,
                ["owners"] = new JArray(info.Owners.OrderBy(x => x, StringComparer.Ordinal)),
                ["prefixes"] = info.Prefixes.Count, ["postfixes"] = info.Postfixes.Count, ["transpilers"] = info.Transpilers.Count, ["finalizers"] = info.Finalizers.Count
            });
        }
        var sorted = rows.OrderBy(r => (string)r["method"], StringComparer.Ordinal).ToList();
        return new JObject { ["methods"] = sorted.Count, ["patched"] = new JArray(sorted), ["owners"] = new JArray(sorted.SelectMany(r => r["owners"].Values<string>()).Distinct().OrderBy(x => x, StringComparer.Ordinal)) };
    }

    static JObject TitleContinue()
    {
        RequireOwnedAuditCopy();
        var types = new List<Type>();
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) { Type t = null; try { t = a.GetType("DeadCellsMultiplayerMod.LobbySession", false); } catch { } if (t != null) types.Add(t); }
        if (types.Count != 1) throw new InvalidOperationException("title-continue needs exactly one loaded co-op lobby type, found " + types.Count);
        var lobby = types[0];
        if (dc.pr.Game.Class.ME?.hero != null) throw new InvalidOperationException("title-continue refuses while a run is live");
        var get = lobby.GetMethod("GetTitleScreen", S) ?? throw new InvalidOperationException("LobbySession.GetTitleScreen not found");
        var go = lobby.GetMethod("TryLaunchContinue", S) ?? throw new InvalidOperationException("LobbySession.TryLaunchContinue not found");
        var title = get.Invoke(null, null) ?? throw new InvalidOperationException("No title screen");
        go.Invoke(null, new[] { title });
        return new JObject { ["lobbyAssembly"] = lobby.Assembly.GetName().Name, ["called"] = "LobbySession.TryLaunchContinue(LobbySession.GetTitleScreen())" };
    }

    static JObject LootAction(string method, int? count = null)
    {
        RequireOwnedAuditCopy();
        if (Environment.GetEnvironmentVariable("TC_QA_SHARED_LOOT") != "1")
            throw new InvalidOperationException("Shared loot QA permission required");
        var run = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "TwinCells")
            .GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true);
        var action = run.GetMethod(method, S) ?? throw new MissingMethodException(run.FullName, method);
        var receipt = (string)action.Invoke(null, count.HasValue ? new object[] { count.Value } : null);
        return new JObject { ["action"] = method, ["receipt"] = receipt, ["count"] = count };
    }

    static int pendingUid;
    static IntPtr pendingActor,pendingLevel;
    static string pendingId;
    static bool LootPermission() => Environment.GetEnvironmentVariable("COOP_PROBE") == "1" &&
        Environment.GetEnvironmentVariable("TC_QA_SHARED_LOOT") == "1";

    static JObject WorldAction(JObject request)
    {
        if (!LootPermission()) throw new InvalidOperationException("Shared loot QA permission required");
        RequireOwnedAuditCopy();
        string role = (string)request["role"], action = (string)request["action"];
        if (role != "host" && role != "client" || action == "loot-watch-contact" && role != "client" ||
            role == "client" && action != "loot-pick-equipment" && action != "loot-choose-slot" && action != "loot-watch-contact")
            throw new InvalidOperationException("Invalid role for this loot action");
        var type = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "TwinCells")
            .GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true);
        type.GetMethod("ProbeRun", S).Invoke(null, new object[] { role == "host" });
        return ApplyWorldAction(request,action,role,dc.pr.Game.Class.ME.hero,type);
    }

    static JObject ApplyWorldAction(JObject request,string action,string role,dc.en.Hero hero,Type type)
    {
        var level = hero._level;
        int x = hero.cx + 4, y = hero.cy;
        var answer = new JObject { ["action"] = action, ["role"] = role };
        switch (action)
        {
            case "loot-drop-cells":
            case "loot-drop-gems":
                for (int i = 0; i < 2; i++)
                {
                    if (action == "loot-drop-gems")
                        new dc.en.loot.Gem(level,x,y,1,HaxeProxy.Runtime.Ref<bool>.Null).init();
                    else
                    {
                        var cell = new dc.en.loot.GenericCell(level,x,y,HaxeProxy.Runtime.Ref<bool>.Null,
                            HaxeProxy.Runtime.Ref<double>.Null,null);
                        cell.value = 1;
                        cell.init();
                    }
                }
                answer["count"] = 2;
                break;
            case "loot-kill-mob":
                // Level generation populates the native loot list. A newly constructed
                // Zombie has no level-assigned loot even if kill() calls onDie.
                var mob = Enumerable.Range(0,level.entities.length).Select(i => level.entities.getDyn(i))
                    .OfType<dc.en.mob.Zombie>().Where(m => !m.destroyed && m.life > 0 && m._level?.HashlinkPointer == level.HashlinkPointer)
                    .OrderBy(m => Math.Abs((long)m.cx-hero.cx) + Math.Abs((long)m.cy-hero.cy)).FirstOrDefault();
                if (mob == null) throw new InvalidOperationException("No live level-generated Zombie");
                x=mob.cx; y=mob.cy;
                if ((bool?)request["natural"] != true)
                {
                    var weapon=dc.tool.InventItem.Class.fromItem.Invoke("DualDaggers".AsHaxeString(),null);
                    var affix=new[]{"PoisonOnHit","BleedOnHit","FireOnHit","BleedDamage"}.Select(a=>a.AsHaxeString())
                        .FirstOrDefault(a=>weapon.canReceiveAffix(a));
                    if (affix==null) throw new InvalidOperationException("No eligible native test affix");
                    weapon.addAffix(affix,HaxeProxy.Runtime.Ref<bool>.Null);
                    if (!weapon.hasAffix(affix)) throw new InvalidOperationException("Native affix was not applied");
                    mob.addToLoot(new dc.LootType.InvItem(weapon),HaxeProxy.Runtime.Ref<bool>.Null);
                    answer["affix"]=affix.ToString();
                }
                answer["lootEntries"]=mob.loots?.length ?? 0;
                dc.tool.atk.AttackUtils.Class.createFromHeroAndHit.Invoke(hero,Math.Max(1d,mob.maxLife*8d),null,mob);
                if (!mob.destroyed && mob.life>0) throw new InvalidOperationException("Native hero hit did not kill the mob");
                answer["uid"] = mob.__uid;
                break;
            case "loot-watch-contact":
            case "loot-exit-after-contact":
                ArmDoor(request,role,hero,type);
                answer["occurrence"]=doorOccurrence;
                break;
            case "loot-open-chest":
                var chest = Enumerable.Range(0,level.entities.length).Select(i => level.entities.getDyn(i))
                    .OfType<dc.en.inter.TreasureChest>().Where(c => !c.destroyed && !c.isOpen)
                    .OrderBy(c => Math.Abs((long)c.cx - hero.cx) + Math.Abs((long)c.cy - hero.cy)).ThenBy(c => c.__uid).FirstOrDefault();
                if (chest == null) throw new InvalidOperationException("No unopened treasure chest on this floor");
                x = chest.cx; y = chest.cy;
                chest.onActivate(hero,false);
                answer["uid"] = chest.__uid;
                answer["open"] = chest.isOpen;
                break;
            case "loot-pick-equipment":
                string id = (string)request["occurrence"];
                if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("An equipment occurrence is required");
                var lookup = type.GetMethod("TryOccurrence",S);
                var drop = Enumerable.Range(0,level.entities.length).Select(i => level.entities.getDyn(i))
                    .OfType<dc.en.inter.ItemDrop>().Single(d => {
                        object[] args = { d,null };
                        return !d.destroyed && (bool)lookup.Invoke(null,args) && (string)args[1] == id;
                    });
                x = drop.cx; y = drop.cy;
                pendingActor=drop.HashlinkPointer; pendingUid=drop.__uid; pendingLevel=level.HashlinkPointer; pendingId=id;
                drop.onActivate(hero,drop.longPressPickup);
                answer["occurrence"] = id;
                break;
            case "loot-choose-slot":
                var slot=(int?)request["slot"] ?? -1;
                if (slot is not (0 or 1) || pendingActor==IntPtr.Zero || pendingLevel!=level.HashlinkPointer ||
                    pendingId != (string)request["occurrence"])
                    throw new InvalidOperationException("Expected the pending equipment occurrence and slot 0 or 1");
                ConfirmEquipmentChoice(slot);
                answer["occurrence"]=pendingId; answer["slot"]=slot;
                break;
        }
        answer["x"] = x; answer["y"] = y;
        return answer;
    }

    // Two audit processes on the same PC share QPC. The host polls only an armed
    // timer on the game thread, independently of the 100 ms JSON command poll.
    static MemoryMappedFile doorMap;
    static MemoryMappedViewAccessor doorTime;
    static EventWaitHandle touched;
    static MethodInfo watched;
    static readonly Harmony timerHooks = new Harmony("TwinCells.QA.DoorContact");
    static dc.en.inter.Exit armedExit;
    static dc.en.Hero armedHero;
    static dc.pr.Level armedLevel;
    static long dispatchedAt,committedAt;
    static string doorOccurrence;
    static int delayMs;
    static long expiry;

    static void CloseDoor()
    {
        if (watched != null) { timerHooks.Unpatch(watched,HarmonyPatchType.All,timerHooks.Id); watched=null; }
        touched?.Dispose(); touched=null;
        doorTime?.Dispose(); doorTime=null;
        doorMap?.Dispose(); doorMap=null;
        doorOccurrence=null; armedExit=null; armedHero=null; armedLevel=null; dispatchedAt=committedAt=0;
    }

    static void ArmDoor(JObject request,string role,dc.en.Hero hero,Type run)
    {
        if (!Guid.TryParseExact((string)request["timer"],"N",out var token) ||
            string.IsNullOrEmpty((string)request["occurrence"]) || ((string)request["occurrence"]).Length>512)
            throw new ArgumentException("Expected a fresh timer GUID and a cell occurrence");
        CloseDoor();
        string name="TwinCells.QA.Door."+token.ToString("N");
        try
        {
            doorOccurrence=(string)request["occurrence"]; armedHero=hero; armedLevel=hero._level;
            expiry=Environment.TickCount64+30000;
            if (role=="host")
            {
                delayMs=(int?)request["delayMs"] ?? -1;
                if (delayMs<0 || delayMs>5000) throw new ArgumentOutOfRangeException("delayMs");
                int uid=(int)request["exitUid"];
                var entities=hero._level.entities;
                armedExit=Enumerable.Range(0,entities.length).Select(i=>entities.getDyn(i)).OfType<dc.en.inter.Exit>()
                    .Single(e=>e.__uid==uid && !e.destroyed);
                watched=run.GetMethod("CommitExit",S) ?? throw new MissingMethodException("Shared Loot exit boundary");
                timerHooks.Patch(watched,prefix:new HarmonyMethod(typeof(CoreQaExtras),nameof(ObservedCommit)));
                doorMap=MemoryMappedFile.CreateNew(name,8);
                touched=new EventWaitHandle(false,EventResetMode.ManualReset,name+".contact");
            }
            else
            {
                doorMap=MemoryMappedFile.OpenExisting(name);
                touched=EventWaitHandle.OpenExisting(name+".contact");
            }
            doorTime=doorMap.CreateViewAccessor(0,8);
            if (role=="client")
            {
                watched=run.Assembly.GetType("TwinCells.Modes.SharedLoot.LootChannel+Transactions",true).GetMethod("Request",I);
                timerHooks.Patch(watched,prefix:new HarmonyMethod(typeof(CoreQaExtras),nameof(ContactStart)),
                    postfix:new HarmonyMethod(typeof(CoreQaExtras),nameof(ContactAccepted)));
            }
        }
        catch { CloseDoor(); throw; }
    }

    static void ContactStart(string __0,out long __state) =>
        __state=doorOccurrence==__0 && armedExit==null ? Stopwatch.GetTimestamp() : 0;
    static void ContactAccepted(long __state,bool __result)
    {
        if (__state==0 || !__result || touched==null || touched.WaitOne(0)) return;
        doorTime.Write(0,__state); touched.Set();
    }

    static void ObservedCommit()
    {
        if (dispatchedAt!=0 && committedAt==0) committedAt=Stopwatch.GetTimestamp();
    }

    void TickDoor(long now)
    {
        if (doorMap==null) return;
        try
        {
            if (committedAt!=0)
            {
                Logger.Information("[CoreQaExtras] door commit contact={Contact} dispatch={Dispatch} commit={Commit} frequency={Frequency} id={Id:l}",
                    doorTime.ReadInt64(0),dispatchedAt,committedAt,Stopwatch.Frequency,doorOccurrence);
                CloseDoor(); return;
            }
            if (!LootPermission() || Environment.TickCount64>=expiry || armedHero.destroyed ||
                armedLevel.HashlinkPointer!=armedHero._level?.HashlinkPointer ||
                dc.pr.Game.Class.ME?.hero?.HashlinkPointer!=armedHero.HashlinkPointer ||
                armedExit!=null && (armedExit.destroyed || armedExit._level?.HashlinkPointer!=armedHero._level?.HashlinkPointer))
            { CloseDoor(); return; }
            if (dispatchedAt!=0 || !touched.WaitOne(0)) return;
            if (armedExit==null) { CloseDoor(); return; }
            long contact=doorTime.ReadInt64(0);
            if (now-contact < (long)delayMs*Stopwatch.Frequency/1000) return;
            var exit=armedExit; var hero=armedHero; string id=doorOccurrence;
            long dispatch=dispatchedAt=Stopwatch.GetTimestamp();
            exit.onActivate(hero,false);
            Logger.Information("[CoreQaExtras] door contact={Contact} dispatch={Dispatch} frequency={Frequency} id={Id:l} exit={Uid}",
                contact,dispatch,Stopwatch.Frequency,id,exit.__uid);
        }
        catch(Exception ex) { CloseDoor(); Logger.Warning("[CoreQaExtras] door timer failed {Reason:l}",ex.GetBaseException().Message); }
    }

    static void ConfirmEquipmentChoice(int slot)
    {
        var menus = dc.ui.Process.Class.ALL;
        for (int i=0; menus != null && i<menus.length; i++)
        {
            if (menus.getDyn(i) is not dc.ui.Process menu || menu.destroyed) continue;
            var source = menu switch { dc.ui.ReplaceSingleItem s => s.source, dc.ui.ReplaceItem r => r.source,
                dc.ui.ReplaceItemWithDual d => d.source, _ => null };
            if (source is not dc.en.inter.ItemDrop drop || drop.destroyed || drop.__uid!=pendingUid ||
                drop.HashlinkPointer!=pendingActor || drop._level?.HashlinkPointer!=pendingLevel) continue;
            switch (menu)
            {
                case dc.ui.ReplaceItem replace:
                    var selected=slot==0 ? replace.liDesc : replace.riDesc;
                    if (selected?.ii==null) throw new InvalidOperationException("Requested slot has no item descriptor");
                    replace.select(selected,false); replace.onValidate(); break;
                case dc.ui.ReplaceItemWithDual dual:
                    var side=slot==0 ? dual.liDesc : dual.riDesc;
                    if (side?.ii==null) throw new InvalidOperationException("Requested dual slot has no item descriptor");
                    dual.select(side,false); dual.onValidate(); break;
                case dc.ui.ReplaceSingleItem single:
                    if (single.oldItem==null) throw new InvalidOperationException("Single slot has no outgoing item");
                    single.onValidate(); break;
            }
            if (!drop.destroyed && !menu.destroyed)
                throw new InvalidOperationException("Native menu has not accepted this choice yet");
            pendingActor=pendingLevel=IntPtr.Zero;
            return;
        }
        throw new InvalidOperationException("Equipment menu is not open for this occurrence");
    }

    public void OnFrameUpdate(double dt)
    {
        if (root == null) return;
        var now = Stopwatch.GetTimestamp();
        ClearExpiredRefusal();
        TickDoor(now);
        TickB11();
        if (now < nextPoll) return;
        nextPoll = now + Stopwatch.Frequency / 10;
        if (pendingActor!=IntPtr.Zero && dc.pr.Game.Class.ME?.curLevel?.HashlinkPointer!=pendingLevel)
        {
            pendingActor=pendingLevel=IntPtr.Zero;
            pendingId=null;
        }
        var path = Path.Combine(root, "request.json");
        if (!File.Exists(path)) return;
        JObject request;
        try { request = JObject.Parse(File.ReadAllText(path)); } catch { return; }
        if ((int?)request["processId"] != Environment.ProcessId || (long?)request["processStartTicks"] != Born) { File.Delete(path); return; }
        var id = (string)request["id"];
        if (id == last) return;
        last = id;
        File.Delete(path);
        var result = new JObject { ["id"] = id, ["ok"] = true, ["processId"] = Environment.ProcessId, ["processStartTicks"] = Born };
        try
        {
            switch ((string)request["action"])
            {
                case "identity": result["fixture"] = Identity(); break;
                case "save-digest": result["fixture"] = SaveDigest(); break;
                case "save-quit": result["fixture"] = SaveQuit(); break;
                case "harmony-owners": result["fixture"] = HarmonyOwners(); break;
                case "title-continue": result["fixture"] = TitleContinue(); break;
                case "pair-refuse-next-continue": result["fixture"]=ArmRefusedContinue(request); break;
                case "loot-replay-ready": result["fixture"] = LootAction("ReplayReady"); break;
                case "loot-late-ready": result["fixture"] = LootAction("ReplayLateReady"); break;
                case "loot-drop-pair": result["fixture"] = LootAction("OverflowBurst", 2); break;
                case "loot-drop-cells": case "loot-drop-gems": case "loot-kill-mob":
                case "loot-open-chest": case "loot-pick-equipment": case "loot-choose-slot": case "loot-watch-contact": case "loot-exit-after-contact":
                    result["fixture"] = WorldAction(request);
                    Logger.Information("[CoreQaExtras] action={Action:l} role={Role:l} x={X} y={Y}",
                        (string)request["action"],(string)request["role"],(int)result["fixture"]["x"],(int)result["fixture"]["y"]);
                    break;
                case "loot-observe-floor":
                    RequireOwnedAuditCopy();
                    if (Environment.GetEnvironmentVariable("TC_QA_SHARED_LOOT") != "1")
                        throw new InvalidOperationException("Shared loot QA permission required");
                    var role = (string)request["role"];
                    if (role != "host" && role != "client") throw new ArgumentException("Expected role");
                    var ids = (request["ids"] as JArray)?.Values<string>().ToArray() ?? Array.Empty<string>();
                    var run = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "TwinCells")
                        .GetType("TwinCells.Modes.SharedLoot.SharedLootRun", true);
                    var observe = run.GetMethod("ObserveFloor", S) ?? throw new MissingMethodException("ObserveFloor");
                    var snapshot=JObject.Parse((string)observe.Invoke(null,new object[]{role == "host",(int)request["x"],(int)request["y"],ids}));
                    snapshot["equipment"]=FloorEquipment(run,ids,(int)request["x"],(int)request["y"]);
                    result["fixture"]=snapshot;
                    break;
                case "loot-overflow-burst":
                    int count = (int?)request["count"] ?? 0;
                    if (count != 256 && count != 257) throw new ArgumentOutOfRangeException("count");
                    result["fixture"] = LootAction("OverflowBurst", count); break;
                default:
                    RequestB11(request, result);
                    if (result["fixture"] == null) throw new InvalidOperationException("Unknown CoreQaExtras action");
                    break;
            }
        }
        catch (Exception ex) { result["ok"] = false; result["error"] = ex.GetBaseException().ToString(); }
        var tmp = Path.Combine(root, "response." + id + ".tmp");
        File.WriteAllText(tmp, result.ToString());
        File.Move(tmp, Path.Combine(root, "response." + id + ".json"), true);
    }
}
