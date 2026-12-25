using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.tool.hero;
using dc.tool.mainSkills.blackboards;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;
using File = System.IO.File;
using Path = System.IO.Path;
using String = dc.String;
using Bytes = dc.haxe.io.Bytes;
using Serializer = dc.hxbit.Serializer;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

// Real game-proxy types, real built capture/restore/slot hooks. Only the HashLink heap, VM calls
// and hxbit reference table are supplied by the fixture. The wire image below is a fixture codec.
public static partial class PairNativeFixture
{
    static readonly Harmony Hooks=new("TwinCells.Offline.Pair");
    static readonly BindingFlags All=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static readonly ConditionalWeakTable<object,Dictionary<string,object>> Memory=new();
    static readonly ConditionalWeakTable<ArrayObj,List<object>> Elements=new();
    static readonly List<IntPtr> Buffers=new();
    static int next, checks;
    static string root;
    static Game nativeGame;
    static dc.Entity legacyFocus;
    static T Blank<T>() where T:class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    public static T Get<T>(object target,string key) => Memory.GetOrCreateValue(target).TryGetValue(key,out var v) && v!=null?(T)v:default;
    public static void Set<T>(object target,T value,string key) => Memory.GetOrCreateValue(target)[key]=value;
    internal static KeyValuePair<string,object>[] Slots(object target) => Memory.GetOrCreateValue(target).Where(s=>s.Key!="pointer").OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray();
    static void Check(bool yes,string message) { if(!yes)throw new Exception(message); checks++; Console.WriteLine("PASS pair-native "+message); }

    public static IEnumerable<CodeInstruction> PropertyBody(MethodBase __originalMethod)
    {
        var m=(MethodInfo)__originalMethod; bool get=m.Name.StartsWith("get_");
        var type=get?m.ReturnType:m.GetParameters()[0].ParameterType;
        yield return new(OpCodes.Ldarg_0);
        if(!get)yield return new(OpCodes.Ldarg_1);
        yield return new(OpCodes.Ldstr,m.Name.Substring(4));
        yield return new(OpCodes.Call,typeof(PairNativeFixture).GetMethod(get?nameof(Get):nameof(Set)).MakeGenericMethod(type));
        yield return new(OpCodes.Ret);
    }
    static void Properties(Type type,string names)
    {
        foreach(string name in names.Split(' '))
        foreach(var method in type.GetMethods(All).Where(m=>(m.Name=="get_"+name && m.GetParameters().Length==0) ||
            (m.Name=="set_"+name && m.GetParameters().Length==1 && m.ReturnType==typeof(void))))
        {
            try { Hooks.Patch(method,transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(PropertyBody))); }
            catch(Exception ex){throw new Exception("Fixture field "+type+"."+method+" "+method.MetadataToken,ex);}
        }
    }
    static dc.ui.TierSelect openScroll;
    public static bool WindowsClass(ref dc.ui._Process __result){__result=Blank<dc.ui._Process>();return false;}
    public static bool OpenWindows(ref ArrayObj __result){__result=VmList();if(openScroll!=null)__result.push(openScroll);return false;}
    static void Stub(MethodBase method,string handler)
    {
        if(method==null)throw new MissingMethodException("fixture target for "+handler);
        try { Hooks.Patch(method,new HarmonyMethod(typeof(PairNativeFixture),handler)); }
        catch(Exception ex) { throw new Exception("Fixture binding "+method.DeclaringType+"."+method.Name+" -> "+handler,ex); }
    }
    static void Stub(Type t,string name,string handler) => Stub(t.GetMethod(name,All) ?? throw new MissingMethodException(t.FullName,name),handler);
    public static bool Skip()=>false;
    public static bool Root(ref string __result){__result=root;return false;}
    public static bool Pointer(object __instance,ref IntPtr __result)
    {
        int value=Get<int>(__instance,"pointer");
        if(value==0)Set(__instance,value=++next,"pointer");
        __result=new IntPtr(value);return false;
    }
    public static String Text(string value){var s=Blank<String>();Set(s,value,"text");Set(s,value.Length,"length");return s;}
    public static bool MakeText(string __0,ref String __result){__result=Text(__0);return false;}
    public static bool ShowText(object __instance,ref string __result){__result=Get<string>(__instance,"text");return false;}
    // VM-created lists have storage. The bare proxy constructor (Skip) never runs #6263.
    public static ArrayObj VmList()
    {
        var list=Blank<ArrayObj>();
        Elements.Add(list,new());
        return list;
    }
    static List<object> Backing(ArrayObj list) => Elements.TryGetValue(list,out var items) ? items :
        throw new InvalidDataException("ArrayObj has no VM backing (#52:2)");
    public static bool Push(ArrayObj __instance,object __0,ref int __result)
    {var items=Backing(__instance);items.Add(__0);__result=__instance.length=items.Count;return false;}
    public static bool RemoveElement(ArrayObj __instance,object __0,ref bool __result)
    {
        var items=Backing(__instance);
        __result=items.Remove(__0); __instance.length=items.Count; return false;
    }
    public static bool At(ArrayObj __instance,int __0,ref object __result){__result=Backing(__instance)[__0];return false;}
    public static bool VmArray(ref ArrayDyn __result)
    {
        __result=Blank<ArrayDyn>(); __result.array=VmList();
        return false;
    }
    public static bool PushBacked(ArrayObj __instance,object __0,ref int __result) => Push(__instance,__0,ref __result);
    public static bool InitInventory(Inventory __instance){__instance.items=VmList();return false;}
    public static bool Board(HeroMainSkillsManager __instance,ref MainSkillBlackBoard __result)
    {__result=(HealBlackBoard)__instance.blackBoards.getDyn(0);return false;}
    public static bool ItemClass(ref dc.tool._InventItem __result){__result=Blank<dc.tool._InventItem>();return false;}
    public static bool GameClass(ref dc.pr._Game __result){__result=Blank<dc.pr._Game>();return false;}
    public static bool CurrentGame(ref Game __result){__result=nativeGame;return false;}
    public static bool SaveableFocus(dc.Entity __instance,ref bool __result)
    {__result=!Get<bool>(__instance,"runtime-only");return false;}
    public static bool FixtureType(ref dc._Type __result){__result=Blank<dc._Type>();return false;}
    public static bool DropClass(ref dc.en.inter._ItemDrop __result){__result=Blank<dc.en.inter._ItemDrop>();return false;}
    static readonly HlFunc<object,dc.hl.Class> EmptyDrop=_=>
    {
        // The VM returns an untyped object. Register its proxy so AsHaxe can use the real lookup.
        var raw=Blank<HashlinkObject>();
        typeof(HashlinkObj).GetField("dataLock",All).SetValue(raw,new ReaderWriterLockSlim());
        var drop=Blank<dc.en.inter.ItemDrop>();
        typeof(HashlinkObj).GetField("<HashlinkPointer>k__BackingField",All).SetValue(raw,drop.HashlinkPointer);
        typeof(HaxeProxyBase).GetField("<HashlinkObj>k__BackingField",All).SetValue(drop,raw);
        typeof(HashlinkObj).GetField("extraData",All).SetValue(raw,drop);
        return raw;
    };
    public static bool EmptyInstance(ref HlFunc<object,dc.hl.Class> __result){__result=EmptyDrop;return false;}
    public static bool Wrap(HaxeProxyBase __instance,ref Serializable __result)
    {__result=Blank<Serializable>();Set(__result,(HaxeObject)__instance,"object");Set(__result,__instance.HashlinkPointer.ToInt32(),"__uid");return false;}
    public static bool Unwrap(HaxeVirtual __instance,ref HaxeObject __result){__result=Get<HaxeObject>(__instance,"object");return false;}
    static Dictionary<int,Serializable> Table(dc.haxe.ds.IntMap map)=>
        Tables.GetOrCreateValue(map);
    static readonly ConditionalWeakTable<dc.haxe.ds.IntMap,Dictionary<int,Serializable>> Tables=new();
    public static bool MapSet(dc.haxe.ds.IntMap __instance,int __0,object __1){Table(__instance)[__0]=(Serializable)__1;return false;}
    public static bool MapGet(dc.haxe.ds.IntMap __instance,int __0,ref object __result){__result=Table(__instance).GetValueOrDefault(__0);return false;}
    public static bool SchemaFields(HaxeObject __0,ref IEnumerable<(string Edge,object Value)> __result)
    {
        __result=PairPinnedGraph.Names(__0.GetType().FullName.Substring(3)).Distinct()
            .Select(name=>("."+name,Get<object>(__0,name)));
        return false;
    }
    public static IEnumerable<KeyValuePair<int,Serializable>> MapValues(Serializer s)=>Table(s.refs);
    public static bool Edge(Serializer s,HaxeObject obj,out int anchor)
    {
        anchor=0;
#if !BASELINE
        if(s==null && NativeHeroBody.SharedGuard==null)return false;
        Serializable v=null;Wrap(obj,ref v);
        NativeHeroBody.Reference((_,__)=>{},s,v);
        if(s!=null && Table(s.refs).ContainsKey(v.__uid)){anchor=v.__uid;return true;}
#endif
        return false;
    }
    public static object Anchor(Serializer s,int id)=>Get<HaxeObject>(Table(s.refs)[id],"object");
    public static void Decoded(Serializer s,HaxeObject obj)
    {
        Serializable v=null;Wrap(obj,ref v);Table(s.refs)[-v.__uid]=v;
    }
    public static bool SaveBody(Hero __instance,Serializer __0)
    {
        var focus=__instance.focused;
        try
        {
            // Reproduce the legacy writer's focus edge through the same fixture codec.
            if (legacyFocus!=null) __instance.focused=legacyFocus;
            __0.refs=Blank<dc.haxe.ds.IntMap>();
            Set(__0,PairPinnedGraph.Encode(new object[]{__instance},__0,true),"body");
            return false;
        }
        finally { __instance.focused=focus; }
    }
    public static bool LoadBody(Hero __instance,Serializer __0)
    {var bytes=Get<byte[]>(__0,"body");PairPinnedGraph.Decode(bytes,1,__0,__instance);__0.inPos=bytes.Length;return false;}
    public static bool AddRoot(Serializer __instance,Serializable __0)
    {
        var items=Get<List<InventItem>>(__instance,"roots")??new List<InventItem>();
        items.Add((InventItem)Get<HaxeObject>(__0,"object"));Set(__instance,items,"roots");return false;
    }
    static Bytes Blob(byte[] data)
    {
        var bytes=Blank<Bytes>(); var ptr=Marshal.AllocHGlobal(data.Length); Buffers.Add(ptr);
        Marshal.Copy(data,0,ptr,data.Length);bytes.b=ptr;bytes.length=data.Length;return bytes;
    }
    public static bool Allocate(byte[] __0,ref Bytes __result){__result=Blob(__0);return false;}
    // A compact item graph fixture with ordered roots, equipped slots and cross-root references.
    public static bool EndSave(Serializer __instance,ref Bytes __result)
    {
        var roots=Get<List<InventItem>>(__instance,"roots")??new();
        var nodes=new List<InventItem>(roots.Distinct<InventItem>(ReferenceEqualityComparer.Instance));
        int Index(InventItem x) {if(x==null)return -1;int i=nodes.FindIndex(n=>ReferenceEquals(n,x));if(i>=0)return i;nodes.Add(x);return nodes.Count-1;}
        using var output=new MemoryStream();using var w=new BinaryWriter(output);
        w.Write(roots.Count);foreach(var x in roots)w.Write(Index(x));
        for(int i=0;i<nodes.Count;i++){var n=nodes[i];w.Write(n.posID);w.Write(n.ammo);w.Write(n._itemLevel);w.Write(Index(n.pairedItem));w.Write(Index(n.altItem));}
        __result=Blob(output.ToArray());return false;
    }
    public static bool BeginLoad(Serializer __instance,Bytes __0)
    {
        using var reader=new BinaryReader(new MemoryStream(NativeHero.CopyBytes(__0,1048576)));
        int count=reader.ReadInt32();
        var roots=Enumerable.Range(0,count).Select(_=>reader.ReadInt32()).ToArray();
        var nodes=new List<InventItem>();var links=new List<(int,int)>();
        while(reader.BaseStream.Position<reader.BaseStream.Length)
        {
            var n=Blank<InventItem>();n.posID=reader.ReadInt32();n.ammo=reader.ReadInt32();n._itemLevel=reader.ReadInt32();
            links.Add((reader.ReadInt32(),reader.ReadInt32()));nodes.Add(n);
        }
        for(int i=0;i<nodes.Count;i++){var (p,a)=links[i];if(p>=0)nodes[i].pairedItem=nodes[p];if(a>=0)nodes[i].altItem=nodes[a];}
        Set(__instance,new Queue<InventItem>(roots.Select(i=>nodes[i])),"decoded");__instance.inPos=__0.length;return false;
    }
    public static bool GetRoot(Serializer __instance,ref object __result){__result=Get<Queue<InventItem>>(__instance,"decoded").Dequeue();return false;}
    public static Bytes FinishBytes(Serializer self,Ref<int> ignored) { if(Get<byte[]>(self,"body") is {} b)return Blob(b); Bytes result=null; EndSave(self,ref result);return result; }
    public static void StartBytes(Serializer self,Bytes bytes,Ref<int> ignored) => BeginLoad(self,bytes);
    public static void StartBody(Serializer self,Bytes bytes,Ref<int> ignored)
    {self.refs=Blank<dc.haxe.ds.IntMap>();Set(self,NativeHero.CopyBytes(bytes,PairStore.HeroLimit),"body");}
    public static IEnumerable<CodeInstruction> CodecCalls(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo refs && refs.DeclaringType.Name=="NativeHeroBody" && refs.Name=="References")
                instruction.operand=typeof(PairNativeFixture).GetMethod(nameof(MapValues));
            if(instruction.operand is MethodInfo m && m.DeclaringType==typeof(Serializer) &&
                (m.Name=="beginLoad" || m.Name=="endSave"))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=typeof(PairNativeFixture).GetMethod(m.Name=="beginLoad"?
                    (__originalMethod.DeclaringType.Name=="NativeHeroBody"?nameof(StartBody):nameof(StartBytes)):nameof(FinishBytes));
            }
            yield return instruction;
        }
    }
    public static bool Perma(GameData __instance,ref int __result){__result=++__instance.itemPermaId;return false;}
    public static bool Sync(GameData __instance,Game __0,String __1)
    {
        var h=__0.hero;
        __instance.inventory=h.inventory; __instance.blueprints=h.blueprints; __instance.cells=h.cells;
        __instance.healings=((HealBlackBoard)h.mainSkillsManager.blackBoards.getDyn(0)).healings;
        __instance.life=h.life;__instance.maxLife=h.maxLife;__instance.tacticTier=h.tacticTier;__instance.brutalityTier=h.brutalityTier;
        __instance.survivalTier=h.survivalTier;__instance.curseCounter=h.curseCounter;__instance.mainLevel=__1;return false;
    }

    // The pinned VM reads the MoneyN power from CDB (#5562).
    public static bool Reserve(ItemMetaManager __instance,ref int __result)
    { __result=Get<int>(__instance,"reserve"); return false; }

    static void Install()
    {
        Properties(typeof(Game),"data user hero curLevel subLevels");
        Properties(typeof(Level),"map game entities isSubLevel isSecret __uid teamHero teamMob teamProp");
        Properties(typeof(dc.level.LevelMap),"infos id seed wid hei rooms initDone");
        Properties(typeof(dc.User),"itemMeta userStats bossRuneActivated mainGame mainGameData userId deathCells deathMoney deathItem heroSkin heroHeadSkin");
        Properties(typeof(TitleScreen),"user");
        Properties(typeof(ItemMetaManager),"itemProgress permanentItems _user");
        Stub(typeof(dc.User),"onReload",nameof(Skip));Stub(typeof(ItemMetaManager),"onReload",nameof(Skip));Properties(typeof(ItemProgress),"investedCells unlocked");
        Properties(typeof(dc.UserStats),"runs runsCompleted");
        Stub(typeof(ItemMetaManager).GetMethod("getDeathMoneyRetrieval",new[]{typeof(int).MakeByRefType()}),nameof(Reserve));
        Properties(typeof(GameData),"money mainLevel cells healings life maxLife tacticTier brutalityTier survivalTier curseCounter inventory blueprints itemPermaId gameSeed curRunId isCustom _twitchMode heroInfection infectionTier legendaryMobBonus legendaryAltarBonus trapHitCount killCount maxKillCount corruptedHealingKillCount debt perkResetCount sUser");
        Properties(typeof(Hero),"inventory blueprints cells curseCounter mainSkillsManager goldCombo curRally focused sideKicks entitiesLinked activeSkillsManager");
        Properties(typeof(HeroActiveSkillsManager),"activeSkills passivePowers");Properties(typeof(HeroActiveSkill),"entities");
        // Class globals live in the VM. The empty-instance stub below ignores its argument.
        Stub(typeof(HaxeProxy.Runtime.Internals.HaxeProxyHelper),"GetGlobal",nameof(Skip));
        Properties(typeof(Team),"members");
        Properties(typeof(Mob),"threatList aTarget nemesisTarget revealer");
        Properties(typeof(MobThreat),"e");
        Properties(typeof(HeroMainSkillsManager),"blackBoards"); Properties(typeof(Serializable),"__uid");
        Properties(typeof(dc.Entity),"life maxLife tacticTier brutalityTier survivalTier _team _level parent cx cy lastHitHero lastUniqId __uid cd");
        Properties(typeof(dc.Viewport),"tracked"); Properties(typeof(dc.Power),"owner item");
        Properties(typeof(dc.en.Pet),"target item"); Properties(typeof(dc.en.Active),"item"); Properties(typeof(dc.en.Bullet),"itemAmmoRef");
        Properties(typeof(dc.en.loot.Ammo),"item"); Properties(typeof(dc.en.TombstoneEntity),"weaponItem");
        Properties(typeof(HealBlackBoard),"healings");
        Properties(typeof(Inventory),"items nbWeapons nbActives");
        Properties(typeof(InventItem),"posID ammo _itemLevel permanentId pairedItem altItem");
        Properties(typeof(Serializer),"remapObjs inPos refs");Properties(typeof(Bytes),"b length");
        Properties(typeof(ArrayBase),"length");
        Stub(typeof(HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Stub(typeof(HaxeProxyBase),"ToString",nameof(ShowText));Stub(typeof(ModCore.Utilities.StringUtils),"AsHaxeString",nameof(MakeText));
        Properties(typeof(ArrayDyn),"array");
        Stub(typeof(ModCore.Utilities.ArrayUtils),"CreateDyn",nameof(VmArray));
        Stub(typeof(ArrayObj).GetConstructors()[0],nameof(Skip));Properties(typeof(Level),"savedEntities powers");Stub(typeof(ArrayObj),"remove",nameof(RemoveElement));Stub(typeof(ArrayObj),"push",nameof(Push));Stub(typeof(ArrayObj),"getDyn",nameof(At));
        Stub(typeof(Inventory).GetConstructors()[0],nameof(InitInventory));
        Stub(typeof(HealBlackBoard),"get_Class",nameof(Skip));Stub(typeof(HeroMainSkillsManager),"getBlackBoard",nameof(Board));
        Stub(typeof(InventItem),"get_Class",nameof(ItemClass));Stub(typeof(dc.tool._InventItem),"get___clid",nameof(Skip));
        Stub(typeof(dc.Type),"get_Class",nameof(FixtureType));
        Stub(typeof(dc._Type),"get_createEmptyInstance",nameof(EmptyInstance));
        Stub(typeof(dc.en.inter.ItemDrop),"get_Class",nameof(DropClass));
        Stub(typeof(HaxeProxyBase).GetMethods(All).Single(m=>m.Name=="ToVirtual" && m.IsGenericMethod).MakeGenericMethod(typeof(Serializable)),nameof(Wrap));
        Stub(typeof(Serializer).GetConstructors()[0],nameof(Skip));Stub(typeof(dc.haxe.ds.ObjectMap).GetConstructors()[0],nameof(Skip));
        Stub(typeof(dc.haxe.ds.IntMap).GetConstructors()[0],nameof(Skip));Stub(typeof(dc.haxe.ds.IntMap),"get",nameof(MapGet));
        Stub(typeof(Serializer),"beginSave",nameof(Skip));Stub(typeof(Serializer),"addKnownRef",nameof(AddRoot));
#if !BASELINE
        Stub(typeof(Hero),"serialize",nameof(SaveBody));Stub(typeof(Hero),"unserialize",nameof(LoadBody));
        Stub(typeof(HaxeVirtual).GetMethods(All).First(m=>m.DeclaringType==typeof(HaxeVirtual)&&m.Name=="AsObject").MakeGenericMethod(typeof(HaxeObject)),nameof(Unwrap));
        Stub(typeof(dc.haxe.ds.IntMap),"set",nameof(MapSet));
#endif
        Stub(typeof(Serializer),"endLoad",nameof(Skip));Stub(typeof(Serializer),"getRef",nameof(GetRoot));Stub(typeof(Serializer),"remap",nameof(Skip));
        Stub(typeof(NativeHero),"NativeBytes",nameof(Allocate));Stub(typeof(GameData),"getNextItemPermanentId",nameof(Perma));
        Stub(typeof(Hero).GetMethods().Single(m=>m.Name=="onEquipedItemsChange"&&m.GetParameters()[0].ParameterType.IsByRef),nameof(Skip));
        Stub(typeof(Hero),"updateLifeBar",nameof(Skip));Stub(typeof(GameData),"sync",nameof(Sync));
        Stub(typeof(Game),"get_Class",nameof(GameClass));Stub(typeof(dc.pr._Game),"get_ME",nameof(CurrentGame));
        Stub(typeof(MUser),"GetSaveRootPath",nameof(Root));Stub(typeof(LobbySession),"GetSaveRootPath",nameof(Root));
        foreach(var name in new[]{"Pack","Unpack"})
        {
            Hooks.Patch(typeof(NativeHero).GetMethod(name,All),transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(CodecCalls)));
#if !BASELINE
            Hooks.Patch(typeof(NativeHeroBody).GetMethod(name,All),transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(CodecCalls)));
#endif
        }
#if !BASELINE
        Hooks.Patch(typeof(NativeHeroBody).GetMethod("ReadContext",All),transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(CodecCalls)));
        Stub(typeof(PairRefTrace),"Fields",nameof(SchemaFields));
