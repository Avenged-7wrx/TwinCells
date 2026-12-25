// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using dc.tool;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;

// B11 W13. The mod consumes the remote count and chooses the transition and offset.
// Detach only the host input, cached graph, local game fields and native transition.
public static class BossRuneReload
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly Harmony Hooks = new("tc.tests.boss-rune-reload");
    static readonly Type Sync = typeof(GameDataSync);
    static readonly Dictionary<object, Dictionary<string, object>> Heap = new(ReferenceEqualityComparer.Instance);
    static readonly dc._Main Main = Blank<dc._Main>();
    static readonly _LevelTransition Transition = Blank<_LevelTransition>();
    static readonly Room Flask = Blank<Room>(), Other = Blank<Room>();
    static readonly ArrayObj Bucket = Blank<ArrayObj>();
    static readonly SwitchBossRune Altar = Blank<SwitchBossRune>();
    static bool hasAltar, failProbe;
    static int lookup, failures;
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static T Get<T>(object instance, string name) =>
        Heap.TryGetValue(instance, out var fields) && fields.TryGetValue(name, out var value) ? (T)value : default!;
    static void Set<T>(object instance, T value, string name)
    {
        if (!Heap.TryGetValue(instance, out var fields)) Heap[instance] = fields = new();
        fields[name] = value!;
    }
    static IEnumerable<CodeInstruction> Access(MethodBase __originalMethod)
    {
        var m = (MethodInfo)__originalMethod;
        bool read = m.Name.StartsWith("get_");
        yield return new(OpCodes.Ldarg_0);
        if (!read) yield return new(OpCodes.Ldarg_1);
        yield return new(OpCodes.Ldstr, m.Name[4..]);
        yield return new(OpCodes.Call, typeof(BossRuneReload).GetMethod(read ? nameof(Get) : nameof(Set), Any)!
            .MakeGenericMethod(read ? m.ReturnType : m.GetParameters()[0].ParameterType));
        yield return new(OpCodes.Ret);
    }
    static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
            foreach (var m in type.GetProperty(name, Any)!.GetAccessors(true))
                Hooks.Patch(AccessTools.GetDeclaredMember(m), transpiler: new HarmonyMethod(typeof(BossRuneReload), nameof(Access)));
    }
    static void Patch(Type type, string name, string handler) =>
        Hooks.Patch(AccessTools.GetDeclaredMember(type.GetMethod(name, Any)!), new HarmonyMethod(typeof(BossRuneReload), handler));
    static bool GameClass(ref dc._Main __result) { __result = Main; return false; }
    static bool TransitionClass(ref _LevelTransition __result) { __result = Transition; return false; }
    static bool RuneClass(ref _SwitchBossRune __result) { __result = Blank<_SwitchBossRune>(); return false; }
    static bool Ordinal(ref int __result) { __result = 307; return false; }
    static bool Index(int __0, ref object? __result)
    {
        lookup = __0;
        __result = hasAltar && __0 == 11020 ? Bucket : null;
        return false;
    }
    static bool At(ArrayObj __instance,int __0, ref object? __result)
    {
        if(failProbe) throw new InvalidOperationException("detached room accessor");
        __result = __instance == Bucket ? (__0 == 0 ? Altar : null) : Get<object[]>(__instance,"list")[__0];
        return false;
    }
    static bool SetPos(Hero __instance,int __0,int __1)
    {
        __instance.cx=__0; __instance.cy=__1;
        return false;
    }
    static dc.String Name(string name) { dc.String word = null!; Text(name,ref word); return word; }
    static ArrayObj ListOf(params object[] entries)
    {
        var a = Blank<ArrayObj>(); a.length=entries.Length; Set(a,entries,"list"); return a;
    }
    static bool RoomAt(int __0, int __1, ref Room __result)
    {
        __result = (__0, __1) == (Altar.cx, Altar.cy) ? Flask : Other;
        return false;
    }
    static bool Text(string __0, ref dc.String __result)
    { __result = Blank<dc.String>(); Set(__result, __0, "text"); return false; }
    static bool Show(object __instance, ref string __result) { __result = Get<string>(__instance, "text"); return false; }
    static bool Activate(dc.User __instance, int __0) { __instance.bossRuneActivated = __0; return false; }
    static bool Cells(dc.User __instance, ref int __result) { __result = __instance.bossRuneActivated; return false; }
    static bool Cached(ref bool __result) { __result = true; return false; }
    static bool Skip() => false;

    public static int Run(NetNode client)
    {
        Fields(typeof(dc.Entity), "cx", "cy", "_level", "lastStablePt");
        Fields(typeof(Level), "entitiesByClass", "map", "lastHeroCX", "lastHeroCY");
        Fields(typeof(LevelMap), "id", "collisions", "wid", "hei", "rooms");
        Fields(typeof(Room), "x", "y", "wid", "hei", "rType", "markers");
        Fields(typeof(Marker),"cx","cy","width","height","kind","customId");
        Fields(typeof(ArrayBytes_Int),"bytes");
        Fields(typeof(CPoint),"cx","cy");
        Fields(typeof(Game),"hero","curLevel");
        Fields(typeof(LevelTransition),"heroPosAfterBossRuneReload");
        Patch(typeof(Hero),"setPosCase",nameof(SetPos));
        Fields(typeof(ArrayBase), "length");
        Fields(typeof(dc._Main), "ME");
        Fields(typeof(dc.Main), "user");
        Fields(typeof(dc.User), "bossRuneActivated", "game");
        Fields(typeof(_LevelTransition), "reloadAfterBossRuneModif");
        Patch(typeof(dc.Main), "get_Class", nameof(GameClass));
        Patch(typeof(LevelTransition), "get_Class", nameof(TransitionClass));
        Patch(typeof(SwitchBossRune), "get_Class", nameof(RuneClass));
        Patch(typeof(_SwitchBossRune), "get___clid", nameof(Ordinal));
        Patch(typeof(dc.haxe.ds.IntMap), "get", nameof(Index));
        Patch(typeof(ArrayObj), "getDyn", nameof(At));
        Patch(typeof(LevelMap), "getRoomAt", nameof(RoomAt));
        Patch(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Text));
        Patch(typeof(HaxeProxyBase), "ToString", nameof(Show));
        Patch(typeof(dc.User), "br_setActivated", nameof(Activate));
        Patch(typeof(dc.User), "br_numActivated", nameof(Cells));
        Patch(Sync, "HasRemoteLevelGraphCached", nameof(Cached));
        Patch(Sync, "CaptureOriginalUserData", nameof(Skip));
        Patch(typeof(ModEntry), "PrepareAndDisposeRemoteKingsForBossCellReload", nameof(Skip));
        Patch(typeof(LobbySession), "NotifyClientLaunchPrerequisiteProgress", nameof(Skip));
        Patch(typeof(ModEntry), "IsLocalPlayerDowned", nameof(Skip));

        const string id = "PrisonStart";
        Main.ME = Blank<dc.Main>();
        var user = Main.ME.user = Blank<dc.User>();
        var guest = ModEntry.me = Blank<Hero>();
        var level = guest._level = Blank<Level>();
        level.entitiesByClass = Blank<dc.haxe.ds.IntMap>();
        level.map = Blank<LevelMap>();
        dc.String levelName = null!;
        Text(id, ref levelName);
        level.map.id = levelName;
        Flask.x = 24; Flask.y = 31; Altar.cx = 28; Altar.cy = 35; Bucket.length = 1;
        Other.x = 90; Other.y = 12;
        var reasons = (IDictionary)Sync.GetField("_pendingLevelReloadReasons", Any)!.GetValue(null)!;
        var reason = Sync.GetNestedType("LevelReloadReason", Any)!;
        var trigger = Sync.GetMethod("TryTriggerLevelReload", Any)!;
        int calls = 0;
        (int x, int y) offset = default;
        Transition.reloadAfterBossRuneModif = new HlFunc<LevelTransition, dc.String, int, int>((name, x, y) => {
            if (name.ToString() != id) throw new Exception("wrong reload level");
            calls++;
            offset = (x, y);
            // #9966 stores the CPoint. #9938:90-110 adds it to the new FlaskRoom.
            if (hasAltar) { guest.cx = Flask.x + x; guest.cy = Flask.y + y; }
            return null!;
        });
        void Row(bool change, bool altar)
        {
            hasAltar = altar;
            guest.cx = 97; guest.cy = 17;
            calls = lookup = 0;
            offset = default;
            string kind = change ? "BossRuneChanged" : "GraphUpdated";
            reasons[id] = Enum.Parse(reason, kind);
            trigger.Invoke(null, new object[] { id });
            bool ok = calls == 1 && user.bossRuneActivated == 4 && (!altar || lookup == 11020) &&
                (altar ? (guest.cx, guest.cy) == (97, 17) : offset == (7, 5));
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} W13 {kind} altar={altar} key={lookup} BC={user.bossRuneActivated} calls={calls} offset={offset} guest=({guest.cx},{guest.cy})");
        }
        if (!client.IsAlive || client.IsHost) throw new Exception("missing guest");
        user.bossRuneActivated = 1;
        GameDataSync.ReceiveBossRune("1");
        GameDataSync.ReceiveBossRune("4");
        Row(true, true);
        Row(false, true);
        Sync.GetMethod("ResetLevelReloadState", Any)!.Invoke(null, null);
        user.bossRuneActivated = 1;
        Row(true, false);
        Row(false, false);

        var load = typeof(ModEntry).GetMethod("Hook_LoadMainLevel",Any)!
            .CreateDelegate<Hook_Game.hook_loadMainLevel>(Blank<ModEntry>());
        var game=Blank<Game>();
        game.hero=guest;
        // #9966 returns the cinematic immediately. Main.fadeIn schedules the load
        // independently. The load replaces BOTH the room objects and lastStablePt.
        LevelTransition pending=null!;
        Transition.reloadAfterBossRuneModif = new HlFunc<LevelTransition,dc.String,int,int>((name,x,y)=>{
            pending=Blank<LevelTransition>();
            var pos=pending.heroPosAfterBossRuneReload=Blank<CPoint>();
            pos.cx=x; pos.cy=y;
            return pending;
        });
        void Landing(string label,int before,int after,int x,int y,bool keep=false,bool altar=true,bool flask=true,bool slow=false)
        {
            var reset=Sync.GetMethod("ResetLevelReloadState",Any)!;
            reset.Invoke(null,null);
            user.bossRuneActivated=before;
            bool change=before!=after;
            if(change) GameDataSync.ReceiveBossRune(after.ToString());
            game.curLevel=guest._level=level;
            hasAltar=true; Altar.cx=28; Altar.cy=35;
            guest.cx=x; guest.cy=y;
            pending=null!;
            reasons[id]=Enum.Parse(reason,change?"BossRuneChanged":"GraphUpdated");
            trigger.Invoke(null,new object[]{id});
            if(pending==null) throw new Exception($"missing transition {label}");
            const int w=300,h=160;
            var flags=new int[w*h];
            // A realistic new entrance and switch, a shifted FlaskRoom, and
            // outside/rock/no floor/low ceiling where the guest had stood.
            void Ground(int a,int b) => flags[(b+1)*w+a]=1;
            Ground(44,40); Ground(12,21);
            if(keep || label=="Ceiling") Ground(x,y);
            if(label=="Ceiling") flags[(y-1)*w+x]=1;
            if(label=="Rock") flags[y*w+x]=1;
            if(label is "Shifted" or "FlaskMoves") Ground(x+16,y+5);
            if(label=="Lift") flags[(y+1)*w+x]=291;
            if(label=="BlockedAltar") for(int yBlock=36;yBlock<=40;yBlock++) flags[yBlock*w+44]=1;
            var pinned=GCHandle.Alloc(flags,GCHandleType.Pinned);
            try
            {
                var room=Blank<Room>(); room.rType=Name("FlaskRoom"); room.x=40; room.y=36; room.wid=12; room.hei=9;
                var entrance=Blank<Room>(); entrance.rType=Name("Entrance"); entrance.x=7; entrance.y=18;
                var marker=Blank<Marker>(); marker.kind=Name("SpecialEquipment");
                marker.cx=4; marker.cy=1; marker.width=2; marker.height=3;
                if(label=="Tube")
                {
                    entrance.rType=Name("TubeEntrance");
                    marker.kind=Name("UsableBody"); marker.customId=Name("main");
                    marker.cx=5; marker.cy=3;
                }
                if(label=="Alcove")
                {
                    var alcove=Blank<Marker>(); alcove.kind=Name("FlaskAlcove"); alcove.cx=4; alcove.cy=4;
                    room.markers=ListOf(alcove);
                }
                entrance.markers=ListOf(marker);
                var dest=Blank<Level>(); dest.map=Blank<LevelMap>();
                dest.entitiesByClass=Blank<dc.haxe.ds.IntMap>();
                var map=dest.map; map.wid=w; map.hei=h; map.id=levelName;
                map.rooms=flask? ListOf(entrance,room):ListOf(entrance);
                map.collisions=Blank<ArrayBytes_Int>(); map.collisions.length=flags.Length;
                map.collisions.bytes=pinned.AddrOfPinnedObject();
                void Native(Game g,LevelTransition c,dc.String word,Ref<bool> save,int? seed)
                {
                    if(slow) reset.Invoke(null,null); // no old request, timer or level state survives the delayed callback
                    game.curLevel=guest._level=dest;
                    hasAltar=altar; Altar.cx=44; Altar.cy=40;
                    if(label=="Entrance") { dest.lastHeroCX=12; dest.lastHeroCY=21; }
                    guest.setPosCase(dest.lastHeroCX,dest.lastHeroCY,null,null);
                    var p=guest.lastStablePt=Blank<CPoint>(); p.cx=guest.cx; p.cy=guest.cy; // #665
                }
                failProbe = label == "ProbeThrows";
                try { load(Native,game,pending,levelName,Ref<bool>.Null,null); } // #9938:17
                catch (Exception) when (failProbe)
                {
                    failures++;
                    Console.WriteLine("FAIL C4 ProbeThrows refused native load");
                    return;
                }
                finally { failProbe=false; }
                var offsetPoint=pending.heroPosAfterBossRuneReload;
                if(flask && offsetPoint!=null) guest.setPosCase(room.x+offsetPoint.cx,room.y+offsetPoint.cy,null,null); // :110
                var placed=(guest.cx,guest.cy);
                var stable=(guest.lastStablePt.cx,guest.lastStablePt.cy);
                bool free=guest.cx>=0 && guest.cx<w && guest.cy>0 && guest.cy<h-1 &&
                    flags[guest.cy*w+guest.cx]==0 && flags[(guest.cy-1)*w+guest.cx]==0 && flags[(guest.cy+1)*w+guest.cx]==1;
                if(!free) guest.setPosCase(stable.Item1,stable.Item2,null,null); // unsafe rescue target in the probe
                var expected=label is "FlaskMoves" or "ProbeThrows" ? (x+16,y+5) : keep?(x,y):(altar && label!="BlockedAltar" || label=="Alcove")?(44,40):(12,21);
                bool ok=label=="ProbeThrows" ? placed==expected && stable==(0,0) : free && placed==expected && stable==expected && user.bossRuneActivated==after;
                if(!ok) failures++;
                Console.WriteLine($"{(ok?"PASS":"FAIL")} C4 {label} {before}->{after} start=({x},{y}) beforeRescue={placed} stable={stable} end=({guest.cx},{guest.cy})");
            }
            finally { pinned.Free(); }
        }
        Landing("Outside",3,4,307,55);
        Landing("Slow",4,3,270,169,slow:true);
        Landing("Rock",4,0,241,131);
        Landing("NoFloor",3,4,228,152);
        Landing("Shifted",4,3,170,70,true);
        Landing("Ceiling",4,4,130,53);
        Landing("Lift",4,4,196,86);
        Landing("BlockedAltar",3,4,99,36);
        Landing("Entrance",4,0,268,180,altar:false);
        Landing("Marker",4,4,307,55,altar:false,flask:false);
        Landing("Tube",4,0,307,55,altar:false);
        Landing("Alcove",3,4,307,55,altar:false,slow:true);
        Landing("GraphFree",4,4,210,90,true,false,false,true);
        Landing("FlaskMoves",3,4,29,35,true,slow:true);
        Landing("OffsetBlocked",4,3,29,35,true);
        Landing("ProbeThrows",3,4,29,35,true);
        return failures;
    }
}
