// Offline instrumentation at the managed edge of the pinned proxy. The game and its native VM are never initialized.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Reflection;
using HarmonyLib;

public static class SharedLootProbe
{
    private static readonly Harmony Patches = new("twincells.offline.sl4");
    private static readonly Dictionary<int,Delegate> Active = new();
    public static readonly List<string> Applied = new();
    public static int Adds, Removes, GameThread, FailAt;
    private static readonly Stack<int> Order = new();
    public static bool UseModeReceiver;
    public static int Count => Active.Count;

    public static void Install(Type helper, Type run)
    {
        GameThread = Environment.CurrentManagedThreadId;
        Patch(helper, "AddHook", nameof(Add));
        Patch(helper, "RemoveHook", nameof(Remove));
        Patch(run, "Receive", nameof(Apply));
    }

    private static void Patch(Type type, string target, string prefix) =>
        Patches.Patch(AccessTools.DeclaredMethod(type,target), prefix: new HarmonyMethod(typeof(SharedLootProbe),prefix));

    public static long ClosedFrameBytes(Action frame)
    {
        for(int i=0;i<20000;i++) frame();
        long start=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<1000000;i++) frame();
        return GC.GetAllocatedBytesForCurrentThread()-start;
    }

    private static void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != GameThread) throw new InvalidOperationException("off game thread");
    }

    private static bool Add(int __0, Delegate __1)
    {
        CheckThread();
        if (FailAt == Active.Count+1) throw new InvalidOperationException("seeded install failure");
        Active.Add(__0,__1);
        Order.Push(__0);
        Adds++;
        return false;
    }

    private static bool Remove(int __0, Delegate __1)
    {
        CheckThread();
        if (Order.Pop() != __0 || !Active.Remove(__0,out var added) || !added.Equals(__1)) throw new InvalidOperationException("unbalanced native event");
        Removes++;
        return false;
    }


    private static int originalCalls, constructed, retired;
    private static bool ConstructStandIn() { constructed++; return false; }
    private static bool RetireStandIn() { retired++; return false; }
    public static void CountOriginal() => originalCalls++;
    public static bool FixturePointer(object __instance, ref IntPtr __result)
    {
        __result = (IntPtr)RuntimeHelpers.GetHashCode(__instance);
        return false;
    }
    public static bool FixtureUid(ref int __result) { __result=1; return false; }

    // Run the shipped factory against every concrete pinned enum arm. Only the two native operations
    // of a suppressed drop are replaced. The host, disabled, personal and materialization paths call orig.
    public static int FactoryMatrix(Assembly mod, Assembly proxy)
    {
        Type native = mod.GetType("TwinCells.Modes.SharedLoot.NativeLoot", true)!;
        Type loot = proxy.GetType("dc.en.Loot", true)!;
        Type entity = proxy.GetType("dc.Entity", true)!;
        Type level = proxy.GetType("dc.pr.Level", true)!;
        var pointer = AccessTools.PropertyGetter(level,"HashlinkPointer").GetBaseDefinition();
        Patches.Patch(AccessTools.DeclaredMethod(pointer.DeclaringType,pointer.Name),
            prefix: new HarmonyMethod(typeof(SharedLootProbe),nameof(FixturePointer)));
        var ctor = AccessTools.DeclaredConstructor(loot, new[] {level, typeof(int), typeof(int)});
        Patches.Patch(ctor, prefix: new HarmonyMethod(typeof(SharedLootProbe), nameof(ConstructStandIn)));
        Patch(entity, "destroy", nameof(RetireStandIn));
        Patch(entity, "get___uid", nameof(FixtureUid));
        var create = AccessTools.DeclaredMethod(native, "Create");
        Type origType = create.GetParameters()[0].ParameterType;
        var args = origType.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        var orig = Expression.Lambda(origType, Expression.Block(
            Expression.Call(typeof(SharedLootProbe), nameof(CountOriginal), Type.EmptyTypes),
            Expression.Constant(null,loot)), args).Compile();
        Type tag = create.GetParameters()[1].ParameterType;
        var ported = new HashSet<string>{"MoneyGold","MoneyGem","MoneyGoldCombo","MoneyGemCombo","GenericCell","GenericCellBonus"};
        int checks=0;
        var mode = RuntimeHelpers.GetUninitializedObject(native);
        var matches=AccessTools.Field(native,"unmatchedHost");
        var specType=mod.GetType("TwinCells.Modes.SharedLoot.LootSpawn",true)!;
        var kindType=mod.GetType("TwinCells.Modes.SharedLoot.SliceKind",true)!;
        var replica=RuntimeHelpers.GetUninitializedObject(loot);
        var fixtureLevel = RuntimeHelpers.GetUninitializedObject(level);
        AccessTools.Field(native,"log").SetValue(mode, (Action<string>)(_ => {}));
        AccessTools.Field(native,"fail").SetValue(mode, (Action<Exception>)(e => throw e));
        foreach (var arm in tag.GetNestedTypes().Where(t => tag.IsAssignableFrom(t)))
        {
            object type = RuntimeHelpers.GetUninitializedObject(arm);
            foreach (string context in new[]{"client","host","off","personal","replay","unpaired","closed","no-record"})
            {
                var index=Activator.CreateInstance(matches.FieldType,true)!;
                matches.SetValue(mode,index);
                if(context!="no-record" && ported.Contains(arm.Name))
                {
                    var kind=arm.Name.Contains("Gem")?"Gem":arm.Name.Contains("Cell")?"Cell":"Gold";
                    var spec=Activator.CreateInstance(specType)!;
                    AccessTools.Property(specType,"Kind").SetValue(spec,Enum.Parse(kindType,kind));
                    AccessTools.Property(specType,"Producer").SetValue(spec,"M7");
                    AccessTools.Method(index.GetType(),"Add").Invoke(index,new[]{spec,replica});
                }
                AccessTools.Field(native,"LiveLevel").SetValue(mode,context=="closed" ? null : fixtureLevel);
                AccessTools.Field(native,"Source").SetValue(mode,context=="unpaired" ? null : "M7");
                AccessTools.Field(native,"host").SetValue(mode,context=="host");
                AccessTools.Field(native,"Enabled").SetValue(mode,context!="off");
                AccessTools.Field(native,"personalDepth").SetValue(mode,context=="personal" ? 1 : 0);
                AccessTools.Field(native,"replayDepth").SetValue(mode,context=="replay" ? 1 : 0);
                originalCalls=constructed=retired=0;
                object result=create.Invoke(mode,new object?[]{orig,type,fixtureLevel,1,2})!;
                bool suppress=context=="client" && ported.Contains(arm.Name);
                if (originalCalls != (suppress?0:1) || constructed != (suppress?1:0) ||
                    retired != constructed || (result != null) != suppress)
                    throw new InvalidOperationException(context+" "+arm.Name+" orig="+originalCalls+" constructed="+constructed+" retired="+retired);
                checks++;
            }
        }
        if (checks!=96) throw new InvalidOperationException("unexpected factory coverage "+checks);
        return checks;
    }


    // Drive the real DLL's host channel up to its limit without entering a native world.
    public static string OverflowRecord(Assembly mod, string coop)
    {
        Type T(string name) => mod.GetType("TwinCells.Modes.SharedLoot."+name, true)!;
        Type channelType = T("LootChannel"), spawnType = T("LootSpawn");
        Type onSpawn = typeof(Action<,>).MakeGenericType(typeof(string),spawnType);
        var ignore = Expression.Lambda(onSpawn, Expression.Empty(), Expression.Parameter(typeof(string)), Expression.Parameter(spawnType)).Compile();
        var sent = new List<string>();
        var channel=Activator.CreateInstance(channelType, BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public,
            null,new object[]{true,coop,(Action<string>)sent.Add,ignore,(Action<string>)(_=>{})},null)!;
        var ticket=Activator.CreateInstance(T("CsfLootEpoch"),"00000000000000000000000000000002",1L,1,1,"fixture",42d)!;
        var world=Activator.CreateInstance(T("LootWorld"),coop,0L,ticket)!;
        var scope=AccessTools.Property(T("LootWorld"),"Scope").GetValue(world);
        var link=new object();
        AccessTools.DeclaredMethod(channelType,"Enter").Invoke(channel,new[]{world,link});
        var flush=AccessTools.DeclaredMethod(channelType,"Flush");
        flush.Invoke(channel,null);
        sent.Clear();
        var receive = AccessTools.DeclaredMethod(channelType,"Receive");
        object[] ready = {link,2,"LOOT_READY|"+scope};
        if (receive.GetParameters().Length == 4) ready = new object[]{link,2,"LOOT_READY|"+scope,Type.Missing};
        receive.Invoke(channel,ready);
        var item=Activator.CreateInstance(spawnType,Enum.Parse(T("SliceKind"),"Gold"),4,5,1,false,1d,null,"-")!;
        var author=AccessTools.DeclaredMethod(channelType,"Author");
        for(int i=1;i<=256;i++)
            if((int)author.Invoke(channel,new[]{item})! != i) throw new InvalidOperationException("premature overflow at "+i);
        author.Invoke(channel,new[]{item});
        if(!(bool)AccessTools.Property(channelType,"Faulted").GetValue(channel)! || (int)author.Invoke(channel,new[]{item})! != 0)
            throw new InvalidOperationException("host did not stop authoring after delta 257");
        flush.Invoke(channel,null);
        flush.Invoke(channel,null);
        if(sent.Count!=1 || sent[0]!="LOOT_OFF|"+coop) throw new InvalidOperationException("unexpected host fault record");
        return sent[0];
    }

    private static bool Apply(int seat, string line)
    {
        CheckThread();
        Applied.Add(seat + " " + line);
        return UseModeReceiver;
    }

    // M2 BETA1 B4: the LOOT_OFF notice reads the game's language (a Haxe global, never initialized offline): a stand-in.
    public static bool Russian;
    public static void InstallLanguage(Type language) => Patch(language, "IsRussian", nameof(Language));
    private static bool Language(ref bool __result) { __result = Russian; return false; }

    // The LOOT_OFF notices queued for the HUD (MultiplayerUI drains them only in a game frame). The second one,
    // UnsavedNotice, says that progress is no longer saved.
    public static int Notices(Assembly mod, bool russian, string name = "OffNotice")
    {
        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var text = (string)mod.GetType("TwinCells.Modes.SharedLoot.SharedLootLobby", true)!.GetMethod(name, S)!.Invoke(null, new object[] { russian })!;
        return Queued(mod).Cast<object>().Count(m => (string)AccessTools.Field(m.GetType(), "Text").GetValue(m)! == text);
    }

    // The queue holds eight messages. Without a HUD, earlier rows fill it and a new message pushes out an old one.
    public static void DropNotices(Assembly mod) { var queue = Queued(mod); AccessTools.Method(queue.GetType(), "Clear").Invoke(queue, null); }

    private static System.Collections.IEnumerable Queued(Assembly mod) =>
        (System.Collections.IEnumerable)mod.GetType("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", true)!
            .GetField("PendingSystemMessages", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
}