#endif
    }

    static dc.User CustomFixtureTryLoad()
    {
        return PairNativeIO.TryLoad(() =>
        {
            customOrigCalls++;
            var s=PairMode.Current;
            var get=typeof(PairNativeIO).GetMethod("Get",All).CreateDelegate<Hook__File.hook_getBytes>();
            var bytes=get(_=>throw new Exception("custom preview escaped to slot"),Text(s.Prefix+PairStore.World));
            return PairNativeIO.ReadSave(x=>ParseFile(x,true),bytes);
        });
    }

    static int customOrigCalls;

    public static IEnumerable<CodeInstruction> ReplaceOneNativeTryLoad(IEnumerable<CodeInstruction> instructions)
    {
        var ops = instructions.ToList();
        var index = ops.FindIndex(i => i.operand is MethodInfo m && m.Name == "get_Class" && m.DeclaringType == typeof(Save));
        if (index < 0 ||
            ops[index + 1].operand is not MethodInfo getter || getter.Name != "get_tryLoad" ||
            ops[index + 2].operand is not MethodInfo invoke || invoke.Name != "Invoke")
            throw new Exception("Custom Mode native call site moved");
        ops[index].opcode = OpCodes.Call;
        ops[index].operand = typeof(PairNativeFixture).GetMethod(nameof(CustomFixtureTryLoad), All);
        ops[index + 1].opcode = ops[index + 2].opcode = OpCodes.Nop;
        ops[index + 1].operand = ops[index + 2].operand = null;
        return ops;
    }

    static void CheckCustomModeProfileRoute(PairSession session, dc.User fixtureProfile)
    {
        var route = typeof(LobbySession).GetMethod(nameof(LobbySession.EnsureCustomModeScreenUser), All);
        Hooks.Patch(route, transpiler: new HarmonyMethod(typeof(PairNativeFixture), nameof(ReplaceOneNativeTryLoad)));
        session.Reconcile(session.Revision);
        var armed = session.ProfileLaunch || session.NeedsRestore;
        var saved = session.Content(PairStore.World) != null;
        var screen=Blank<TitleScreen>();
        bool prepared;
        try { prepared=LobbySession.EnsureCustomModeScreenUser(screen); }
        finally { Hooks.Unpatch(route,HarmonyPatchType.Transpiler,Hooks.Id); }
        Check(session.Host && saved && !armed && prepared && customOrigCalls==1 && screen.user.itemMeta!=null &&
            screen.user.mainGame==null && screen.user.mainGameData==null && screen.user.userId==fixtureProfile.userId &&
            !File.Exists(Path.Combine(session.Store.Root,"loading-v2")), "existing pair Custom Mode prepared the bound owner's profile with one verified native read");
        var calls=0;
        try { PairNativeIO.TryLoad(()=>{calls++;return screen.user;}); } catch(InvalidOperationException) {}
        Check(calls==0 && !session.NeedsRestore && !session.ProfileLaunch,"Custom Mode releases read scope and leaves direct native launch disarmed");
    }

    static PersonalProfile FixtureProfile(int marker) =>
        new(marker + 100, marker * 7, marker + 1, "Item"+marker, "Skin"+marker, "Head"+marker);

    static void CheckPersonalFields(Game game,int marker,string role)
    {
        var d=game.data;
        Check(NativeProjection.Profile(game.user)==FixtureProfile(marker) && d.infectionTier==marker &&
            d.trapHitCount==marker+1 && d.killCount==marker+2 && d.maxKillCount==marker+3 &&
            d.corruptedHealingKillCount==marker+4 && d.debt==marker*31 && d.perkResetCount==marker+5,
            role+" restored six profile fields and seven personal counters");
        Check(d.legendaryMobBonus==0.25 && d.legendaryAltarBonus==0.5 &&
            !(0.11571900 < 0.02+0.15*d.legendaryAltarBonus) && !(0.01768762 < 0.01+0.02*d.legendaryMobBonus),
            role+" shared legendary thresholds: seed 9 skips altar, seed 331 skips mob");
    }

    static Game Player(int marker)
    {
        var g=Blank<Game>();g.user=Blank<dc.User>();g.data=Blank<GameData>();g.hero=Blank<Hero>();var h=g.hero;
        g.user.mainGame=g;g.user.mainGameData=g.data;g.data.mainLevel=Text("PrisonCourtyard");g.data.gameSeed=17;g.data.curRunId=4;
        g.user.bossRuneActivated=2;g.user.userStats=Blank<dc.UserStats>();g.user.userStats.runs=4;g.user.itemMeta=Blank<ItemMetaManager>();
        var p=Blank<ItemProgress>();p.investedCells=8;p.unlocked=true;g.user.itemMeta.itemProgress=VmList();g.user.itemMeta.itemProgress.push(p);
        h.mainSkillsManager=Blank<HeroMainSkillsManager>();var heal=Blank<HealBlackBoard>();heal.healings=marker;
        h.mainSkillsManager.blackBoards=VmList();h.mainSkillsManager.blackBoards.push(heal);
        h.inventory=new Inventory{nbWeapons=2,nbActives=3};var left=Blank<InventItem>();var right=Blank<InventItem>();
        left.posID=0;right.posID=1;left.ammo=marker+1;right.ammo=marker+8;left._itemLevel=marker;right._itemLevel=marker+3;
        left.pairedItem=right;right.pairedItem=left;left.altItem=right;h.inventory.items.push(left);h.inventory.items.push(right);
        h.blueprints=VmList();h.blueprints.push(Text("Plan"+marker));h.cells=marker*11;h.life=marker+10;h.maxLife=marker+100;
        h.tacticTier=marker;h.brutalityTier=marker+1;h.survivalTier=marker+2;h.curseCounter=marker+3;g.data.money=100*marker;
        h.goldCombo=marker*17;h.curRally=marker*0.25;g.data.heroInfection=marker*0.5;g.data.infectionTier=marker;
        var profile=FixtureProfile(marker);
        g.user.userId=profile.UserId;g.user.deathMoney=profile.DeathMoney;g.user.deathCells=profile.DeathCells;
        g.user.deathItem=Text(profile.DeathItem);g.user.heroSkin=Text(profile.Skin);g.user.heroHeadSkin=Text(profile.HeadSkin);
        g.data.legendaryMobBonus=marker*0.125;g.data.legendaryAltarBonus=marker*0.25;g.data.trapHitCount=marker+1;
        g.data.killCount=marker+2;g.data.maxKillCount=marker+3;g.data.corruptedHealingKillCount=marker+4;
        g.data.debt=marker*31;g.data.perkResetCount=marker+5;
        g.data.sync(g,g.data.mainLevel);
        return g;
    }

    public static void Run(string directory)
    {
        root=Path.Combine(directory,"save-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { Install(); Replay(); }
        finally { foreach(var p in Buffers)Marshal.FreeHGlobal(p); }
        Console.WriteLine("PAIR NATIVE FIXTURES PASS checks="+checks);
    }

    static byte[] NativeFile(dc.User user,bool dataOnly) => NativeFile(user,dataOnly,out _);
#if !BASELINE
    // Pinned SaveManager.GetModdedSavePath does not go through tool.File. Deliberately
    // don't create the parent here: DCCM's File.WriteAllText doesn't either.
    static string ModdedPath()
    {
        var store=new DirectoryInfo(PairMode.Current.Store.Root);
        string slot=LobbySession.Hook__Save_fileName(_=>Text("user_0.dat"),null).ToString();
        return Path.Combine(store.Parent.Parent.Parent.Parent.FullName,Path.ChangeExtension(slot,".modded.json"));
    }
    static string modDocument="{\"ExampleMod\":{\"progress\":17}}";
    static string loadedDocument;
    public static void WriteModded()=>File.WriteAllText(ModdedPath(),modDocument);
#endif
    static byte[] NativeFile(dc.User user,bool dataOnly,out PairPinnedWriter.Payload[] bodies)
    {
        using var buffer=new MemoryStream();using var w=new BinaryWriter(buffer);
        // The native instance bytes go through File.saveBytes into user_0.dat. The
        // following detached-heap sections reconstruct aliases for the offline loader.
        bodies=PairPinnedWriter.Bodies(user,dataOnly);
        w.Write(bodies.Length);
        foreach(var body in bodies) { w.Write(body.Name); w.Write(body.Bytes.Length); w.Write(body.Bytes); }
        void Chunk(params object[] roots)
        {
            var bytes=PairPinnedGraph.Encode(roots);w.Write(bytes.Length);w.Write(bytes);
        }
        Chunk(user);
        Chunk(dataOnly?null:(object)user.mainGame);
        Chunk(user.mainGameData?.sUser??user,user.mainGameData);
#if !BASELINE
        if (PairMode.Bound!=null && NativeProjection.Writing)
            WriteModded();
#endif
        return buffer.ToArray();
    }
    static dc.User ParseFile(Bytes bytes,bool shared)
    {
        using var r=new BinaryReader(new MemoryStream(NativeHero.CopyBytes(bytes,PairStore.WorldLimit)));
        var bodies=Enumerable.Range(0,r.ReadInt32()).Select(_=>new PairPinnedWriter.Payload(r.ReadString(),
            r.ReadBytes(r.ReadInt32()))).ToArray();
        object[] Chunk(int count)=>PairPinnedGraph.Decode(r.ReadBytes(r.ReadInt32()),count,shared:shared);
        var u=(dc.User)Chunk(1)[0];u.mainGame=(Game)Chunk(1)[0];var backup=Chunk(2);
        u.mainGameData=(GameData)backup[1];if(u.mainGameData!=null)u.mainGameData.sUser=(dc.User)backup[0];
        if(u.mainGame!=null)u.mainGame.user=u;
        if(shared && u.mainGameData!=null && u.mainGameData.inventory?.items==null)
            throw new InvalidDataException("Pinned GameData.onReload would dereference a missing neutral inventory before returning User");
        if(r.BaseStream.Position!=r.BaseStream.Length ||
            !PairPinnedWriter.Equal(bodies,PairPinnedWriter.Bodies(u,emptyHero:shared)))
            throw new InvalidDataException("Persisted native instance bytes disagree with the restored fixture heap");
        return u;
    }

    static bool SameHero(HeroRecord expected,HeroRecord actual)
    {
#if BASELINE
        return expected.Encode().SequenceEqual(actual.Encode());
#else
        byte[] Body(HeroRecord r)
        {
            var h=(Hero)PairPinnedGraph.Decode(r.Fields.Body.Hxbit,1)[0];
            for(int i=0;i<h.inventory.items.length;i++)((InventItem)h.inventory.items.getDyn(i)).permanentId=i+1;
            return PairPinnedGraph.Encode(new object[]{h},privateBody:true);
        }
        var sameBody=Body(expected).SequenceEqual(Body(actual));
        var comparable=actual with {Fields=actual.Fields with {Body=expected.Fields.Body}};
        var sameFields=JsonSerializer.Serialize(comparable.Fields)==JsonSerializer.Serialize(expected.Fields);
        return sameBody && sameFields && comparable.Profile==expected.Profile;
#endif
    }

#if !BASELINE
    static dc.Entity LinkWorld(Game game)
    {
        var level=game.curLevel=Blank<Level>();level.map=Blank<dc.level.LevelMap>();level.map.id=Text("PrisonCourtyard");
        level.game=game;level.entities=VmList();game.hero._level=level;level.entities.push(game.hero);
        var actor=Blank<dc.Entity>();actor._level=level;actor.lastUniqId=175;actor.__uid=456;level.entities.push(actor);
        game.hero.lastHitHero=game.hero;
        return actor;
    }

    // Mirrors the B9 PrisonStart/Ossuary folders: the hero and floor own the same team,
    // with an opposing team and saved actors. A revived guest can still cite the prior floor.
    static void Populated(Game game,string name,int seed)
    {
        LinkWorld(game);
        var level=game.curLevel;
        level.map.id=game.data.mainLevel=Text(name);level.map.seed=seed;
        Set(level,level.entities,"savedEntities");
        var allies=Blank<Team>();var mobs=Blank<Team>();var props=Blank<Team>();
        Set(level,allies,"teamHero");Set(level,mobs,"teamMob");Set(level,props,"teamProp");
        game.hero._team=allies;
        var zombie=Blank<dc.en.mob.Zombie>();zombie._level=level;zombie._team=mobs;zombie.__uid=902;zombie.lastUniqId=175;
        level.entities.push(zombie);
        ArrayObj List(params object[] entries){var a=VmList();foreach(var e in entries)a.push(e);return a;}
        Set(allies,List(game.hero),"members");Set(allies,List(mobs),"opposingTeams");
        Set(mobs,List(zombie),"members");Set(mobs,List(allies),"opposingTeams");
    }

    static void CheckBackup(PlayerId a,PlayerId b)
    {
        PairMode.Request();var s=PairMode.Bind(root+"-backup",new(a,b),true);
        var world=Guid.NewGuid().ToString("N");s.SetWorld(world);
        var host=Player(2);var guest=Player(5);LinkWorld(host);LinkWorld(guest);nativeGame=host;
        guest.hero.parent=guest.curLevel.entities.getDyn(1) as dc.Entity;
        var peer=NativeHero.Capture(b,guest);
        Check(peer.Fields.Body.Anchors.Select(x=>x.Kind).OrderBy(x=>x).SequenceEqual(new[]{"actor","level","self"}),
            "native Hero edges to world, target and self captured as references");
        var put=typeof(PairNativeIO).GetMethod("Put",All).CreateDelegate<Hook__File.hook_saveBytes>();
        PairNativeIO.Save((u,only)=>put((_,__)=>throw new Exception("native fallback"),Text(s.Prefix+PairStore.World),Blob(NativeFile(u,only))),host.user,true);
        s.ConfirmPeer(b,world,4,17,s.PendingChallenge.Value,peer.Encode());s.Flush();var rev=s.Revision;PairMode.Leave();
        PairMode.Request();s=PairMode.Bind(root+"-backup",new(b,a),true);s.Reconcile(rev);s.BeginContinue();
        var bytes=Blob(s.Content(PairStore.World));
        var user=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),bytes));
        Check(user.mainGame==null && user.mainGameData.cells==55 && user.mainGameData.money==500 &&
            user.mainGameData.heroInfection==2.5 && user.mainGameData.legendaryAltarBonus==0.5 && user.mainGameData.legendaryMobBonus==0.25,"data-only native backup personalized before game construction");
        var loaded=Player(2);loaded.user=user;loaded.data=user.mainGameData;
        var target=LinkWorld(loaded);
        var wrong=Player(2);
        try {PairNativeIO.RestoreReady(wrong,wrong.hero);throw new Exception("wrong ready hero accepted");}catch(InvalidDataException){}
        PairNativeIO.InitHero(h=>Check(h.goldCombo==85 && ReferenceEquals(h._level,loaded.curLevel) &&
            ReferenceEquals(h.parent,target) && ReferenceEquals(h.lastHitHero,h),"B's full body and shared references rebound before native init"),loaded.hero);
        PairNativeIO.RestoreReady(loaded,loaded.hero);
        Check(!s.NeedsRestore && loaded.data.debt==155 && loaded.hero.cells==55,"data-only generation restored and disarmed");
        PairMode.Leave();
    }
