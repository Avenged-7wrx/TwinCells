using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using DeadCellsMultiplayerMod;using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
// Run-time half of CoopDiagPinTable: resolves every pinned base-mod / HaxeProxy method and field and refuses to install
// unless each one is exactly the reviewed one (IL length + SHA-256, static-ness, field type). Read-only.
public static class CoopDiagPins
{
    const BindingFlags All=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly;
    public static readonly Dictionary<string,MethodBase> Methods=new(StringComparer.Ordinal);
    public static readonly Dictionary<string,FieldInfo> Fields=new(StringComparer.Ordinal);

    // M1 PIN: FileSha256 (CoopPackRuntime.PackPins.Sha256) is deleted with the pins it served.

    public static void Verify(Assembly baseMod,Assembly haxeProxy,string nativePath)
    {
        // M1 PIN (migration design 2.1 row 3, port review 2.4): the base-release check (version 0.5.1.0 and SHA-256
        // 378BE6B0 of the base assembly) is deleted: TwinCells.dll is the base now.
        // M1 PIN: the hlboot.dat check (A37869A3) is deleted: src/Startup/EnvironmentPins.cs checks it once, at start-up.
        // (the parameters stay, so the CoopDiagHooks.Install call keeps its SRC line)
        Methods.Clear();Fields.Clear();
        foreach(var row in Calls)
        {
            // M1: the declaring type is typed (CoopDiagPinTable's type-name strings and assembly column are gone)
            var type=row.Type;
            MethodBase[] found=row.Method==".ctor"
                ?type.GetConstructors(All).Where(c=>!c.IsStatic&&c.GetParameters().Length==row.Params).Cast<MethodBase>().ToArray()
                :type.GetMethods(All).Where(m=>m.Name==row.Method&&m.GetParameters().Length==row.Params).Cast<MethodBase>().ToArray();
            if(found.Length!=1)throw new InvalidOperationException("Pinned method not unique: "+row.Type+"."+row.Method+" ("+found.Length+")");
            var method=found[0];
            if(method.IsStatic!=row.Static)throw new InvalidOperationException("Pinned method static-ness changed: "+row.Key);
            // M1 PIN: the IL length and SHA-256 body check (MethodBody.GetILAsByteArray, which G6 forbids) is deleted with the
            // pin table (migration design 2.1 row 3: 38 hex lines and 2 GetIL lines of part 3).
            //
            Methods.Add(row.Key,method);
        }
        foreach(var row in FieldRows)
        {
            var type=row.Type;   // M1: typed, as above
            var field=type.GetField(row.Name,All)??throw new InvalidOperationException("Pinned field missing: "+row.Type+"."+row.Name);
            if(field.IsStatic!=row.Static)throw new InvalidOperationException("Pinned field static-ness changed: "+row.Key);
            if(row.FieldType!=null&&field.FieldType.FullName!=row.FieldType)throw new InvalidOperationException("Pinned field type changed: "+row.Key);
            Fields.Add(row.Key,field);
        }
        // The generic field types (left null in the table).
        Require(typeof(IDictionary).IsAssignableFrom(Fields["remoteDowned"].FieldType)&&typeof(ICollection).IsAssignableFrom(Fields["remoteDowned"].FieldType),"remoteDowned");
        Require(Fields["bossLevels"].FieldType==typeof(HashSet<string>),"bossLevels");
        Require(Fields["tracked"].FieldType==typeof(List<dc.en.Mob>),"tracked");
        Require(Fields["scratch"].FieldType==typeof(List<dc.en.Mob>),"scratch");
        // Return types of the read-only calls this part makes through delegates.
        Require(((MethodInfo)Methods["isDowned"]).ReturnType==typeof(bool)&&((MethodInfo)Methods["inRun"]).ReturnType==typeof(bool),"bool queries");
        Require(((MethodInfo)Methods["isBossMob"]).ReturnType==typeof(bool)&&Methods["isBossMob"].GetParameters()[0].ParameterType==typeof(dc.en.Mob),"isBossMob");
        Require(((MethodInfo)Methods["showPerf"]).ReturnType==typeof(bool)&&((MethodInfo)Methods["bossTraceSetting"]).ReturnType==typeof(bool),"settings getters");
        // M1: the shape checks of the patched methods (ready and rx return bool; slot, pass and check parameter names and
        // types) leave with their rows: each target is typed with its parameter types at its CoopDiagHooks.Patch site
        // (HookHub.Method / HookHub.Dccm match them exactly), the return values and the parameters that SlotPre, PassPre
        // and AfterReady bind by name (slot; preferBoss, preferActive, includeAll; __result) are checked by Harmony when it
        // patches, and CheckFinal binds no parameter of InheritanceManager.Check (port review 2.4).
        //
    }
    static void Require(bool ok,string what){if(!ok)throw new InvalidOperationException("Pinned shape changed: "+what);}
    public static T Call<T>(string key) where T:Delegate=>(T)Delegate.CreateDelegate(typeof(T),(MethodInfo)Methods[key]);

    // M1 (migration design 2.1 row 3; port review 2.3, 2.4; D-M1-05): the read-only rows of the deleted CoopDiagPinTable
    // that CoopDiagSnapshot reads through Call<T>(key) and Fields[key], with typed declaring types; their member names stay
    // strings (private members of the old code stay reflective by name), and each is resolved with SRC's refusals above
    // (exactly one declared match by name and parameter count, static-ness, field type). Not bound any more: the 23 patch
    // rows (typed at their CoopDiagHooks.Patch sites) and the rows only the IL pins used (netAlive, netHost, instance,
    // net, me: NetNode.IsAlive, NetNode.IsHost, ModEntry.Instance, ModEntry._net and ModEntry.me are typed where
    // CoopDiagSnapshot reads them).
    static readonly (string Key,Type Type,string Method,int Params,bool Static)[] Calls=
    {
        ("isDowned",typeof(ModEntry),nameof(ModEntry.IsLocalPlayerDowned),0,true),
        ("inRun",typeof(LobbySession),nameof(LobbySession.IsInActualRun),0,true),
        ("isBossMob",typeof(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers),nameof(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossMob),1,true),
        ("showPerf",typeof(MultiplayerSettingsStorage),"get_ShowPerfLogs",0,true),
        ("bossTraceSetting",typeof(MultiplayerSettingsStorage),"get_DebugBossSyncTrace",0,true),
    };
    static readonly (string Key,Type Type,string Name,string FieldType,bool Static)[] FieldRows=
    {
        ("doorToken",typeof(ModEntry),"_localLastDoorMarkerToken","System.Int32",false),
        ("doorLevel",typeof(ModEntry),"_localLastDoorMarkerLevelId","System.String",false),
        ("remoteDowned",typeof(ModEntry),"_remoteDowned",null,false),   // Dictionary<int,ModEntry+RemoteDownedState>: only Count is read
        ("bossLevels",typeof(ModEntry),"BossLevelIds",null,true),       // HashSet<string>: checked above
        ("levelToken",typeof(MS),"s_levelIdentityToken","System.Int32",true),
        ("levelReady",typeof(MS),"s_levelIdentityReady","System.Boolean",true),
        ("tracked",typeof(MS),"trackedMobs",null,true),            // List<dc.en.Mob>
        ("sync",typeof(MS),"Sync","System.Object",true),
        ("scratch",typeof(MS),"s_batchMobsScratch",null,true),     // List<dc.en.Mob>
        ("registrySendFrame",typeof(MS),"s_lastHostMobRegistrySendFrame","System.Double",true),
    };
}