#endif

#if !BASELINE
    public static void CapturedHeads(string scratch,string generation)
    {
        var header=File.ReadAllBytes(Path.Combine(generation,"manifest.json"));
        var manifest=JsonSerializer.Deserialize<PairManifest>(header);
        var hash=Path.GetFileName(generation);
        var names=Directory.GetFiles(generation,"hero-lan-*.json").Select(Path.GetFileName).Order().ToArray();
        Check(names.Length==2,"two archived seat records");
        var ids=names.Select(n=>PlayerId.Lan(Guid.ParseExact(n.Substring(9,32),"N"))).ToArray();
        var files=new Dictionary<string,byte[]>();
        foreach(var name in names.Concat(new[]{PairStore.World,"user_0.modded.json"}))
            files.Add(name,File.ReadAllBytes(Path.Combine(generation,name)));
        var floors=new HashSet<string>();
        foreach(int i in new[]{0,1})
        {
            PairMode.Request();
            try
            {
                var s=PairMode.Bind(Path.Combine(scratch,"archive-seat-"+i),new(ids[i],ids[1-i]),i==0);
                s.Import(new(hash,manifest,header,files));
                s.Reconcile(hash); // adopt the incoming copy
                s.Reconcile(hash); // peer acknowledges the now-identical head
                s.BeginContinue();
                var hero=s.LoadingHero();
                Check(hero.Player==ids[i].Value && s.Store.Head.Hash==hash && s.Content(PairStore.World).SequenceEqual(files[PairStore.World]) &&
                    s.Store.Head.Files["user_0.modded.json"].SequenceEqual(files["user_0.modded.json"]),"archived local record, world and DCCM sidecar");
                var f=hero.Fields;var anchors=f.Body.Anchors.Where(a=>a.Level!=null).Select(a=>a.Level).Distinct().ToArray();
                foreach(var name in anchors)floors.Add(name);
                Console.WriteLine($"ARCHIVED seat={i} level={manifest.Summary.Level} generation={manifest.Generation} money={f.Money} cells={f.Cells} actorEdges={f.Body.Anchors.Length} bodyFloors={string.Join(",",anchors)} worldBytes={files[PairStore.World].Length}");
                s.Store.FinishLoad();
            }
            finally {PairMode.Leave();}
        }
        Check(manifest.Summary.Level=="Ossuary" && floors.Contains("Ossuary") && floors.Contains("PrisonStart"),
            "archived Ossuary backup has seat links to different floors");
    }

    private static bool smokeRussian;
    private static Hook__Save.hook_save smokeSave;
    private static Hook__Save.orig_save smokeWriter;
    private static readonly List<string> smokeNotices=new();
    private sealed class SmokeLog : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines=new();
        public void Emit(Serilog.Events.LogEvent e)
        {
            string line=e.RenderMessage();Lines.Add(line);
            if(line.Contains("refused",StringComparison.OrdinalIgnoreCase)) Console.WriteLine(line);
        }
    }
    public static bool SmokeLanguage(ref bool __result){__result=smokeRussian;return false;}
    public static bool SmokeTitle(ref TitleScreen __result){__result=Blank<TitleScreen>();return false;}
    public static bool SmokeText(string __0,ref string __result){__result=__0;return false;}
    public static bool SmokeNotice(string __0){smokeNotices.Add(__0);return false;}
    public static bool SmokeSaveClass(ref dc.tool._Save __result){__result=Blank<dc.tool._Save>();return false;}
    public static bool SmokeNativeSave(ref HlAction<dc.User,bool> __result){__result=(u,d)=>smokeSave(smokeWriter,u,d);return false;}
    private static bool smokeRefuse; // User.prepareSave: a scene or a popup is open
    public static bool SmokePrepare(ref bool __result){__result=!smokeRefuse;return false;}
    private static readonly dc.Main smokeWaiting=Blank<dc.Main>();
    public static bool SmokeWaitingMain(ref dc.Main __result){__result=smokeWaiting;return false;}
    private static Func<dc.User> smokeLoad;
    public static bool SmokeLoad(ref HlFunc<dc.User> __result){__result=()=>smokeLoad?.Invoke();return false;}
    public static bool SmokeLocal(ref string __0,ref string __1,ref bool __result){__0="world";__1="OK";__result=true;return false;}
    static bool smokeAlone;
    public static bool SmokeRemotes(ref List<NetNode.RemoteUserSnapshot> __0,ref bool __result)
    {__0=smokeAlone?new():new(){new(2,"Guest")};__result=!smokeAlone;return false;}
    public static bool SmokeAlive(ref bool __result){__result=true;return false;}
    static bool inPairWorld;
    static int titleCalls;
    public static bool SmokeInRun(ref bool __result){__result=inPairWorld;return false;}
    public static bool SmokeExit(){titleCalls++;inPairWorld=false;return false;}
    public static bool SmokeMainClass(ref dc._Main __result){__result=Blank<dc._Main>();return false;}
    public static bool SmokeMain(ref dc.Main __result){__result=Blank<dc.Main>();return false;}
    public static bool SmokeWrite(ref bool __result)
    {smokeSave(smokeWriter,nativeGame.user,false);__result=true;return false;}

    // This driver runs each production edge on the delivered DLL. Only VM primitives, transport
    // observations and the final text renderer are replaced. No game, sockets or profile are used.
    // B8/B10 use a synthetic network boundary. Only the peer ACK is a
    // stand-in. Exercise real request coalescing, capture, proof checking,
    // native projection and both cold loads. TxSave drives the real ACK.
    static readonly Type smokeLoot = typeof(TwinCells.Modes.SharedLoot.SharedLootRun);
    static PairLootProof smokeProof;
    internal static bool SmokeFrozen(PairLootProof __0, ref bool __result)
    { __result=smokeProof!=null && smokeProof==__0; return false; }
    static object SmokeRun(string world)
    {
        var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);
        typeof(NetNode).GetField("_role",All).SetValue(node,NetRole.Host);
        LobbySession.NetRef=node;
        var run=Activator.CreateInstance(smokeLoot,All,null,new object[]{node,world},null);
        smokeLoot.GetField("current",All).SetValue(null,run);
        return run;
    }
    static void FreezeSmoke(object run,byte[] guest,int bank)
    {
        smokeProof=new(Guid.NewGuid(),PairFiles.Hash(guest));
        smokeLoot.GetField("capturing",All).SetValue(run,smokeProof);
        smokeLoot.GetField("component",All).SetValue(run,new PairSharedLoot(1,17,bank));
        smokeLoot.GetField("retrying",All).SetValue(run,true);
    }

    public static void SmokeRegressions(string directory)
    {
        root=Path.Combine(directory,"smoke-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var errors=new List<string>();
        void Row(string id,Action body)
        {
            try {body(); Console.WriteLine("B8 PASS "+id);}
            catch(Exception e){errors.Add(id);Console.WriteLine("B8 FAIL "+id+" "+e.GetBaseException());}
            finally
            {
                smokeProof=null;
                smokeLoot.GetField("current",All).SetValue(null,null);
                TwinCells.Difficulty.CoopDifficultyHooks.Session.EndRun("fixture");
                PairMode.Leave(); LobbySession.NetRef=null;
            }
        }
        void Must(bool ok,string detail){if(!ok)throw new Exception(detail);}
        var l=typeof(LobbySession);
        void Call(Type t,string name,params object[] args)=>t.GetMethod(name,All).Invoke(null,args);
        void Field(Type t,string name,object value)=>t.GetField(name,All).SetValue(null,value);
        var ui=typeof(DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI);
        var hud=typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI);
        var panel=(System.Collections.IList)ui.GetField("PendingInfos",All).GetValue(null);
        var buttons=(System.Collections.IList)ui.GetField("PendingButtons",All).GetValue(null);
        string[] Status()
        {
            Call(typeof(LobbyUi),"Capture");
            var lines=(string[])typeof(LobbyUi).GetField("_statusLines",All)?.GetValue(null)??Array.Empty<string>();
            if(lines.Length>0)
            {
                var layout=UiLayout.Compute(640d,384d,new[]{3,3},0,lines.Length);
                Must(layout.Y(384)>=layout.Y(layout.Hint.Y+layout.Hint.H) &&
                    layout.Y(384+(lines.Length-1)*18+UiLayout.SizeHint*UiLayout.LineFactor)<=384,"status rows overflow or overlap hint");
            }
            return lines;
        }
        const string expectedRu="Идентификаторы совпадают или имеют разный тип";
        try
        {
            Install();Properties(typeof(dc.Main),"user waitToSave");
            Stub(typeof(dc.User),"prepareSave",nameof(SmokePrepare));
            Stub(smokeLoot,"IsFrozen",nameof(SmokeFrozen));
            Stub(typeof(Hero),"hudSetMoney",nameof(Skip));
            var log=new SmokeLog();
            using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
            LobbySession._log=logger;
            Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",nameof(SmokeLanguage));
            Stub(hud,"PushSystemMessage",nameof(SmokeNotice));
            Stub(typeof(dc.tool.Save),"get_Class",nameof(SmokeSaveClass));
            Stub(typeof(dc.tool._Save),"get_save",nameof(SmokeNativeSave));
            Stub(typeof(dc.tool._Save),"get_tryLoad",nameof(SmokeLoad));
            Stub(l,"GetTitleScreen",nameof(SmokeTitle));
            Stub(typeof(TitleScreen),"clearMenu",nameof(Skip));
            Stub(l,"GetIsMainMenu",nameof(Skip));Stub(l,"SetIsMainMenu",nameof(Skip));
            Stub(l,"UiBegin",nameof(Skip));Stub(l,"UiCommit",nameof(Skip));
            typeof(ModCore.Module<ModCore.Modules.GetText>).GetField("instance",All).SetValue(null,Blank<ModCore.Modules.GetText>());
            Stub(typeof(ModCore.Modules.GetText).GetMethod("GetString",All,null,new[]{typeof(string)},null),nameof(SmokeText));
            Stub(l,"PublishLobbyDifficulty",nameof(Skip));
            Stub(l,"DrawHostDifficulty",nameof(Skip));
            Stub(l,"AllPlayersReady",nameof(Skip));
            var entry=Blank<ModEntry>();
            typeof(ModCore.Module).GetField("<Logger>k__BackingField",All).SetValue(entry,logger);
            smokeSave=typeof(ModEntry).GetMethod("Hook__Save_save",All).CreateDelegate<Hook__Save.hook_save>(entry);
            var pairType=typeof(PairNativeIO);
            var open=(pairType.GetMethod("GameHook",All)??pairType.GetMethod("GetGame",All)).CreateDelegate<dc.Hook_Main.hook_getGame>();
            var put=(pairType.GetMethod("PutHook",All)??pairType.GetMethod("Put",All)).CreateDelegate<Hook__File.hook_saveBytes>();
            Row("B12-guide-unsaved-focus",()=>{
                PairMode.Request();PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),false);
                Stub(typeof(dc.Entity),"shouldSave",nameof(SaveableFocus));
                try
                {
                    var game=nativeGame=Player(2);var saved=LinkWorld(game);var runtime=Blank<dc.Entity>();
                    Set(runtime,true,"runtime-only");
                    var save=typeof(ModEntry).GetMethod("SaveWorld",All).CreateDelegate<Hook__Save.hook_save>(entry);
                    void GuestSave() => save((_,__)=>throw new Exception("guest wrote the host world"),game.user,true);
                    game.hero.focused=runtime;GuestSave();
                    Must(game.hero.focused==null,"runtime-only focus survived the native save boundary");
                    game.hero.focused=saved;GuestSave();
                    Must(game.hero.focused==saved,"native save cleared a saveable focus");
                    var focusRule=typeof(NativeHeroBody).GetMethod("FocusForSave",All).CreateDelegate<Func<dc.Entity,bool,dc.Entity>>();
                    Must(focusRule(runtime,false)==null && focusRule(saved,false)==saved && focusRule(null,false)==null,
                        "world-save focus policy should keep only saveable focus");
                    var captured=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),game);
                    Must(game.hero.focused==saved && captured.Fields.Body.Anchors.All(a=>a.Kind!="actor"),
                        "personal capture anchored saveable focus or changed live focus");
                    game.hero.focused=runtime;
                    captured=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),game);
                    Must(game.hero.focused==runtime && captured.Fields.Body.Anchors.All(a=>a.Kind!="actor"),
                        "personal capture stored runtime-only focus or changed live focus");
                }
                finally { Hooks.Unpatch(typeof(dc.Entity).GetMethod("shouldSave",All),HarmonyPatchType.Prefix,Hooks.Id); }
            });
            Row("B11-native-world-edges",()=>{
                Properties(typeof(dc.ui.TierSelect),"hero controller tiers curTierId");Properties(typeof(dc.ui.TierInfo),"ii");Properties(typeof(dc.Entity),"oldLife bonusLife");Properties(typeof(dc.libs.Process),"destroyed");
                Stub(typeof(dc.ui.Process),"get_Class",nameof(WindowsClass));Stub(typeof(dc.ui._Process),"get_ALL",nameof(OpenWindows));Stub(typeof(dc.en.Hero),"computeTiers",nameof(Skip));
                var local=PlayerId.Lan(Guid.NewGuid());var peer=PlayerId.Lan(Guid.NewGuid());
                PairMode.Request();var pair=PairMode.Bind(root,new(local,peer),true);
                var world=Guid.NewGuid().ToString("N"); pair.SetWorld(world);
                var game=nativeGame=Player(2);Populated(game,"PrisonStart",9);
                var floor=game.curLevel;var ghost=Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>();
                var mob=(Mob)floor.entities.getDyn(2);var gear=(InventItem)game.hero.inventory.items.getDyn(0);
                var pet=Blank<dc.en.Pet>(); var turret=Blank<dc.en.Active>();var bullet=Blank<dc.en.Bullet>();
                var power=Blank<dc.Power>(); var camera=Blank<dc.Viewport>();var threat=Blank<MobThreat>();
                ArrayObj List(params object[] entries){var a=VmList();foreach(var e in entries)a.push(e);return a;}
                foreach(var e in new dc.Entity[]{pet,turret,bullet,ghost}){ e._level=floor; e.__uid=e.HashlinkPointer.ToInt32(); e.lastUniqId=e.__uid; floor.entities.push(e); }
                var room=Blank<dc.level.Room>(); Set(room,floor.map,"map");Set(floor.map,List(room),"rooms");
                var companion=Blank<dc.en.mob.AmazonBrutal>();companion._level=floor;Set(companion,room,"currentBossRoom");
                var point=Blank<CPoint>();Set(game.hero,point,"lastStablePt");Set(mob,point,"lastStablePt");
                game.hero.sideKicks=List(pet,ghost);game.hero.entitiesLinked=List(turret,ghost,companion);
                floor.teamHero.members.push(ghost); mob.aTarget=ghost; threat.e=ghost; mob.threatList=List(threat);
                power.item=pet.item=turret.item=bullet.itemAmmoRef=gear; power.owner=game.hero;camera.tracked=pet.target=ghost;
                var timers=Blank<Cooldown>();Set(timers,List(Blank<dc.tool._Cooldown.CdInst>()),"cdList");Set(power,timers,"cd"); // $Power.__constructor__ #4318
                var skills=Blank<HeroActiveSkillsManager>();Set(skills,List(power),"passivePowers");Set(game.hero,skills,"activeSkillsManager");
                var powers=List(power);Set(floor,powers,"powers");Set(floor,camera,"viewport");
                var itemOwners=new List<(Type Type,string Field,int ActorId)>();
                foreach(var (type,slot) in PairPinnedGraph.SerializedObjectSlots("tool.InventItem")
                    .Where(s=>typeof(dc.Entity).IsAssignableFrom(s.Owner) || typeof(dc.Power).IsAssignableFrom(s.Owner)))
                {
                    var owner=RuntimeHelpers.GetUninitializedObject(type);
                    Set(owner,gear,slot);
                    int actorId=0;
                    if(owner is dc.Entity actor)
                    {
                        actor._level=floor; actorId=actor.__uid=actor.lastUniqId=actor.HashlinkPointer.ToInt32();
                        floor.entities.push(actor);
                    }
                    else powers.push(owner);
                    itemOwners.Add((type,slot,actorId));
                }
                var guest=Player(5); Populated(guest,"PrisonStart",9);
                ModEntry.clients[0]=ghost;
                void Save()=>PairNativeIO.Save((u,d)=>put((_,__)=>throw new Exception("manual write"),Text(pair.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,false);
                try
                {
                    // The hero chooses the colour of a scroll. His body is packed again behind the world, because the two share his gear.
                    var tier=Blank<dc.ui.TierInfo>();tier.ii=Blank<InventItem>();tier.ii.ammo=71;tier.ii.posID=-1;
                    openScroll=Blank<dc.ui.TierSelect>();openScroll.hero=game.hero;openScroll.controller=Blank<ControllerAccess>();openScroll.tiers=List(tier);openScroll.curTierId=0;
                    int things=game.hero.inventory.items.length;
                    try{Save();}finally{openScroll=null;}
                    pair.Flush();
                    Must(game.hero.inventory.items.length==things,"the save kept the scroll in the live hero");
                    Must(floor.teamHero.members.length==2 && mob.aTarget==ghost && mob.threatList.length==1 &&
                        game.hero.entitiesLinked.length==3 && game.hero.sideKicks.length==2,"projection changed live world");
                    pair.ConfirmPeer(peer,world,4,17,pair.PendingChallenge.Value,NativeHero.Capture(peer,guest).Encode());pair.Flush();
                    pair.Reconcile(pair.Revision); pair.BeginContinue();
                    var loaded=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(pair.Content(PairStore.World)))).mainGame;
                    int scrolls=Enumerable.Range(0,loaded.hero.inventory.items.length).Count(i=>loaded.hero.inventory.items.getDyn(i) is InventItem{ammo:71,posID:-1});
                    Must(scrolls==1,"a Continue has the open scroll "+scrolls+" times");
                    var restored=(InventItem)loaded.hero.inventory.items.getDyn(0);var scene=loaded.curLevel;
                    var actors=Enumerable.Range(0,scene.savedEntities.length).Select(i=>(dc.Entity)scene.savedEntities.getDyn(i)).ToArray();
                    var savedPowers=Get<ArrayObj>(scene,"powers");
                    Must(actors.OfType<dc.en.Pet>().Single(a=>a.__uid==pet.__uid).item==restored &&
                        actors.OfType<dc.en.Active>().Single(a=>a.__uid==turret.__uid).item==restored &&
                        actors.OfType<dc.en.Bullet>().Single(a=>a.__uid==bullet.__uid).itemAmmoRef==restored && ((dc.Power)savedPowers.getDyn(0)).item==restored,
                        "restored equipment has separate identities");
                    int powerIndex=1;
                    foreach(var (type,slot,actorId) in itemOwners)
                    {
                        var owner=actorId==0 ? savedPowers.getDyn(powerIndex++) : actors.Single(a=>a.__uid==actorId);
                        Must(owner.GetType()==type && Get<object>(owner,slot)==restored,"lost item alias at "+type.FullName+"."+slot);
                    }
                    Console.WriteLine("B11 pinned equipment fields restored="+itemOwners.Count+" "+string.Join(",",itemOwners.Select(o=>o.Type.FullName+"."+o.Field)));
                    var restoredRoom=Get<dc.level.Room>(loaded.hero.entitiesLinked.getDyn(1),"currentBossRoom");
                    var savedSkills=Get<HeroActiveSkillsManager>(loaded.hero,"activeSkillsManager");
                    Must(restoredRoom==Get<ArrayObj>(scene.map,"rooms").getDyn(0) && Get<dc.level.LevelMap>(restoredRoom,"map")==scene.map &&
                        Get<CPoint>(loaded.hero,"lastStablePt")==Get<CPoint>(actors.OfType<dc.en.mob.Zombie>().Single(),"lastStablePt") &&
                        Get<ArrayObj>(savedSkills,"passivePowers").getDyn(0)==savedPowers.getDyn(0) &&
                        restored.altItem==restored.pairedItem && restored.altItem==loaded.hero.inventory.items.getDyn(1),
                        "restored room, map, point, power or paired equipment identity");
                    Must(actors.OfType<dc.en.mob.Zombie>().Single().aTarget==loaded.hero && Get<dc.Viewport>(scene,"viewport").tracked==loaded.hero &&
                        actors.OfType<dc.en.Pet>().Single(a=>a.__uid==pet.__uid).target==loaded.hero && loaded.hero.entitiesLinked.length==2 &&
                        loaded.hero.sideKicks.length==1 && scene.teamHero.members.length==1,"replica or owner edges after Continue");
                    PairNativeIO.RestoreReady(loaded,loaded.hero);
                    var sharedCd=Blank<Cooldown>(); mob.cd=game.hero.cd=sharedCd;
                    try{Save();throw new Exception("unexpected private component accepted");}
                    catch(InvalidDataException ex) when(ex.Message.StartsWith("World refers directly to a private hero component")){}
                    mob.cd=ghost.cd=Blank<Cooldown>();
                    try{Save();throw new Exception("partner component accepted");}
                    catch(InvalidDataException ex) when(ex.Message.StartsWith("Partner replica in shared pair world")){}
                    var traces=log.Lines.Where(s=>s.Contains("[PAIR][RefTrace]")).ToList();
                    bool qa=Environment.GetEnvironmentVariable("COOP_PROBE")=="1";
                    Must(NativeHeroBody.TraceRefusals==qa && (qa ? traces.Count==2 && traces.All(s=>s.Contains("world.mainGame") && s.Contains(".cd(") && !s.Contains("<unresolved>")) &&
                        traces[0].Contains("role=local-component") && traces[1].Contains("role=partner-component") : traces.Count==0),"private/partner paths or launcher isolation");
                    Console.WriteLine("B11 RefTrace probe="+qa+" lines="+traces.Count);
                    foreach(var line in traces)Console.WriteLine(line);
                    var targetSlots=PairPinnedGraph.SerializedObjectSlots("Entity").ToArray();
                    var ghostRef=ghost.ToVirtual<Serializable>();
                    NativeProjection.Writing=true;NativeProjection.Source=game;
                    try
                    {
                        var fields=targetSlots.SelectMany(s=>s.Owner.GetProperties()).Where(p=>p.PropertyType==typeof(dc.Entity));
                        foreach(var family in fields.GroupBy(p=>p.DeclaringType))
                            Properties(family.Key,string.Join(" ",family.Select(p=>p.Name).Distinct()));
                        foreach(var group in targetSlots.GroupBy(s=>s.Owner))
                        {
                            foreach(var (_,slot) in group)
                            {
                                var owner=(HaxeObject)RuntimeHelpers.GetUninitializedObject(group.Key);Set(owner,ghost,slot);
                                HaxeObject written=null;
                                NativeHeroBody.Known((s,v)=>NativeHeroBody.Known((_,child)=>written=child.AsObject<HaxeObject>(),s,ghostRef),null,owner.ToVirtual<Serializable>());
                                Must(written==game.hero,"replica target escaped "+group.Key.FullName+"."+slot);
                            }
                        }
                    }
                    finally{NativeProjection.Writing=false;NativeProjection.Source=null;}
                    Console.WriteLine("B11 pinned Entity target slots rebound="+targetSlots.Length+"; room/map/point/power/paired-item aliases restored");
                }
                finally {ModEntry.clients[0]=null;}
            });
            Row("B11-cold-first-generation-with-unattested-newest",()=>{
                var local=PlayerId.Lan(Guid.NewGuid());var peer=PlayerId.Lan(Guid.NewGuid());var world=Guid.NewGuid().ToString("N");
                PairMode.Request();var pair=PairMode.Bind(root,new(local,peer),true);pair.SetWorld(world);
                var game=nativeGame=Player(2);var guest=NativeHero.Capture(peer,Player(5)).Encode();
                void Save()=>PairNativeIO.Save((u,d)=>put((_,__)=>throw new Exception("manual write"),Text(pair.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,false);
                Save();pair.Flush();var prior=pair.Confirmation();
                game.data.money++;Save();pair.Flush();var lost=pair.Confirmation();
                PairMode.Leave();PairMode.Request();pair=PairMode.Bind(root,new(local,peer),true);
                pair.Reconcile(null);
                Must(pair.Store.Head==null && pair.Confirmation().Draft==lost.Draft,"lost draft or unexpected HEAD");
                pair.SetAside(lost.Draft);var retry=pair.Confirmation();
                Must(retry.Draft==prior.Draft && retry.Challenge!=prior.Challenge && pair.Store.AsideDrafts().Count==1,"wrong recovery or reused challenge");
                try{pair.ConfirmPeer(peer,world,4,17,lost.Challenge,guest);throw new Exception("stale confirmation accepted");}
                catch(InvalidDataException){}
                pair.ConfirmPeer(peer,world,4,17,retry.Challenge,guest);pair.Flush();
                Must(pair.Store.Head.Manifest.ConfirmedDraft==prior.Draft && pair.Store.Head.Manifest.Generation==1 &&
                    HeroRecord.Read(pair.Store.Head.Files[local.HeroFile],local).Fields.Money==200,"recovery did not confirm the exact preceding world");
            });
            foreach(int mode in new[]{0,1}) Row("1-entry-"+(mode==0?"ordinary":"shared"),()=>{
                var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());
                PairMode.Request();var session=PairMode.Bind(root,new(a,b),true);var id=Guid.NewGuid().ToString("N");
                session.AcceptPlay("-",id,false,mode==1?17:0);
                object run=null;
                var partner=NativeHero.Capture(b,Player(5)).Encode();
                var difficulty=TwinCells.Difficulty.CoopDifficultyHooks.Session;
                difficulty.EndRun("fixture"); difficulty.BeginRun(TwinCells.Difficulty.CoopDifficulty.Normal,mode,"new");
                var game=nativeGame=Player(2);int writes=0;bool inside=false;
                smokeWriter=(u,d)=>{
                    Must(!inside && !session.ProfileLaunch && !d,"native save replay order or lost full save");
                    writes++;
                    put((_,__)=>throw new Exception("escaped pair route"),LobbySession.Hook__Save_fileName(_=>Text("manual"),0),Blob(NativeFile(u,d)));
                };
                var launch=Blank<dc.LaunchMode.NewGame>();
                LobbySession.OnMainLaunchGame((main,lm,fast,dt)=>{
                    if(mode==1) run=SmokeRun(id);
                    var result=open((m,x)=>{
                        Must(session.ProfileLaunch,"profile was never armed");
                        inside=true;smokeSave(smokeWriter,game.user,true);smokeSave(smokeWriter,game.user,false);inside=false;
                        Must(writes==0 && !session.HasPending,"premature checkpoint");
                        if (mode==1) nativeGame=null; // simulate the singleton becoming available only at Hero ready
                        return game;
                    },main,lm);
                    Must(result==game,"world not returned");
                },null,launch,null,null);
                if (mode==1) {
                    Must(run!=null && writes==0 && !session.HasPending,"expected deferred entry before the new game became current");
                    nativeGame=game;
                    var ready=pairType.GetMethod("Ready",All);
                    Must(ready!=null && (bool)ready.Invoke(null,new object[]{game,game.hero}),"late ready rejected the new world");
                    Console.WriteLine($"B8 pre-cut requested={smokeLoot.GetField("saveRequested",All).GetValue(run)} full={smokeLoot.GetField("fullSave",All).GetValue(run)} writes={writes} notice={smokeNotices.LastOrDefault()}");
                    Must((bool)ready.Invoke(null,new object[]{game,game.hero}) && writes==0 &&
                        (bool)smokeLoot.GetField("saveRequested",All).GetValue(run) &&
                        (bool)smokeLoot.GetField("fullSave",All).GetValue(run),"ready lost the coalesced full save or bypassed the cut");
                    FreezeSmoke(run,partner,game.data.money);
                    smokeSave(smokeWriter,game.user,false);
                    Must(writes==1 && (bool)ready.Invoke(null,new object[]{game,game.hero}) && writes==1,"ready replay was not one-shot");
                }
                session.Flush();
                Must(writes==1 && session.HasPending && session.Store.Head==null,"no single unconfirmed first checkpoint, writes="+writes);
                var q=session.Confirmation();
                Must(q.HasRun && q.World==id && q.Summary.CoopMode==mode,"incorrect world or mode");
                session.ConfirmPeer(b,id,4,17,q.Challenge,partner);session.Flush();
                Must(session.Store.Head?.Manifest.Summary.CoopMode==mode,"checkpoint did not confirm");
                Must(session.Store.Head.Files.TryGetValue("user_0.modded.json",out var sidecar) &&
                    Encoding.UTF8.GetString(sidecar)==modDocument,"DCCM sidecar missing from confirmed checkpoint");
                Console.WriteLine("B8 checkpoint mode="+mode+" nativeWrites="+writes+" confirmed=1");
            });
            // NET13 XFIX2B Y4. The entry save waits for the ready hero, and a popup can be open by then.
            Row("Y4-entry-refused-by-the-game",()=>{
                var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());
                PairMode.Request();var session=PairMode.Bind(root,new(a,b),true);
                session.AcceptPlay("-",Guid.NewGuid().ToString("N"),false,0);
                var difficulty=TwinCells.Difficulty.CoopDifficultyHooks.Session;
                difficulty.EndRun("fixture"); difficulty.BeginRun(TwinCells.Difficulty.CoopDifficulty.Normal,0,"new");
                var game=nativeGame=Player(2);int writes=0;
                smokeWriter=(u,d)=>{writes++;put((_,__)=>throw new Exception("escaped pair route"),LobbySession.Hook__Save_fileName(_=>Text("manual"),0),Blob(NativeFile(u,d)));};
                Stub(typeof(dc.Main),"get_Class",nameof(SmokeMainClass));Stub(typeof(dc._Main),"get_ME",nameof(SmokeWaitingMain));
                smokeRefuse=true;
                try
                {
                    LobbySession.OnMainLaunchGame((main,lm,_,_)=>open((_,_)=>{smokeSave(smokeWriter,game.user,false);return game;},main,lm),null,Blank<dc.LaunchMode.NewGame>(),null,null);
                    Must(writes==0 && !session.HasPending,"a world was saved that the game had refused, writes="+writes);
                    Must(smokeWaiting.waitToSave,"nobody asks for this save again");
                    smokeRefuse=false;smokeSave(smokeWriter,game.user,false); // Main.update #5656, as soon as nothing is open
                    session.Flush();
                    Must(writes==1 && session.HasPending,"the save is lost, writes="+writes);
                }
                finally
                {
                    smokeRefuse=false;
                    Hooks.Unpatch(typeof(dc.Main).GetMethod("get_Class",All),HarmonyPatchType.Prefix,Hooks.Id);
                    Hooks.Unpatch(typeof(dc._Main).GetMethod("get_ME",All),HarmonyPatchType.Prefix,Hooks.Id);
                }
            });
            foreach(int mode in new[]{0,1}) foreach(string map in new[]{"PrisonStart","Ossuary"})
                Row($"B10-midrun-{mode}-{map}",()=>{
                    var local=PlayerId.Lan(Guid.NewGuid());var remote=PlayerId.Lan(Guid.NewGuid());
                    PairMode.Request();var session=PairMode.Bind(root,new(local,remote),true);
                    var id=Guid.NewGuid().ToString("N");session.AcceptPlay("-",id,false,mode==1?17:0);
                    var run=mode==1?SmokeRun(id):null;
                    var difficulty=TwinCells.Difficulty.CoopDifficultyHooks.Session;
                    difficulty.EndRun("fixture");difficulty.BeginRun(TwinCells.Difficulty.CoopDifficulty.Normal,mode,"new");
                    var game=nativeGame=Player(2);var guest=Player(5);
                    if (map=="Ossuary") {
                        Populated(game,"PrisonStart",9);Populated(guest,"PrisonStart",9);
                        var first=NativeHero.Capture(remote,guest).Encode();
                        if(mode==1) FreezeSmoke(run,first,game.data.money);
                        PairNativeIO.Save((u,d)=>put((_,__)=>throw new Exception("manual write"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,true);
                        session.ConfirmPeer(remote,id,4,17,session.PendingChallenge.Value,first);
                        session.Flush();
                    }
                    Populated(game,map,13);Populated(guest,map,13);
                    var left=(InventItem)game.hero.inventory.items.getDyn(0);
                    var right=(InventItem)game.hero.inventory.items.getDyn(1);
                    (left.posID,right.posID)=(right.posID,left.posID);game.hero.cells+=2;game.data.money+=75;
                    var record=NativeHero.Capture(remote,guest);
                    if(mode==1) FreezeSmoke(run,record.Encode(),314);
                    PairNativeIO.Save((u,d)=>put((_,__)=>throw new Exception("escaped pair route"),
                        Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,false);
                    Must(session.HasPending,"no mid-run draft: "+smokeNotices.LastOrDefault());
                    session.ConfirmPeer(remote,id,4,17,session.PendingChallenge.Value,record.Encode());session.Flush();
                    var head=session.Store.Head;
                    Must(head.Manifest.Summary.Level==map && head.Manifest.Generation==(map=="Ossuary"?2:1) && head.Manifest.Summary.CoopMode==mode &&
                        record.Fields.Body.Anchors.Any(r=>r.Kind=="team") &&
                        HeroRecord.Read(head.Files[local.HeroFile],local).Fields.Money==275,"latest hero/team or shared head missing");
                    session.Reconcile(session.Revision);session.BeginContinue();
                    var user=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(session.Content(PairStore.World))));
                    var restored=user.mainGame;
                    // The save also holds the floor's side rooms. A level generated after the load has no proof.
                    Level Room(){var room=Blank<Level>();room.game=restored;return room;}
                    var cellar=Room();restored.subLevels=VmList();restored.subLevels.push(restored.curLevel);restored.subLevels.push(cellar);
                    PairNativeIO.RestoreReady(restored,restored.hero);
                    var later=Room();restored.subLevels.push(later);
                    Must(PairNativeIO.RestoredCheckpoint(cellar)==session.Revision && PairNativeIO.RestoredCheckpoint(later)==null,
                        "side room of the restored floor has the wrong checkpoint proof");
                    Must(PairNativeIO.RestoredCheckpoint(restored.curLevel)==session.Revision &&
                        PairNativeIO.RestoredCheckpoint(game.curLevel)==null, "verified checkpoint receipt escaped the restored floor");
                    Must(restored.data.money==(mode==1?314:275) && restored.hero._team==restored.curLevel.teamHero && restored.hero.cells==24 &&
                        ((InventItem)restored.hero.inventory.items.getDyn(0)).posID==1,"full cold body, team alias or swapped slot lost");
                    var rev=session.Revision;PairMode.Leave();PairMode.Request();
                    session=PairMode.Bind(root,new(remote,local),true);session.Reconcile(rev);session.BeginContinue();
                    user=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(session.Content(PairStore.World))));
                    restored=user.mainGame;PairNativeIO.RestoreReady(restored,restored.hero);
                    Must(PairNativeIO.RestoredCheckpoint(restored.curLevel)==rev, "swapped seat lost the common checkpoint revision");
                    Must(restored.hero._team==restored.curLevel.teamHero && restored.hero.cells==55 && restored.data.money==(mode==1?314:500) &&
                        ((InventItem)restored.hero.inventory.items.getDyn(0)).ammo==6,"guest's personal slots or wallet lost");
                    // Independent control: a world reference to inventory or an unpurged replica must still be refused.
                    nativeGame=game;
                    foreach(var bad in new HaxeObject[]{game.hero.inventory,Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>()}) {
                        if(mode==1) FreezeSmoke(run,record.Encode(),314);
                        try {
                            PairNativeIO.Save((u,d)=>{Edge(null,bad,out _);throw new Exception("invalid edge escaped");},game.user,false);
                            throw new Exception("published invalid edge");
                        } catch(InvalidDataException){}
                    }
                    Must(session.Revision==rev && !session.HasPending,"unsafe shared reference changed the head");
                });
            foreach(bool host in new[]{true,false}) Row("B10-entry-before-level-"+(host?"host":"guest"),()=>{
                var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());var id=Guid.NewGuid().ToString("N");
                PairMode.Request();var session=PairMode.Bind(root,new(a,b),true);session.SetWorld(id);
                var game=nativeGame=Player(2);var guest=Player(5);LinkWorld(game);LinkWorld(guest);
                game.curLevel.map.id=game.data.mainLevel=Text("Ossuary");game.curLevel.map.seed=13;
                guest.curLevel.map.id=guest.data.mainLevel=Text("PrisonStart");
                var peerHero=NativeHero.Capture(b,guest);
                smokeSave((u,d)=>put((_,__)=>throw new Exception("manual slot"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,true);
                session.ConfirmPeer(b,id,4,17,session.PendingChallenge.Value,peerHero.Encode());session.Flush();
                var head=session.Revision;PairMode.Leave();PairMode.Request();
                session=PairMode.Bind(root,host?new(a,b):new(b,a),true);session.Reconcile(head);session.BeginContinue();
                var u=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(session.Content(PairStore.World))));
                var rebuilt=Player(1);rebuilt.user=u;rebuilt.data=u.mainGameData;var hero=rebuilt.hero;
                hero.inventory=rebuilt.data.inventory;hero.blueprints=rebuilt.data.blueprints;int init=0;
                PairNativeIO.InitHero(h=>{Must(h._level==null,"ctor already had floor");init++;},hero);
                Populated(rebuilt,"Ossuary",13);
                PairNativeIO.InitHero(h=>init++,hero);PairNativeIO.RestoreReady(rebuilt,hero);
                int marker=host?2:5;
                Must(init==2 && !session.NeedsRestore && rebuilt.data.money==marker*100 &&
                    hero.cells==marker*11 && hero.inventory.items.length==2 && ((InventItem)hero.inventory.items.getDyn(0)).ammo==marker+1 &&
                    rebuilt.curLevel.map.id.ToString()=="Ossuary","cold regenerated floor, wallet or equipment mismatch");
            });
            Row("1-cold-continue-and-corrupt-read",()=>{
                var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());
                var game=nativeGame=Player(2);var id=Guid.NewGuid().ToString("N");PairMode.Request();
                var session=PairMode.Bind(root,new(a,b),true);session.SetWorld(id);
                // This row isolates reload even on B8. The entry rows above begin
                // with a missing directory and exercise its creation independently.
                Directory.CreateDirectory(Path.GetDirectoryName(ModdedPath()));
                smokeSave((u,d)=>put((_,__)=>throw new Exception("escaped pair route"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,false);
                session.ConfirmPeer(b,id,4,17,session.PendingChallenge.Value,NativeHero.Capture(b,Player(5)).Encode());session.Flush();
                string head=session.Revision;
                File.WriteAllText(ModdedPath(),"{\"stale\":true}");
                PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,new(a,b),true);session.Reconcile(head);
                var tryLoad=(pairType.GetMethod("TryLoadHook",All)??pairType.GetMethod("TryLoad",All)).CreateDelegate<Hook__Save.hook_tryLoad>();
                var read=(pairType.GetMethod("ReadHook",All)??pairType.GetMethod("ReadSave",All)).CreateDelegate<Hook__Save.hook_readSave>();
                int decodes=0,factories=0;bool corrupt=false;
                dc.User Read()=>tryLoad(()=>{
                    var bytes=corrupt?new byte[]{7}:session.Content(PairStore.World);
                    var result=read(x=>{decodes++;return ParseFile(x,true);},Blob(bytes));
                    // IOnAfterLoadingSave opens the physical file after the native read.
                    if(result!=null) loadedDocument=JsonDocument.Parse(File.ReadAllText(ModdedPath())).RootElement.GetRawText();
                    return result;
                });
                smokeLoad=Read;
                var main=Blank<dc.Main>();var load=Blank<dc.LaunchMode.LoadSave>();
                int replayed=0;
                Game Factory(dc.Main _,dc.LaunchMode m)
                {
                    factories++;var u=Read();nativeGame=u.mainGame;
                    PairNativeIO.Save((_,__)=>throw new Exception("checkpoint during native decode"),u,false);
                    return nativeGame;
                }
                session.AcceptPlay(head,id,true);session.BeginContinue();
                var restored=open(Factory,main,load);
                smokeWriter=(u,d)=>{replayed++;put((_,__)=>throw new Exception("escaped pair route"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d)));};
                Must(PairNativeIO.Ready(restored,restored.hero) && replayed==1,"verified Continue did not replay the deferred checkpoint once");
                session.Flush();session.ConfirmPeer(b,id,4,17,session.PendingChallenge.Value,NativeHero.Capture(b,Player(5)).Encode());session.Flush();
                Must(session.Store.Head.Manifest.Generation==2,"cold Continue checkpoint never advanced");head=session.Revision;
                Must(decodes==1 && factories==1 && !session.NeedsRestore && restored.hero.cells==22,"cold Continue decoded twice or lost the host hero");
                Must(loadedDocument==modDocument,"DCCM loaded stale/discarded sidecar on cold Continue");
                // Next launch: a rejected decode must not enter Main.getGame's native new-User fallback.
                corrupt=true;session.Reconcile(head);session.AcceptPlay(head,id,true);
                var titleUser=main.user=Player(7).user;int transitions=0,seen=smokeNotices.Count;
                var ended=nativeGame;nativeGame=null; // Game.onDispose clears Game.ME before a title exists
                LobbySession.OnMainLaunchGame((_,__,___,____)=>transitions++,main,load,null,null);
                nativeGame=ended;
                bool closed=transitions==0 && main.user==titleUser && smokeNotices.Count>seen;
                // Exercise the standalone getGame guard on an independently rearmed verified source.
                session.Store.FinishLoad();PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,new(a,b),true);
                session.Reconcile(head);session.AcceptPlay(head,id,true);session.BeginContinue();
                var notices=smokeNotices.Count;
                var rejected=open(Factory,main,load);
                int writes=0; smokeSave((u,d)=>writes++,restored.user,false);
                Must(rejected==null && factories==1 && decodes==1 && writes==0 && !session.HasPending &&
                    session.Revision==head && smokeNotices.Count>notices,"rejected checkpoint escaped, was replaced, or lacked notice");
                Must(closed &&
                    session.Revision==head,"rejected cold decode entered a transition or disturbed the title user");
                smokeLoad=null;
            });
            Row("1-save-failures",()=>{
                int calls=0; PairMode.Request();var game=nativeGame=Player(1);int start=smokeNotices.Count,logs=log.Lines.Count;
                smokeSave((_,__)=>calls++,game.user,false);
                var s=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                s.SetWorld(Guid.NewGuid().ToString("N"));s.BeginProfilePreview();
                smokeSave((_,__)=>calls++,game.user,false);s.EndProfilePreview();
                smokeSave((_,__)=>throw new IOException("injected writer fault"),game.user,false);
                Must(calls==0 && !s.HasPending && s.Store.Head==null && smokeNotices.Count>=start+3 &&
                    log.Lines.Skip(logs).Count(line=>line.Contains("refused"))>=3,"refused writes escaped, published, or lacked log/notice");
                s.Store.Checkpoint=p=>{ if(p=="draft-component")throw new IOException("injected pair disk failure"); };
                Directory.CreateDirectory(Path.GetDirectoryName(ModdedPath()));
                int logged=log.Lines.Count,shown=smokeNotices.Count;
                smokeSave((u,d)=>put((_,__)=>throw new Exception("escaped pair route"),Text(s.Prefix+PairStore.World),Blob(NativeFile(u,d))),game.user,false);
                bool failed=false;try{s.Flush();}catch(IOException e){failed=e.Message=="injected pair disk failure";}
                using(var frame=MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
                Must(failed && s.Store.Head==null && log.Lines.Skip(logged).Any(line=>line.Contains("injected pair disk failure")) &&
                    smokeNotices.Count>shown,"asynchronous draft write published, lost the error or did not notify on the game thread");
                Console.WriteLine("B8 asynchronous disk fault observed, no HEAD, log and player notice delivered");
            });
            foreach(bool ru in new[]{false,true})Row("B10-refusal-panel-"+(ru?"ru":"en"),()=>{
                smokeRussian=ru;var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());
                PairMode.Request();var session=PairMode.Bind(root,new(a,b),true);var id=Guid.NewGuid().ToString("N");session.SetWorld(id);
                var g=nativeGame=Player(2);g.data.mainLevel=Text("Ossuary");
                smokeSave((u,d)=>put((_,__)=>throw new Exception("manual slot"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),g.user,true);
                session.ConfirmPeer(b,id,4,17,session.PendingChallenge.Value,NativeHero.Capture(b,Player(5)).Encode());session.Flush();
                var head=session.Revision;int count=smokeNotices.Count;
                smokeSave((u,d)=>throw new IOException("quit denied"),g.user,false);
                var warning=ru?"Последнее сохранение не удалось":"Last save failed";
                Must(smokeNotices.Skip(count).Any(n=>n.Contains(warning)),"no localized refusal on screen");
                PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,new(a,b),true);session.Reconcile(head);
                LobbySession.ClearStorageNotice();LobbySession.NetRef=null;
                LobbyUiNative.Bind();panel.Clear();buttons.Clear();Call(l,"DrawPairPanel",Blank<TitleScreen>(),true);
                var lines=Status();var checkpoint=(string)typeof(LobbyUi).GetField("_pairHead",All).GetValue(null);
                Must(lines.Any(x=>x.Contains(warning)) && checkpoint!=null && checkpoint.Contains("Ossuary") &&
                    checkpoint.Contains(ru?"Последняя контрольная точка":"Last checkpoint"),"cold panel lost warning or actual checkpoint");
            });
            Row("1-load-rejection",()=>{
                PairMode.Request();var s=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                int calls=0,n=smokeNotices.Count;
                LobbySession.OnMainLaunchGame((_,__,___,____)=>calls++,null,Blank<dc.LaunchMode.LoadSave>(),null,null);
                Must(calls==0 && !s.NeedsRestore && smokeNotices.Count>n,"unarmed Continue entered native code or lacked notice");
            });
            foreach(bool duplicateLevel in new[]{false,true})Row(duplicateLevel?"B9-ossuary-retained-level":"B9-prison-duplicate-actor",()=>{
                var game=Player(2);var target=LinkWorld(game);var level=game.curLevel;
                game.hero.parent=target;
                level.map.id=Text(duplicateLevel?"Ossuary":"PrisonStart");level.map.seed=7;level.__uid=101;
                var decoy=Blank<dc.Entity>();decoy._level=level;decoy.__uid=457;decoy.lastUniqId=175;
                level.entities.push(Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>());
                if(!duplicateLevel) level.entities.push(decoy);
                var retained=Blank<Level>();retained.game=game;retained.map=Blank<dc.level.LevelMap>();
                retained.map.id=Text("Ossuary");retained.map.seed=41;retained.__uid=202;retained.entities=VmList();
                game.subLevels=VmList();game.subLevels.push(retained);game.subLevels.push(level);
                var record=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),game);
                game.hero.parent=null;NativeHero.Hydrate(record,game);
                Must(game.hero._level==level && game.hero.parent==target,"wrong same-name room or same-type actor restored");
                level.entities.remove(target);level.entities.push(decoy);
                try {NativeHero.Hydrate(record,game);throw new Exception("impostor accepted");}
                catch(InvalidDataException){}
            });
            Row("B9-fixed-room-anchor-cold-guest",()=>{
                var game=Player(2);LinkWorld(game);var level=game.curLevel;
                var old=Blank<dc.en.inter.TreasureChest>();old._level=level;old.__uid=19;old.lastUniqId=11;
                Set(old,8,"cx");Set(old,5,"cy");level.entities.push(old);game.hero.parent=old;
                var record=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),game);
                var cold=Player(3);LinkWorld(cold);var other=cold.curLevel;
                var decoy=Blank<dc.en.inter.TreasureChest>();decoy._level=other;decoy.__uid=19;decoy.lastUniqId=11;
                Set(decoy,9,"cx");Set(decoy,5,"cy");other.entities.push(decoy);
                var chest=Blank<dc.en.inter.TreasureChest>();chest._level=other;chest.__uid=777;chest.lastUniqId=18;
                Set(chest,8,"cx");Set(chest,5,"cy");other.entities.push(chest);
                NativeHero.Hydrate(record,cold);
                Must(cold.hero.parent==chest,"cold fixed actor rebound to the wrong tile");
                var ghost=Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>();game.hero.focused=ghost;game.hero.parent=ghost;
                var noGhost=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),game);
                Must(game.hero.focused==ghost && game.hero.parent==ghost,"capture mutated the playing hero");
                NativeHero.Hydrate(noGhost,cold);
                Must(cold.hero.focused==null,"foreign replica persisted with personal state");
            });
            Row("B12-Ossuary-cross-seat-floor-pickup-focus",()=>{
                var guest=Player(5); var host=Player(2);var id=PlayerId.Lan(Guid.NewGuid());
                dc.en.inter.ItemDrop Floor(Game g,int roomUid,int actorUid)
                {
                    LinkWorld(g);var floor=g.curLevel;floor.map.id=Text("Ossuary");floor.map.seed=13;floor.__uid=roomUid;
                    var drop=Blank<dc.en.inter.ItemDrop>();drop._level=floor;drop.__uid=actorUid;drop.lastUniqId=3;
                    Set(drop,actorUid,"pointer");floor.entities.push(drop);g.hero.focused=drop;return drop;
                }
                var guestDrop=Floor(guest,1212296,1225304);var hostDrop=Floor(host,607408,640496);
                var personal=NativeHero.Capture(id,guest);
                Must(guest.hero.focused==guestDrop,"capture changed live focus");
                NativeHero.Hydrate(personal,host);
                Must(host.hero.focused==null && host.curLevel.entities.getDyn(2)==hostDrop &&
                    host.hero.cells==guest.hero.cells,"client did not restore its personal state in the host world");
            });
            Row("B12-examinable-focus-is-transient",()=>{
                var guest=Player(5);var cold=Player(2);LinkWorld(guest);LinkWorld(cold);
                foreach(var g in new[]{guest,cold}){g.curLevel.map.id=Text("Ossuary");g.curLevel.map.seed=13;}
                var edge=Blank<dc.en.inter.Examinable>();edge._level=guest.curLevel;
                Set(edge,1225304,"pointer");edge.__uid=1225304;edge.lastUniqId=3;guest.curLevel.entities.push(edge);
                var id=PlayerId.Lan(Guid.NewGuid());guest.hero.focused=edge;
                var record=NativeHero.Capture(id,guest);
                Must(guest.hero.focused==edge && record.Fields.Body.Anchors.All(a=>a.Kind!="actor"),
                    "personal capture anchored the Examinable or changed live focus");
                NativeHero.Hydrate(record,cold);
                Must(cold.hero.focused==null && cold.hero.cells==guest.hero.cells,"new capture cannot resume without its focus");
            });
            Row("B12-legacy-focus-and-required-actors",()=>{
                var guest=Player(5);var cold=Player(2);LinkWorld(guest);LinkWorld(cold);
                foreach(var g in new[]{guest,cold}){g.curLevel.map.id=Text("Ossuary");g.curLevel.map.seed=13;}
                var edge=Blank<dc.en.inter.Examinable>();edge._level=guest.curLevel;
                Set(edge,1225304,"pointer");edge.__uid=1225304;edge.lastUniqId=3;guest.curLevel.entities.push(edge);
                HeroRecord OldRecord(bool hadFocus)
                {
                    legacyFocus=hadFocus?edge:null;
                    try { return NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),guest); }
                    finally { legacyFocus=null; }
                }
                var legacy=OldRecord(true);var body=legacy.Fields.Body;
                var actor=body.Anchors.Single(a=>a.Uid==edge.__uid);
                Must(actor.Type==typeof(dc.en.inter.Examinable).FullName,"legacy fixture omitted the Examinable anchor");
                NativeHero.Hydrate(legacy,cold);
                Must(cold.hero.focused==null && cold.hero.cells==guest.hero.cells,"legacy focus not retired");
                var absentLevel=body.Anchors.Select(a=>a==actor?a with {Level="MissingFloor"}:a).ToArray();
                NativeHero.Hydrate(legacy with {Fields=legacy.Fields with {Body=body with {Anchors=absentLevel}}},cold);
                Must(cold.hero.focused==null,"legacy focus from an unloaded floor not retired");
                var dropLinks=body.Anchors.Select(a=>a==actor?a with {Type=typeof(dc.en.inter.ItemDrop).FullName}:a).ToArray();
                NativeHero.Hydrate(legacy with {Fields=legacy.Fields with {Body=body with {Anchors=dropLinks}}},cold);
                Must(cold.hero.focused==null,"legacy floor pickup focus not retired");
                guest.hero.parent=edge;
                foreach(bool hadFocus in new[]{false,true})
                {
                    try{NativeHero.Hydrate(OldRecord(hadFocus),cold);throw new Exception("missing required actor was accepted");}
                    catch(InvalidDataException ex) when(ex.Message=="Missing hero world actor"){}
                }
            });
            // NET13 PAIRB C12. The helpers of a guest exist only in his own world. Beta 1.2 anchored them like world actors.
            ArrayObj Items(params object[] entries){var a=VmList();foreach(var e in entries)a.push(e);return a;}
            dc.Entity Summon(Game game,string helper,string place)
            {
                dc.Entity actor=helper switch { "biter"=>Blank<dc.en.mob.S_HeroWorm>(), "chicken"=>Blank<dc.en.mob.S_HeroChicken>(), _=>Blank<dc.en.Active>() };
                actor._level=game.curLevel;actor.lastUniqId=901;actor.__uid=1225304;Set(actor,1225304,"pointer");game.curLevel.entities.push(actor);
                var skill=Blank<HeroActiveSkill>();var skills=Blank<HeroActiveSkillsManager>();
                skills.activeSkills=Items(skill);game.hero.activeSkillsManager=skills;
                skill.entities=Items();game.hero.sideKicks=Items();game.hero.entitiesLinked=Items();
                if(place.Contains("sideKicks"))game.hero.sideKicks.push(actor);
                if(place.Contains("linked"))game.hero.entitiesLinked.push(actor);
                if(place.Contains("skill"))skill.entities.push(actor);
                return actor;
            }
            int Helpers(Hero hero)=>(hero.sideKicks?.length??0)+(hero.entitiesLinked?.length??0)+
                (hero.activeSkillsManager?.activeSkills?.length>0 ? ((HeroActiveSkill)hero.activeSkillsManager.activeSkills.getDyn(0)).entities?.length??0 : 0);
            foreach(var (helper,place) in new[]{("biter","sideKicks"),("chicken","sideKicks linked"),("turret","skill")})
                Row("C12-guest-"+helper+"-at-quit",()=>{
                    var local=PlayerId.Lan(Guid.NewGuid());var remote=PlayerId.Lan(Guid.NewGuid());var id=Guid.NewGuid().ToString("N");
                    var guest=Player(5);Populated(guest,"Ossuary",13);var actor=Summon(guest,helper,place);
                    guest.hero.sideKicks.push(Blank<DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing>());
                    int before=Helpers(guest.hero);
                    PairMode.Request();PairMode.Bind(root+"-guest",new(remote,local),false);
                    var record=NativeHero.Capture(remote,guest);PairMode.Leave();
                    Must(Helpers(guest.hero)==before && before==place.Split(' ').Length+1,"capture changed the playing hero");
                    PairMode.Request();var session=PairMode.Bind(root,new(local,remote),true);session.SetWorld(id);
                    var host=nativeGame=Player(2);Populated(host,"Ossuary",13);
                    PairNativeIO.Save((u,d)=>put((_,__)=>throw new Exception("manual write"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d))),host.user,false);
                    session.ConfirmPeer(remote,id,4,17,session.PendingChallenge.Value,record.Encode());session.Flush();
                    var rev=session.Revision;PairMode.Leave();PairMode.Request();
                    session=PairMode.Bind(root,new(remote,local),false);session.Reconcile(rev);session.BeginContinue();
                    var restored=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(session.Content(PairStore.World)))).mainGame;
                    PairNativeIO.RestoreReady(restored,restored.hero);
                    Must(!session.NeedsRestore && restored.hero.cells==55 && Helpers(restored.hero)==0,"guest did not continue without his helper");
                });
            foreach(var (helper,place) in new[]{("biter","sideKicks"),("chicken","sideKicks linked"),("turret","skill"),("biter","focus sideKicks")})
                Row("C12-saved-by-1.2-"+helper+"-"+place.Replace(' ','-'),()=>{
                    PairMode.Request();PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true); // no guest rule
                    HeroRecord Record(Action<Game,dc.Entity> also=null)
                    {
                        var guest=Player(5);Populated(guest,"Ossuary",13);var actor=Summon(guest,helper,place);also?.Invoke(guest,actor);
                        if(place.Contains("focus"))legacyFocus=actor;
                        try { return NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),guest); } finally { legacyFocus=null; }
                    }
                    var record=Record();
                    Must(record.Fields.Body.Anchors.Count(a=>a.Kind=="actor" && a.Uid==1225304)==1,"old image without the helper anchor");
                    var cold=Player(2);Populated(cold,"Ossuary",13);NativeHero.Hydrate(record,cold);
                    Must(cold.hero.cells==55 && cold.hero.focused==null && Helpers(cold.hero)==0,"saved helper still blocks Continue");
                    // Any other reference to a missing actor still needs him.
                    var needed=Record((g,actor)=>g.hero.parent=actor);cold=Player(2);Populated(cold,"Ossuary",13);
                    try{NativeHero.Hydrate(needed,cold);throw new Exception("missing required actor was accepted");}
                    catch(InvalidDataException ex) when(ex.Message=="Missing hero world actor"){}
                });
            Row("C12-host-helper-stays",()=>{
                PairMode.Request();PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                var host=Player(5);Populated(host,"Ossuary",13);var actor=Summon(host,"biter","sideKicks linked skill");
                var record=NativeHero.Capture(PlayerId.Lan(Guid.NewGuid()),host);
                NativeHero.Hydrate(record,host);
                Must(Helpers(host.hero)==3 && host.hero.sideKicks.getDyn(0)==actor,"the host's own world contains his helper");
            });
            Row("C12-refusal-counted-once-per-continue",()=>{
                var earlier=typeof(PairStore).GetMethod("EarlierRun",All);Must(earlier!=null,"a refused save leaves no way back");
                var local=PlayerId.Lan(Guid.NewGuid());var remote=PlayerId.Lan(Guid.NewGuid());var id=Guid.NewGuid().ToString("N");
                PairSession Open(){PairMode.Request();return PairMode.Bind(root,new(local,remote),true);}
                var session=Open();
                foreach(byte n in new byte[]{1,2})session.Store.Commit(id,true,new("Ossuary",17,4,0,false,DateTimeOffset.UnixEpoch.AddDays(n).ToString("O")),new(){
                    [PairStore.World]=new[]{n},[local.HeroFile]=NativeHero.Capture(local,Player(2)).Encode(),[remote.HeroFile]=NativeHero.Capture(remote,Player(5)).Encode()});
                PairMode.Leave();
                foreach(bool own in new[]{true,false})
                {
                    session=Open();session.Reconcile(session.Revision);
                    Must(earlier.Invoke(session.Store,null)==null,"offered after one refusal");
                    if(own){session.BeginContinue();for(int i=0;i<3;i++)PairNativeIO.LoadFailed(new InvalidDataException("Missing hero world actor"));}
                    else {var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);LobbySession.NetRef=node;
                        for(int i=0;i<2;i++)try{LobbySession.PartnerLoadRefused(node);}catch(Exception){} LobbySession.NetRef=null;}
                    PairMode.Leave();
                }
                session=Open();
                Must((earlier.Invoke(session.Store,null) as PairRevision)?.Manifest.Generation==1,"two refusals did not offer the earlier save");
            });
            // NET13 SAVES2. A partner whose game dies in its loader only loses the line. Until he stands in this world that counts
            // as a load that never ended, and a finished handshake or a lobby line is no proof that he does.
            Row("C12-partner-in-the-world-has-loaded",()=>{
                var loading=typeof(PairSession).GetProperty("PartnerLoading",All);Must(loading!=null,"nobody watches the partner's load");
                PairMode.Request();var session=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                session.Reconcile(null);session.Reconcile(null);session.AcceptPlay("-",Guid.NewGuid().ToString("N"),false);
                var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);LobbySession.NetRef=node;
                var partner=typeof(NetNode).GetMethod("GetOrCreateRemoteLocked",All).Invoke(node,new object[]{2});
                partner.GetType().GetField("HasRemote",All).SetValue(partner,true);PairNativeIO.AdvanceConfirmation();
                Must((bool)loading.GetValue(session),"a partner without a position passes for one who has loaded");
                partner.GetType().GetField("HasPosition",All).SetValue(partner,true);PairNativeIO.AdvanceConfirmation();
                Must(!(bool)loading.GetValue(session),"a partner who stands in the world still counts as loading");
            });
            foreach(bool ru in new[]{false,true})Row("C12-earlier-save-panel-"+(ru?"ru":"en"),()=>{
                Must(typeof(PairView).GetProperty("Earlier")!=null,"no earlier save on the panel");
                smokeRussian=ru;panel.Clear();buttons.Clear();LobbyUiNative.Bind();
                PairMode.Request();PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                var save=new PairManifest(1,2,"game",new string('0',64),Guid.NewGuid().ToString("N"),7,null,true,new("Ossuary",17,4,0,false,DateTimeOffset.UnixEpoch.ToString("O")),Array.Empty<PairFile>());
                var view=new PairView(PairCopy.Ready,Local:save,LocalHash:new string('1',64));
                typeof(PairView).GetProperty("Earlier").SetValue(view,save with {Generation=6});
                var exchange=Blank<PairExchange>();typeof(PairExchange).GetField("view",All).SetValue(exchange,view);
                var worker=Blank<PairWorker>();typeof(PairWorker).GetField("current",All).SetValue(worker,exchange);
                var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);LobbySession.NetRef=node;
                typeof(NetNode).GetField("_pairLink",All).SetValue(node,new NetNode.PairLink(null){Worker=worker});
                foreach(bool host in new[]{true,false})
                {
                    panel.Clear();buttons.Clear();Call(l,"DrawPairPanel",Blank<TitleScreen>(),host);
                    var text=panel.Cast<object>().Select(i=>(string)i.GetType().GetField("Text",All).GetValue(i)).ToArray();
                    int offered=buttons.Cast<object>().Count(b=>((string)b.GetType().GetField("Label",All).GetValue(b)).Contains(ru?"Вернуться к раннему сохранению":"Go back to the earlier save"));
                    Must(text.Any(x=>x.Contains(ru?"дважды не загрузилось":"could not be loaded twice")) && offered==(host?1:0),"panel text or button host="+host+" "+string.Join(" / ",text));
                }
            });
            // C13. The native way to the title after a lost link has no save, and the title releases the session.
            foreach(var way in new[]{"connection lost","world abandoned"})Row("C13-"+way.Replace(' ','-'),()=>{
                var world=Guid.NewGuid().ToString("N");var players=new PairIdentity(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid()));
                PairMode.Request();var session=PairMode.Bind(root,players,false);session.SetWorld(world);
                var game=nativeGame=Player(4);Populated(game,"Ossuary",13);PairNativeIO.RestoreReady(game,game.hero);game.data.money=806;
                var question=new PairConfirmation(Guid.NewGuid(),new string('a',64),players.Peer.Value,world,1,true,new("Ossuary",17,4,2,false,""));
                var clear=typeof(GameDataSync).GetMethods(All).Where(m=>m.Name=="ClearRemoteSerializerState").ToArray();
                foreach(var m in clear)Stub(m,nameof(Skip));
                Stub(l,"IsInActualRun",nameof(SmokeInRun));Stub(l,"ForceExitToMainMenu",nameof(SmokeExit));Stub(l,"EndNetworkSession",nameof(Skip));
                try
                {
                    inPairWorld=true;titleCalls=0;
                    if(way=="connection lost")LobbySession.TrySaveClientWorldBeforeHostAutoExit("host_disconnect");
                    else {Field(l,"_role",NetRole.Client);LobbySession.HandleWorldExit();}
                    inPairWorld=false;nativeGame=null;
                    (pairType.GetField("departureWrite",All)?.GetValue(null) as System.Threading.Tasks.Task)?.Wait();
                    LobbySession.TryDisconnectWhenReturningToMainMenu();PairMode.Leave(); // the title releases the pair
                    PairMode.Request();session=PairMode.Bind(root,players,false);
                    Must(PairNativeIO.CaptureConfirmation(question)==null,"a new session has no native world");
                    var kept=typeof(PairStore).GetMethod("Departure",All)?.Invoke(session.Store,new object[]{question}) as HeroRecord;
                    Must(kept?.Fields.Money==806,"the guest's last hero was lost with the connection");
                    bool Left()=>File.Exists(Path.Combine(session.Store.Root,"local-departure.json"));
                    session.BeginNewGame();
                    try{PairNativeIO.GetGame((m,mode)=>{session.NativeLoadFailed=true;return null;},null,Blank<dc.LaunchMode.NewGame>());}catch(InvalidDataException){}
                    Must(session.NativeLoadFailed && Left(),"a refused start dropped the last hero");
                    PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,players,false);session.BeginNewGame();
                    PairNativeIO.GetGame((m,mode)=>Player(4),null,Blank<dc.LaunchMode.NewGame>());
                    Must(!Left(),"a started world kept the hero of the world before it");
                }
                finally
                {
                    Field(l,"_role",NetRole.None);inPairWorld=false;
                    foreach(var m in clear)Hooks.Unpatch(m,HarmonyPatchType.Prefix,Hooks.Id);
                    foreach(var name in new[]{"IsInActualRun","ForceExitToMainMenu","EndNetworkSession"})Hooks.Unpatch(l.GetMethod(name,All),HarmonyPatchType.Prefix,Hooks.Id);
                }
            });
            // Every room change saves too, but there the guest plays on. The hero of an earlier moment must never confirm
            // a later save of the host, so only the last frame in the world leaves a record.
            Row("C13-only-a-real-departure",()=>{
                var world=Guid.NewGuid().ToString("N");var players=new PairIdentity(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid()));
                PairMode.Request();var session=PairMode.Bind(root,players,false);session.SetWorld(world);
                var game=nativeGame=Player(4);Populated(game,"Ossuary",13);PairNativeIO.RestoreReady(game,game.hero);
                var question=new PairConfirmation(Guid.NewGuid(),new string('a',64),players.Peer.Value,world,1,true,new("Ossuary",17,4,2,false,""));
                var frame=typeof(ModEntry).GetField("_presenceFrameStamp",All);
                var transition=l.GetMethod("OnClientLaunchTransition",All).CreateDelegate<dc.Hook_Main.hook_transition>();
                void Boot(int frames)=>frame.SetValue(null,(long)frame.GetValue(null)+frames);
                void WriteSave(int money){game.data.money=money;smokeSave((_,__)=>throw new Exception("client wrote a world"),game.user,false);}
                void Transition()=>transition((_,_,_,_,_,_)=>{},null,null,null,HaxeProxy.Runtime.Ref<bool>.Null,null,default);
                int Stored()
                {
                    (pairType.GetField("departureWrite",All)?.GetValue(null) as System.Threading.Tasks.Task)?.Wait();
                    return (typeof(PairStore).GetMethod("Departure",All)?.Invoke(session.Store,new object[]{question}) as HeroRecord)?.Fields.Money ?? 0;
                }
                Boot(5);WriteSave(401);
                Must(Stored()==0,"a room change left a departure record");
                Boot(5);Transition();
                Must(Stored()==0,"an old capture was stored at the title");
                WriteSave(402);Transition();
                Must(Stored()==402,"Save and Quit left no record");
                Boot(5);WriteSave(403);Boot(5);
                var closing=pairType.GetMethod("ProcessClosing",All);closing?.Invoke(null,new object[]{null,EventArgs.Empty});
                Must(Stored()==402,"a crash after a room change replaced the record");
                WriteSave(404);Boot(1);closing?.Invoke(null,new object[]{null,EventArgs.Empty});
                Must(Stored()==404,"closing the game inside the world left no record");
            });
            // C22. The guest is told that his quit saved nothing. The next world and a newer shared save end that notice.
            Row("C22-guest-notice-ends-with-the-next-save",()=>{
                var players=new PairIdentity(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid()));var world=Guid.NewGuid().ToString("N");
                PairMode.Request();var session=PairMode.Bind(root,players,false);LobbyUiNative.Bind();smokeRussian=false;LobbySession.NetRef=null;
                void Head(byte n)=>session.Store.Commit(world,true,new("Ossuary",17,4,0,false,DateTimeOffset.UnixEpoch.AddDays(n).ToString("O")),new(){
                    [PairStore.World]=new[]{n},[players.Local.HeroFile]=NativeHero.Capture(players.Local,Player(2)).Encode(),[players.Peer.HeroFile]=NativeHero.Capture(players.Peer,Player(5)).Encode()});
                string Notice()=>(string)l.GetField("_storageNotice",All).GetValue(null);
                // UiCommit draws the notice itself on every rebuild. The panel draws the refusal that the store remembers.
                bool Warned(){panel.Clear();buttons.Clear();Call(l,"DrawPairPanel",Blank<TitleScreen>(),false);return Notice()!=null || Status().Any(x=>x.Contains("Last save failed"));}
                void Open(){PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,players,false);session.Reconcile(session.Revision);session.BeginNewGame();}
                Head(1);LobbySession.ClearStorageNotice();
                LobbySession.StorageFailure(new IOException("Left the run without a settled loot cut"));
                Must(Notice()!=null && Warned(),"the lobby does not say that nothing was saved");
                Open();
                try{PairNativeIO.GetGame((m,mode)=>{session.NativeLoadFailed=true;return null;},null,Blank<dc.LaunchMode.NewGame>());}catch(InvalidDataException){}
                Must(Notice()!=null,"a refused start dropped the notice");
                Open();
                PairNativeIO.GetGame((m,mode)=>Player(4),null,Blank<dc.LaunchMode.NewGame>());
                Must(Notice()==null && Warned(),"until a newer shared save the panel still says it");
                Head(2);
                Must(!Warned(),"the guest's lobby still says that the last save failed");
            });
            // C14. The host's level-entry question arrives while the guest still stands on the floor before it.
            Row("C14-question-before-level-change",()=>{
                Properties(typeof(dc.libs.Process),"paused destroyed");
                var world=Guid.NewGuid().ToString("N");PairMode.Request();
                var session=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),false);session.SetWorld(world);
                var game=nativeGame=Player(4);Populated(game,"PrisonStart",9);PairNativeIO.RestoreReady(game,game.hero);game.data.money=706;
                var question=new PairConfirmation(Guid.NewGuid(),"draft","author",world,1,true,new("Ossuary",17,4,2,false,""));
                var waits=pairType.GetMethod("AnswerConfirmation",All);var advance=pairType.GetMethod("AdvanceConfirmation",All);
                int replies=0;HeroRecord answer=null;
                void Ask(PairConfirmation q,bool playing=true)
                {
                    replies=0;answer=null;Action<HeroRecord> reply=hero=>{replies++;answer=hero;};
                    if(waits==null)reply(PairNativeIO.CaptureConfirmation(q)); // 4633dfb9: NetNode answered at once
                    else waits.Invoke(null,new object[]{q,playing,reply});
                }
                void Update(){Thread.Sleep(220);advance?.Invoke(null,null);}
                Ask(question);Update();
                Must(replies==0,"the question was refused before the guest could change level");
                game.data.mainLevel=Text("Ossuary");var old=game.hero._level;game.hero._level=null;Update();
                Must(replies==0,"answered while the hero had no level");
                game.hero._level=old;Populated(game,"Ossuary",13);game.data.money=711;Update();Update();
                Must(replies==1 && answer?.Fields.Money==711,"no answer from the floor the question names");
                Ask(question with {World=Guid.NewGuid().ToString("N")});Must(replies==1 && answer==null,"another world must be refused at once");
                Ask(question with {Summary=question.Summary with {Level="Next"}},playing:false);Must(replies==1 && answer==null,"at the title a question waits for nothing");
                game.paused=true;Ask(question with {Summary=question.Summary with {Level="Next"}});game.paused=false;
                Must(replies==1 && answer==null,"a restart hold gets no hero update, so it cannot wait");
                Ask(question with {Summary=question.Summary with {Level="Next"}});var held=pairType.GetField("held",All).GetValue(null);
                held.GetType().GetField("Until",All).SetValue(held,0L);Update();
                Must(replies==1 && answer==null,"an unreachable floor was never refused");
                bool Calls(MethodBase m,string name)=>PatchProcessor.GetOriginalInstructions(m).Any(i=>i.operand is MethodInfo c && c.DeclaringType==pairType && c.Name==name);
                Must(typeof(ModEntry).GetMethods(All).Any(m=>m.Name.EndsWith(".OnHeroUpdate") && Calls(m,"AdvanceConfirmation")) &&
                    typeof(NetNode).GetNestedTypes(All).SelectMany(n=>n.GetMethods(All)).Any(m=>m.Name.Contains("StartPair") && Calls(m,"AnswerConfirmation")),"product wiring");
            });
            Row("B9-guest-exit-hero-after-title",()=>{
                var world=Guid.NewGuid().ToString("N");PairMode.Request();
                var session=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),false);
                session.SetWorld(world);var game=nativeGame=Player(4);
                PairNativeIO.RestoreReady(game,game.hero);game.data.money=706;
                var question=new PairConfirmation(Guid.NewGuid(),"draft","author",world,1,true,
                    new(game.data.mainLevel.ToString(),game.data.gameSeed,game.data.curRunId,2,false,""));
                Stub(l,"IsInActualRun",nameof(SmokeInRun));Stub(l,"ForceExitToMainMenu",nameof(SmokeExit));
                try {
                    inPairWorld=true;titleCalls=0;LobbySession.PairReturnToTitle();
                    nativeGame=null;
                    Must(titleCalls==1 && PairNativeIO.CaptureConfirmation(question)?.Fields.Money==706,
                        "departing guest's newest personal state was unavailable at title");
                    Must(PairNativeIO.CaptureConfirmation(question with { World=Guid.NewGuid().ToString("N") })==null &&
                        PairNativeIO.CaptureConfirmation(question with { Summary=question.Summary with { Run=99 } })==null,
                        "departing guest snapshot matched a different world or run");
                } finally {
                    Hooks.Unpatch(l.GetMethod("IsInActualRun",All),HarmonyPatchType.Prefix,Hooks.Id);
                    Hooks.Unpatch(l.GetMethod("ForceExitToMainMenu",All),HarmonyPatchType.Prefix,Hooks.Id);
                }
            });
            Row("B9-guest-first-durable-host-exit",()=>{
                PairMode.Request();var session=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                session.SetWorld(Guid.NewGuid().ToString("N"));var game=nativeGame=Player(2);
                Stub(l,"IsInActualRun",nameof(SmokeInRun));Stub(l,"ForceExitToMainMenu",nameof(SmokeExit));
                Stub(typeof(dc.Main),"get_Class",nameof(SmokeMainClass));Stub(typeof(dc._Main),"get_ME",nameof(SmokeMain));
                Stub(typeof(dc.Main),"writeSave",nameof(SmokeWrite));
                try {
                    inPairWorld=true;titleCalls=0;
                    smokeWriter=(u,d)=>throw new IOException("exit disk refusal");
                    LobbySession.PairReturnToTitle();
                    Must(titleCalls==0 && inPairWorld,"host left despite refused checkpoint");
                    Populated(game,"Ossuary",13);
                    game.data.money=761;
                    smokeWriter=(u,d)=>put((_,__)=>throw new Exception("manual write"),Text(session.Prefix+PairStore.World),Blob(NativeFile(u,d)));
                    LobbySession.PairReturnToTitle();
                    var waiting=session.Store.Waiting();
                    Must(titleCalls==1 && waiting!=null && HeroRecord.Read(waiting.Files[session.Players.Local.HeroFile],
                        session.Players.Local).Fields.Money==761,"host title did not wait for latest durable hero and world");
                } finally {
                    Hooks.Unpatch(l.GetMethod("IsInActualRun",All),HarmonyPatchType.Prefix,Hooks.Id);
                    Hooks.Unpatch(l.GetMethod("ForceExitToMainMenu",All),HarmonyPatchType.Prefix,Hooks.Id);
                }
            });
            Row("B9-guest-first-loot-no-frozen-cut",()=>{
                PairMode.Request();var session=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                session.AcceptPlay("-",Guid.NewGuid().ToString("N"),false,17);
                Stub(l,"IsInActualRun",nameof(SmokeInRun));Stub(l,"ForceExitToMainMenu",nameof(SmokeExit));
                try {
                    inPairWorld=true;titleCalls=0;
                    LobbySession.ClearStorageNotice();
                    LobbySession.PairReturnToTitle();
                    Must(titleCalls==0 && inPairWorld && session.Captures==0 && session.Store.Waiting()==null &&
                        l.GetField("_storageNotice",All).GetValue(null) is string { Length: >0 },
                        "missing guest cut must keep the host in the run without an Ordinary draft");
                } finally {
                    LobbySession.ClearStorageNotice();inPairWorld=false;
                    Hooks.Unpatch(l.GetMethod("IsInActualRun",All),HarmonyPatchType.Prefix,Hooks.Id);
                    Hooks.Unpatch(l.GetMethod("ForceExitToMainMenu",All),HarmonyPatchType.Prefix,Hooks.Id);
                }
            });
            Row("B9-pair-title-phase",()=>{
                var t=typeof(RunLaunchCoordinator);
                var state=(DeadCellsMultiplayerMod.PortableCore.CoopSessionStateMachine)t.GetField("_state",All).GetValue(null);
                long n=state.TransitionSequence;
                foreach(var phase in new[]{DeadCellsMultiplayerMod.PortableCore.CoopSessionPhase.Lobby,
                    DeadCellsMultiplayerMod.PortableCore.CoopSessionPhase.LaunchCommitted,DeadCellsMultiplayerMod.PortableCore.CoopSessionPhase.LoadingLevel,
                    DeadCellsMultiplayerMod.PortableCore.CoopSessionPhase.Playing})
                    Must(state.TryTransition(phase,++n,"fixture",out var why),why);
                Field(t,"_stateSequence",n);
                RunLaunchCoordinator.RetirePairLaunch(null);
                Must(state.LastReason=="pair_title" && state.TransitionSequence==n+2,"pair returned via "+state.LastReason);
            });
            LobbyUiNative.Bind();
            Row("2-pending-identity",()=>{
                Call(typeof(LobbyRefresh),"Bind");Field(typeof(LobbyRefresh),"_on",true);Field(l,"_inHostStatusMenu",true);
                PairMode.Request();
                var faults=LobbyRefresh.Stats()["faults"];var builds=LobbyRefresh.Stats()["rebuilds"];
                for(int i=0;i<10;i++)Call(typeof(LobbyRefresh),"AfterShowHost");
                var s=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),true);
                Call(typeof(LobbyRefresh),"AfterShowHost");
                var stats=LobbyRefresh.Stats();
                Console.WriteLine("B8 refresh faults="+(stats["faults"]-faults)+" tripped="+stats["tripped"]+" rebuilds="+(stats["rebuilds"]-builds));
                Must(stats["faults"]==faults && stats["tripped"]==0 && stats["rebuilds"]==builds+11,"refresh tripped while waiting for proof");
            });
            foreach(bool ru in new[]{false,true})Row("3-pair-status-"+(ru?"ru":"en"),()=>{
                smokeRussian=ru;panel.Clear();buttons.Clear();
                PairMode.Request();var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);
                LobbySession.NetRef=node;
                var problem=(PairProblem)typeof(NetNode).GetField("_pairProblem",All).GetValue(node);
                var player=PlayerId.Lan(Guid.NewGuid());
                try {new PairIdentity(player,player);} catch(InvalidDataException e){problem.Raise(e.Message);}
                Call(l,"DrawPairPanel",Blank<TitleScreen>(),true);
                string[] lines=Status();
                Must(lines.Any(x=>x.Contains(ru?expectedRu:"Duplicate or mixed pair identity")),"beta view omitted the localized refusal");
            });
            Field(l,"_pairOptions",false);
            Stub(typeof(NetNode),"get_IsAlive",nameof(SmokeAlive));
            Stub(typeof(NetNode),"TryGetRemoteUserSnapshots",nameof(SmokeRemotes));
            Stub(l,"TryGetLocalContinueReadiness",nameof(SmokeLocal));
            foreach(bool ru in new[]{false,true})Row("4-ordinary-continue-"+(ru?"ru":"en"),()=>{
                smokeRussian=ru;panel.Clear();buttons.Clear();
                var node=(NetNode)Activator.CreateInstance(typeof(NetNode),true);LobbySession.NetRef=node;
                var states=(System.Collections.IDictionary)l.GetField("_remoteCoopStates",All).GetValue(null);
                states[2]=new LobbySession.RemoteCoopState("world",false);
                Must(!LobbySession.IsHostContinueCompatible(out var why) && why=="Client has no continue save","missing save admitted");
                LobbySession.ShowHostStatusMenu(Blank<TitleScreen>());var lines=Status();
                Must(lines.Any(x=>x.Contains(ru?"У гостя нет":"Guest has no") && x.Contains(ru?"Прогресс пары":"Pair progress")),
                    "disabled Continue lacks visible reason and alternative");
                // The same co-op id and a file in the guest's slot do not make it the host's run.
                states[1]=states[2]=new LobbySession.RemoteCoopState("world",true);
                Must(!LobbySession.IsHostContinueCompatible(out why) && why=="Client has no continue save","an unrelated guest file admitted two players");
                Must(!LobbySession.CanClientAcceptContinueLaunchLocked(out _),"the guest may load its own slot file");
                smokeAlone=true;
                try {Must(LobbySession.IsHostContinueCompatible(out why) && why=="OK","host alone refused: "+why);}
                finally {smokeAlone=false;}
            });
            foreach(bool ru in new[]{true,false})Row("5-version-dialog-"+(ru?"ru":"en"),()=>{
                smokeRussian=ru;panel.Clear();buttons.Clear();
                LobbySession.NotifyProtocolMismatch("TwinCells-0.5.1-beta.1",111,"TwinCells-0.5.2-beta.1",112,NetRole.Client);
                var q=(Dictionary<string,Action>)typeof(MainThreadPump).GetField("_coalescedMainThreadActions",All).GetValue(null);
                q["ui:protocol-mismatch"]();
                var text=panel.Cast<object>().Select(i=>(string)i.GetType().GetField("Text",All).GetValue(i));
                Must(text.Contains(ru?"Другой игрок: TwinCells-0.5.1-beta.1 (протокол 111). Вы: TwinCells-0.5.2-beta.1 (протокол 112).":
                    "Other player: TwinCells-0.5.1-beta.1 (protocol 111). You: TwinCells-0.5.2-beta.1 (protocol 112)."),"dialog detail wrong language or identity");
            });
        }
        finally {PairMode.Leave();foreach(var p in Buffers)Marshal.FreeHGlobal(p);}
        if(errors.Count!=0)throw new Exception("B8 failed: "+string.Join(", ",errors));
    }
#endif

    static void Replay()
    {
        var a=PlayerId.Lan(Guid.NewGuid());var b=PlayerId.Lan(Guid.NewGuid());var ga=Player(2);var gb=Player(5);
        var ah=NativeHero.Capture(a,ga);var bh=NativeHero.Capture(b,gb);
        Check(ah.Fields.Cells==22 && bh.Fields.Cells==55 && ah.Fields.Money==200 && bh.Fields.Money==500,"distinct native pocket cells and gold");
        Check(ah.Fields.Blueprints.Single()=="Plan2" && bh.Fields.Blueprints.Single()=="Plan5","distinct unbanked blueprints");
        var named=new Dictionary<string,string>{{"user_3.dat","solo"},{"MSave/user_3.dat","manual"},{"MSave/user_3.coop.json","{\"CoopId\":\"manual\"}"},{"customGameData_3.json","{}"},{"options.json","{\"curSlot\":3}"},{"TwinCells.Settings.json","{\"fixture\":1}"}};
        foreach(var kv in named){var p=Path.Combine(root,kv.Key);Directory.CreateDirectory(Path.GetDirectoryName(p));File.WriteAllText(p,kv.Value);}
        string Hash(string p)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root,p))));
        var before=named.Keys.ToDictionary(k=>k,Hash);
        int fallbacks=0;
        String Original(int? slot){fallbacks++;return Text("user_"+slot+".dat");}
        Check(!PairMode.Enabled && LobbySession.Hook__Save_fileName(Original,3).ToString()=="user_3.dat","off solo native slot hook");
        LobbySession._forceMultiplayerSaveStore=true;
        Check(LobbySession.Hook__Save_fileName(Original,3).ToString()=="MSave/user_3.dat" &&
            MUser.GetCoopIdForSlot(3)=="manual" && LobbySession.GetCustomGameDataRelativePath(3)=="customGameData_3.json","off manual slot, metadata and custom routing");
        Check(!Directory.Exists(Path.Combine(root,"TwinCells")),"off routes created no pair store");
        PairMode.Request();
#if BASELINE
        try {LobbySession.Hook__Save_fileName(Original,3);throw new Exception("unbound selection fell through");} catch(InvalidOperationException){}
#else
        Check(LobbySession.Hook__Save_fileName(Original,3).ToString().StartsWith("TwinCells/Pairs/",StringComparison.Ordinal),"unbound virtual path refused");
#endif
        Check(fallbacks==1,"unbound pair never falls back to solo");
        var session=PairMode.Bind(root,new(a,b),true);var coop=Guid.NewGuid().ToString("N");
        MUser.SetCoopId(coop);
        Check(LobbySession.Hook__Save_fileName(Original,3).ToString()==session.Prefix+PairStore.World &&
            MUser.GetCoopIdForSlot(3)==coop,"bound pair path and virtual metadata");
        Check(PairNativeIO.Component("customGameData_3.json")==PairStore.Custom &&
            PairNativeIO.Component("customGameData_3_customPreset_2.json")==PairStore.Preset(2),"native custom rules and presets routed");
        var put=typeof(PairNativeIO).GetMethod("Put",All).CreateDelegate<Hook__File.hook_saveBytes>();
        var get=typeof(PairNativeIO).GetMethod("Get",All).CreateDelegate<Hook__File.hook_getBytes>();
        var exists=typeof(PairNativeIO).GetMethod("Exists",All).CreateDelegate<Hook__File.hook_exists>();
        void UnexpectedWrite(String path,Bytes bytes)=>throw new Exception("Escaped native write "+path);
        Bytes UnexpectedRead(String path)=>throw new Exception("Escaped native read "+path);
        bool UnexpectedExists(String path)=>throw new Exception("Escaped native exists "+path);
        put(UnexpectedWrite,Text("customGameData_3.json"),Blob("{}"u8.ToArray()));
        put(UnexpectedWrite,Text("customGameData_3_customPreset_2.json"),Blob("{\"cells\":2}"u8.ToArray()));
        Check(exists(UnexpectedExists,Text("customGameData_3_customPreset_2.json")) &&
            NativeHero.CopyBytes(get(UnexpectedRead,Text("customGameData_3_customPreset_2.json")),128).SequenceEqual("{\"cells\":2}"u8.ToArray()),"actual native File save/exists/read of pair preset");
        var violations=new List<string>();
        void Review(bool ok,string name){Console.WriteLine((ok?"PASS ":"FAIL ")+name);if(!ok)violations.Add(name);}
        nativeGame=ga;ga.user.mainGameData=Player(8).data;
        int nativeWrites=0,nativeReads=0,nativeLaunch=0;
        try {PairNativeIO.Save((u,only)=>put((path,bytes)=>nativeWrites++,Text("user_3.dat"),Blob(new byte[]{1})),ga.user,false);}
        catch(Exception){}
        Review(nativeWrites==0,"wrong native slot refused before writer");
        try {get(path=>{nativeReads++;return Blob(new byte[]{1});},Text("MSave/user_3.dat"));}catch(Exception){}
        Review(nativeReads==0,"manual slot refused before reader");
        try {LobbySession.OnMainLaunchGame((_,__,___,____)=>nativeLaunch++,null,Blank<dc.LaunchMode.LoadSave>(),null,null);}catch(InvalidOperationException){}
        Review(nativeLaunch==0 && !session.NeedsRestore,"direct LoadSave without agreement refused before orig");
#if BASELINE
        session.ConfirmPeer(b,coop,4,17,1,bh.Encode());
#endif
        byte[] emitted=null;
        PairPinnedWriter.Payload[] emittedBodies=null;
        void SaveBytes(dc.User u,bool onlyGameData)
        {
            emitted=NativeFile(u,onlyGameData,out emittedBodies);
            put(UnexpectedWrite,LobbySession.Hook__Save_fileName(Original,3),Blob(emitted));
        }
        var uncensored=NativeFile(ga.user,false);
        var rawBodies=PairPinnedWriter.Bodies(ga.user);
        PairNativeIO.Save(SaveBytes,ga.user,false);
#if !BASELINE
        session.ConfirmPeer(b,coop,4,17,session.PendingChallenge.Value,bh.Encode());
#endif
        session.Flush();var from=session.Store.Read(session.Store.Head.Hash);
        var stored=from.Files[PairStore.World];
        var projectedBodies=emittedBodies;
        Console.WriteLine("PINNED WRITERS full="+string.Join(",",rawBodies.Select(p=>p.Name+"="+p.Bytes.Length))+
            " shared="+string.Join(",",projectedBodies.Select(p=>p.Name+"="+p.Bytes.Length)));
        Review(rawBodies.Single(p=>p.Name=="hero").Bytes.Length>0 &&
            projectedBodies.Single(p=>p.Name=="hero").Bytes.Length==0 &&
            !PairPinnedWriter.Equal(rawBodies,projectedBodies),
            "complete pinned instance writers remove the host body and personal data bytes");
        Console.WriteLine("PROJECTION full="+Convert.ToHexString(SHA256.HashData(uncensored))+
            " stored="+Convert.ToHexString(SHA256.HashData(stored)));
        Review(!stored.SequenceEqual(uncensored),"native shared bytes differ from full host projection");
        if(stored.SequenceEqual(uncensored))Console.WriteLine("Original projection contains Hero/backup/world personal fields");
        bool clean=!stored.SequenceEqual(uncensored);
        var parsed=ParseFile(Blob(stored),clean);
        Review(parsed.mainGame.hero.inventory==null && parsed.mainGame.hero.goldCombo==0 && parsed.mainGame.data.money==0 &&
            parsed.mainGameData.inventory?.items?.length==0 && parsed.mainGameData.cells==0 && parsed.mainGameData.heroInfection==0 &&
            parsed.heroSkin==null,"both GameData copies and complete Hero body neutral");
        using(var rec=JsonDocument.Parse(from.Files[a.HeroFile]))
        {
            var f=rec.RootElement.GetProperty("Fields");
            Review(f.TryGetProperty("HeroInfection",out var inf) && inf.GetDouble()==1 &&
                f.TryGetProperty("GoldCombo",out var combo) && combo.GetInt32()==34,
                "owner record contains pinned infection and goldCombo");
        }
        Review(uncensored.SequenceEqual(NativeFile(ga.user,false)),"live owner and independent backup restored after projection");
        if(violations.Count!=0)throw new Exception("Review regressions: "+string.Join(", ",violations));
        Check(from.Manifest.HasRun && from.Manifest.Summary.Seed==17 && SameHero(ah,HeroRecord.Read(from.Files[a.HeroFile],a)) &&
            SameHero(bh,HeroRecord.Read(from.Files[b.HeroFile],b)),"pinned projection and owner records published together");
        try {PairNativeIO.Save((u,only)=>{},ga.user,true);throw new Exception("missing output accepted");} catch(IOException){}
        Check(session.Revision==from.Hash,"native save without File output cannot publish");
#if !BASELINE
        var variant=Player(7);variant.user.mainGameData=Player(9).data;
        variant.data.legendaryMobBonus=ga.data.legendaryMobBonus;variant.data.legendaryAltarBonus=ga.data.legendaryAltarBonus;
        variant.user.mainGameData.legendaryMobBonus=ga.user.mainGameData.legendaryMobBonus;
        variant.user.mainGameData.legendaryAltarBonus=ga.user.mainGameData.legendaryAltarBonus;nativeGame=variant;
        PairNativeIO.Save(SaveBytes,variant.user,false);
        Check(emitted.SequenceEqual(stored),"changing the entire host and backup produces identical shared projection bytes");
        Check(!PairPinnedWriter.Equal(rawBodies,PairPinnedWriter.Bodies(variant.user)) &&
            PairPinnedWriter.Equal(projectedBodies,emittedBodies),
            "distinct raw heroes yield byte-identical complete pinned instance payloads in both shared data roots");
        var previous=session.PendingChallenge.Value;nativeGame=ga;
        try
        {
            PairNativeIO.Save((u,only)=>NativeProjection.WriteData((d,s)=>throw new IOException("fixture"),ga.data,null),ga.user,false);
            throw new Exception("injected nested serializer fault accepted");
        }
        catch(IOException){}
        Check(NativeFile(ga.user,false).SequenceEqual(uncensored),"native serializer fault restores live fields and references");
        try
        {
            PairNativeIO.Save((u,only)=>Edge(null,ga.hero.inventory,out _),ga.user,false);
            throw new Exception("private alias escaped");
        }
        catch(InvalidDataException){}
        Check(session.Revision==from.Hash,"shared edge to owned inventory fails closed");
        ((ItemProgress)ga.user.itemMeta.itemProgress.getDyn(0)).investedCells+=10;
        gb.hero.cells-=10;bh=NativeHero.Capture(b,gb);
        PairNativeIO.Save(SaveBytes,ga.user,false);session.Flush();
        Check(session.Revision==from.Hash,"ten-cell spend held until B confirms this save");
        try { session.ConfirmPeer(b,coop,4,17,previous,bh.Encode());throw new Exception("superseded checkpoint published"); }
        catch(InvalidDataException){}
        session.ConfirmPeer(b,coop,4,17,session.PendingChallenge.Value,bh.Encode());session.Flush();
        from=session.Store.Head;
#endif
        PairMode.Leave();
        PairMode.Request();session=PairMode.Bind(root,new(b,a),true);
        session.Reconcile(from.Hash);
        LobbySession.OnMainLaunchGame((_,__,___,____)=>nativeLaunch++,null,Blank<dc.LaunchMode.LoadSave>(),null,null);
        Check(nativeLaunch==1 && session.NeedsRestore,"agreed direct launch arms exactly once before orig");
        Game Load()
        {
#if BASELINE
            return ParseFile(get(UnexpectedRead,Text(session.Prefix+PairStore.World)),false).mainGame;
#else
            var content=get(UnexpectedRead,Text(session.Prefix+PairStore.World));
            int calls=0;
            try { PairNativeIO.ReadSave(x=>{calls++;return ga.user;},Blob(new byte[]{1})); }catch(InvalidDataException){}
            Check(calls==0,"foreign native bytes refused before parser");
            return PairNativeIO.ReadSave(x=>ParseFile(x,true),content).mainGame;
#endif
        }
        var newHost=Load();
        PairNativeIO.RestoreReady(newHost,newHost.hero);
        Check(!File.Exists(Path.Combine(session.Store.Root,"loading-v2")) && !session.NeedsRestore,"SaveGuard cleared only after local restore");
        var failures=new List<string>();
        void Decision(Action test)
        {
            try { test(); } catch(Exception ex) { failures.Add(ex.Message); Console.WriteLine("FAIL fix2 regression "+ex.Message); }
        }
        Decision(()=>CheckPersonalFields(newHost,5,"B as host"));
        Decision(()=>CheckCustomModeProfileRoute(session,newHost.user));
        var after=NativeHero.Capture(b,newHost);
        Check(SameHero(bh,after),"B hosts A and all B fields and equipment survive");
        var left=(InventItem)newHost.hero.inventory.items.getDyn(0);var right=(InventItem)newHost.hero.inventory.items.getDyn(1);
        Check(ReferenceEquals(left.pairedItem,right)&&ReferenceEquals(right.pairedItem,left)&&ReferenceEquals(left.altItem,right)&&
            left.permanentId!=right.permanentId,"equipped slots, paired and alternate item aliases");
        var progress=(ItemProgress)newHost.user.itemMeta.itemProgress.getDyn(0);
        Check(progress.investedCells==18 && after.Fields.Cells==45 && progress.unlocked && newHost.user.bossRuneActivated==2 &&
            newHost.user.userStats.runs==4,"BA native projection restored 18 invested / 45 pocket after 10 spent from 8 / 55");
        PairMode.Leave();PairMode.Request();session=PairMode.Bind(root,new(a,b),false);
        session.Reconcile(from.Hash);session.BeginContinue();var newClient=Load();
        PairNativeIO.RestoreReady(newClient,newClient.hero);
        Decision(()=>CheckPersonalFields(newClient,2,"A as client"));
        Check(SameHero(ah,NativeHero.Capture(a,newClient)),"A rejoins as client with all A fields and equipment");
        try {PairNativeIO.Save(SaveBytes,newClient.user,false);throw new Exception("client saved host world");} catch(InvalidOperationException){}
        Check(session.Revision==from.Hash,"client cannot publish its reconstructed world");
#if !BASELINE
        // A new game uses the same agreed pair profile while discarding its old run.
        session.BeginNewGame();
        var newProfile=PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),get(UnexpectedRead,Text(session.Prefix+PairStore.World))));
        Check(newProfile.mainGame==null && newProfile.mainGameData==null && newProfile.bossRuneActivated==2,
            "agreed NewGame reads shared profile with no previous run");
        PairNativeIO.GetGame((m,mode)=>newClient,null,Blank<dc.LaunchMode.NewGame>());

        int bypass=0;
        try { PairNativeIO.GetGame((m,mode)=>{bypass++;return ga;},null,Blank<dc.LaunchMode.LoadSave>()); }catch(InvalidOperationException){}
        try { PairNativeIO.TryLoad(()=>{bypass++;return ga.user;}); }catch(InvalidOperationException){}
        Check(bypass==0,"direct getGame and tryLoad refuse unarmed native callers");
#endif
        PairMode.Leave();
#if !BASELINE
        // Repeat the same pinned loader on a second, cold PAIR root with two
        // different native records. Only the HUD call needs a VM stand-in.
        Stub(typeof(Hero),"hudSetMoney",nameof(Skip));
        HeroRecord Money(HeroRecord record,int money) => record with {Fields=record.Fields with {Money=money}};
        var shared=new Dictionary<string,byte[]>(from.Files)
        {
            [a.HeroFile]=Money(ah,7).Encode(), [b.HeroFile]=Money(bh,211).Encode(),
            [PairStore.SharedLoot]=JsonSerializer.SerializeToUtf8Bytes(new PairSharedLoot(1,17,70))
        };
        var lootRoot=Path.Combine(root,"cold");
        PairMode.Request();session=PairMode.Bind(lootRoot,new(a,b),true);
        var saved=session.Store.Commit(coop,true,from.Manifest.Summary with {CoopMode=1},shared);
        PairMode.Leave();
        var runType=typeof(TwinCells.Modes.SharedLoot.SharedLootRun);
        var currentRun=runType.GetField("current",All);
        var currentNet=typeof(LobbySession).GetField("<NetRef>k__BackingField",All);
        var oldNet=currentNet.GetValue(null);
        foreach(bool host in new[]{true,false})
        {
            var owner=host?a:b;
            var expected=host?ah:bh;
            PairMode.Request();session=PairMode.Bind(lootRoot,new(owner,host?b:a),host);
            var net=(NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
            currentNet.SetValue(null,net);
            var mode=Activator.CreateInstance(runType,All,null,new object[]{net,coop},null);
            currentRun.SetValue(null,mode);
            try
            {
                session.Reconcile(saved.Hash);
                session.AcceptPlay(saved.Hash,coop,true,101);
                session.BeginContinue();
                var loaded=Load();
                Check(session.AwaitingLootHero && session.LoadingHero().Fields.Money==(host?7:211),"cold saved personal money");
                PairNativeIO.RestoreReady(loaded,loaded.hero);
                Check(!session.AwaitingLootHero && !session.NeedsRestore && session.LootRevision==17 &&
                    loaded.data.money==70 && (int)runType.GetField("moneyDepth",All).GetValue(mode)==0 &&
                    SameHero(Money(expected,70),NativeHero.Capture(owner,loaded)),
                    $"cold PAIR host={host} stored={(host?7:211)} projected=70 cells={loaded.hero.cells} inventory and guard restored");
            }
            finally
            {
                currentRun.SetValue(null,null);
                currentNet.SetValue(null,oldNet);
                PairMode.Leave();
            }
        }
        Decision(()=>CheckDeathRewards(a,b));
        Decision(()=>CheckWaitingStatus(a,b));
        if(failures.Count>0)throw new Exception(string.Join(" | ",failures));
        CheckBackup(a,b);
#endif
#if !BASELINE
        PairMode.Request();session=PairMode.Bind(root,new(a,PlayerId.Lan(Guid.NewGuid())),true);
        var freshStarts=0;
        session.BeginNewGame();
        var fresh=PairNativeIO.GetGame((m,mode)=>{
            var old=PairNativeIO.TryLoad(()=>throw new Exception("looked up a native manual slot"));
            if(old!=null)throw new Exception("new pair inherited previous host");
            freshStarts++;return Player(1);
        },null,Blank<dc.LaunchMode.NewGame>());
        Check(freshStarts==1 && fresh.hero.cells==11 && !session.ProfileLaunch,"first AC join enters native fresh-game path with an empty pair profile");
        PairMode.Leave();
#endif
        foreach(var p in before){var now=Hash(p.Key);Check(now==p.Value,"unchanged "+p.Key+" sha256="+now);}
    }
}
