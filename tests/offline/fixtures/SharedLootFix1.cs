using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.loot;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using DeadCellsMultiplayerMod;
using Type=System.Type;
using Level=dc.pr.Level;

public static partial class SharedLootFix1
{
    const string Coop="00000000000000000000000000000001", RunId="00000000000000000000000000000002", Nonce="00000000000000000000000000000003";
    static readonly LootWorld World=new(Coop,7,new(RunId,9,23,42,"fixture",123));
    static readonly LootSpawn Gold=new(SliceKind.Gold,4,5,12,false,1,null,"-");
    static readonly Harmony Hooks=new("TwinCells.Offline.SL4Review");
    static readonly HashSet<Entity> Dead=new(ReferenceEqualityComparer.Instance);
    static readonly List<string> Sent=new(), Trace=new();
    static Level level;
    static Game game;
    static _Game gameClass;
    static T Blank<T>() where T:class => typeof(T)==typeof(ArrayObj) ? (T)(object)PairNativeFixture.VmList() : (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static object Blank(Type t)=>RuntimeHelpers.GetUninitializedObject(t);
    static void Set(object o,string f,object v)=>AccessTools.Field(o.GetType(),f).SetValue(o,v);
    static T Get<T>(object o,string f)=>(T)AccessTools.Field(o.GetType(),f).GetValue(o);
    static void Want(bool p,string message){if(!p)throw new Exception(message);}
    static void Props(Type t,string names)=>AccessTools.Method(typeof(PairNativeFixture),"Properties").Invoke(null,new object[]{t,names});
    static void Stub(Type t,string method,Type owner,string name)=>Hooks.Patch(AccessTools.DeclaredMethod(AccessTools.Method(t,method).DeclaringType,method),prefix:new HarmonyMethod(owner,name));
    public static bool Class(ref _Game __result){__result=gameClass;return false;}
    public static bool Current(ref Game __result){__result=game; return false;}
    public static bool Destroy(Entity __instance){Dead.Add(__instance);return false;}
    public static bool Destroyed(Entity __instance,ref bool __result){__result=Dead.Contains(__instance);return false;}
    public static bool AliveLevel(dc.libs.Process __instance,ref bool __result){__result=PairNativeFixture.Get<bool>(__instance,"destroyed");return false;}
    public static bool Initialized(ref bool __result){__result=true;return false;}
    public static bool NoAffix(ref bool __result){__result=false;return false;}
    static void Setup(bool isolatedPair = true)
    {
        game=Blank<Game>(); gameClass=Blank<_Game>(); level=Blank<Level>();
        Props(typeof(ArrayDyn),"array");
        Stub(typeof(ModCore.Utilities.ArrayUtils),"CreateDyn",typeof(PairNativeFixture),nameof(PairNativeFixture.VmArray));
        Props(typeof(dc.h2d.Object),"alpha");
        Props(typeof(Entity),"spr _level __uid cx cy xr yr dx dy"); Props(typeof(Level),"game isSubLevel isSecret newLoots"); Props(typeof(Game),"hero curLevel subLevels wasModalPause");
        Props(typeof(GoldOre),"value fromCombo"); Props(typeof(ItemDrop),"item inArmory isNew");
        Props(typeof(Loot),"magnetedTo");
        Props(typeof(InventItem),"kind overridedMoneyValue __uid");
        Stub(typeof(HaxeProxyBase),"get_HashlinkPointer",typeof(PairNativeFixture),"Pointer");
        Stub(typeof(ModCore.Utilities.StringUtils),"AsHaxeString",typeof(PairNativeFixture),"MakeText");
        Stub(typeof(Entity),"get_initDone",typeof(SharedLootFix1),"Initialized");
        Stub(typeof(Entity),"get_destroyed",typeof(SharedLootFix1),"Destroyed");
        Stub(typeof(Level),"get_destroyed",typeof(SharedLootFix1),"AliveLevel");
        Stub(typeof(Entity),"destroy",typeof(SharedLootFix1),"Destroy");
        Stub(typeof(InventItem),"hasAffix",typeof(SharedLootFix1),"NoAffix");
        Stub(typeof(Game),"get_Class",typeof(SharedLootFix1),"Class"); Stub(typeof(_Game),"get_ME",typeof(SharedLootFix1),"Current");
        PairNativeFixture.Set(game,level,"curLevel"); PairNativeFixture.Set(level,game,"game");
        if (isolatedPair) {
            var pair=Blank<PairSession>(); Set(pair,"gate",new object());Set(pair,"coop",Coop);
            AccessTools.Field(typeof(PairMode),"current").SetValue(null,pair); PairMode.Request();
        }
    }
    static NetNode.PairLink Link(NetNode net)
    {
        var link=new NetNode.PairLink(null);
        var worker=Blank<PairWorker>();var ex=Blank<PairExchange>();
        Set(ex,"worldAdmitted",true);Set(ex,"playing",true);Set(ex,"<PlaysSharedLoot>k__BackingField",true);
        Set(worker,"current",ex);link.Worker=worker;Set(net,"_pairLink",link);
        return link;
    }
    static object CSF(NetNode net)
    {
        var stateTable=AccessTools.Field(typeof(CoopSyncFixes),"WireStates").GetValue(null);
        var state=stateTable.GetType().GetMethod("GetOrCreateValue").Invoke(stateTable,new object[]{net});
        var a=Blank(AccessTools.Inner(typeof(CoopSyncFixes),"WireAuthority"));
        Set(a,"RunNonce",RunId);Set(a,"Epoch",9L);Set(a,"Generation",23);Set(a,"Floor",42);Set(a,"Level","fixture");Set(a,"Seed",123d);
        if(net.IsHost)Set(state,"Host",a);
        else {
            var ticket=Activator.CreateInstance(AccessTools.Inner(typeof(CoopSyncFixes),"WireTicket"),RunId,9L,23,42,Nonce);
            Set(ticket,"Index",7UL);Set(ticket,"Transfer",5L);Set(ticket,"Restart",7L);Set(ticket,"Admission",net.WireAdmission);
            var links=AccessTools.Field(typeof(CoopSyncFixes),"ClientConnections").GetValue(null);
            var context=links.GetType().GetMethod("GetOrCreateValue").Invoke(links,new object[]{net});
            Set(context,"Nonce",Nonce);
            Set(state,"Expected",a);Set(state,"ClientTicket",ticket);Set(state,"ClientOpen",true);Set(net,"_clientBaselineReceived",1);
        }
        Set(net,"_pairedPositionGeneration",7L);return state;
    }

    static int adds, removes, failed, passed;
    static ArrayObj floor;
    static Entity lastReplica;
    public static bool AddHook() { adds++; return false; }
    public static bool RemoveHook() { removes++; return false; }
    public static bool GoldConstructor(GoldOre __instance, Level __0, int __1, int __2, int? __3, Ref<bool> __4)
    {
        PairNativeFixture.Set(__instance,__0,"_level");
        PairNativeFixture.Set(__instance,__1,"cx"); PairNativeFixture.Set(__instance,__2,"cy");
        PairNativeFixture.Set(__instance,__3.Value,"value");
        PairNativeFixture.Set(__instance,!__4.IsNull && __4.value,"fromCombo");
        lastReplica=__instance;
        return false;
    }

    // Historical SL4 and gateway witness rows feed the old floor-only grammar and
    // invoke the reward themselves. Isolate that layer in the fixture, never via
    // a product flag. The menu transaction cases and wire suite use production Begin.
    static bool fullProtocol;
    static void Fixtures(bool isolatedPair = true)
    {
        Setup(isolatedPair);
        var activate=typeof(SharedLootRun).GetMethod("ActivateTransactions",BindingFlags.NonPublic|BindingFlags.Instance);
        if(!fullProtocol && activate!=null)
            Hooks.Patch(activate,prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(PairNativeFixture.Skip)));
        Props(typeof(Level),"entities"); Props(typeof(ArrayBase),"length");
        Props(typeof(GenericCell),"value disableStats scale colorOverride");
        Stub(typeof(ArrayObj),"getDyn",typeof(PairNativeFixture),"At");
        Stub(typeof(Entity),"init",typeof(PairNativeFixture),"Skip");
        var ctor=typeof(GoldOre).GetConstructors().Single(c=>c.GetParameters().Length==5);
        Hooks.Patch(ctor,prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(GoldConstructor)));
        var helper=typeof(HaxeProxyBase).Assembly.GetType("HaxeProxy.Runtime.Internals.HaxeProxyHelper",true);
        Stub(helper,"AddHook",typeof(SharedLootFix1),nameof(AddHook));
        Stub(helper,"RemoveHook",typeof(SharedLootFix1),nameof(RemoveHook));
        var root=AccessTools.Field(typeof(TwinCells.Platform.ModuleHost),"s_run");
        runState=Blank(root.FieldType);
        // M2 BETA1 B4: Shared Loot is a player beta. The rows run on this process's own switch table (the acceptance runs
        // them with COOP_PROBE and TC_QA_SHARED_LOOT unset and in the 1.0.2 launcher's environment); only the audit
        // probe's actions get a COOP_PROBE=1 table, for their call (AsProbe).
        processSwitches=TwinCells.Platform.SwitchTable.ReadProcess();
        Want(processSwitches.SharedLootLobby,"this process has Shared Loot off (" + processSwitches.SharedLootOffBy + "=1)");
        UseSwitches(processSwitches);
        // This synthetic ModuleHost never initializes the game parts. Publish the
        // real 113 core switch predicate only if the harness has no installed CSF.
        NetNode.WireOperational ??= AccessTools.PropertyGetter(typeof(CoopSyncFixes),"WireCoreReady")
            .CreateDelegate<Func<bool>>();
        root.SetValue(null,runState);
        Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",typeof(SharedLootFix1),nameof(NoticeLanguage));
    }
    static object runState;
    static TwinCells.Platform.SwitchSnapshot processSwitches;
    static bool russian;
    public static bool NoticeLanguage(ref bool __result){__result=russian;return false;}
    static void UseSwitches(TwinCells.Platform.SwitchSnapshot switches)=>Set(runState,"Switches",switches);
    static TwinCells.Platform.SwitchSnapshot ProcessWith(string probe)=>TwinCells.Platform.SwitchTable.Read(
        name=>name==TwinCells.Platform.SwitchTable.ProbeName?probe:Environment.GetEnvironmentVariable(name));
    // The audit probe's actions (ReplayReady, OverflowBurst, ObserveFloor) stay QA-only: one call under COOP_PROBE=1.
    internal static T AsProbe<T>(Func<T> action)
    {
        UseSwitches(ProcessWith(TwinCells.Platform.SwitchTable.On));
        try { return action(); } finally { UseSwitches(processSwitches); }
    }
    // The same call without COOP_PROBE is refused before it touches the run.
    internal static bool RefusedWithoutProbe(Action action)
    {
        UseSwitches(ProcessWith(null));
        try { action(); return false; }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException { Message: "shared loot QA role required" }) { return true; }
        finally { UseSwitches(processSwitches); }
    }
    // The LOOT_OFF notices still queued for the HUD (MultiplayerUI drains them only in a game frame).
    static int Notices(bool ru)
    {
        string text=SharedLootLobby.OffNotice(ru);
        var queue=(System.Collections.IEnumerable)AccessTools.Field(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PendingSystemMessages").GetValue(null);
        return queue.Cast<object>().Count(m=>Get<string>(m,"Text")==text);
    }

    static (NativeLoot Native,LootChannel Channel,NetNode.PairLink Link,object Csf) Open(NetNode net)
    {
        AccessTools.Field(typeof(LobbySession),"<NetRef>k__BackingField").SetValue(null,net);
        floor=Blank<ArrayObj>(); PairNativeFixture.Set(level,floor,"entities");
        var link=Link(net); Set(link.Worker,"<Finished>k__BackingField",Task.CompletedTask);
        var csf=CSF(net);
        SharedLootRun.Begin(net);
        var run=(SharedLootRun)AccessTools.Field(typeof(SharedLootRun),"current").GetValue(null);
        var native=Get<NativeLoot>(run,"native");
        var ch=Get<LootChannel>(run,"channel");
        Set(run,"world",World);Set(run,"level",level);Set(run,"boundLink",link);
        native.LiveLevel=level; native.Enabled=true;
        Set(ch,"<send>P",(Action<string>)Sent.Add); Set(ch,"<log>P",(Action<string>)Trace.Add);
        ch.Enter(World,link);ch.Flush();
        if(net.IsHost) ch.Receive(link,2,"LOOT_READY|"+World.Scope);
        else {ch.Receive(link,1,"LOOT_OPEN|"+World.Scope+"|0");ch.Receive(link,1,"LOOT_END|"+World.Scope);}
        ch.Flush();
        for (int i=0;!ch.Settled && i<120;i++) ch.Flush();
        Want(ch.Settled,"initial test cut did not settle");
        Sent.Clear(); Trace.Clear();
        return (native,ch,link,csf);
    }
    static void Observe(NativeLoot native,Entity actor) =>
        AccessTools.Method(typeof(NativeLoot),"Observe").Invoke(native,new object[]{actor});
    static GoldOre Coin(int value)
    {
        var e=Blank<GoldOre>(); PairNativeFixture.Set(e,level,"_level");
        PairNativeFixture.Set(e,value,"value");
        int n=0;PairNativeFixture.Push(floor,e,ref n);return e;
    }
    static void Check(bool ok,string detail) { Console.WriteLine(detail); Want(ok,detail); }
    static void Framed(NetNode net,string line) => AccessTools.Method(typeof(NetNode),"DispatchTransportLine")
        .CreateDelegate<Func<string,int?,object,ValueTask>>(net)(line,1,null).GetAwaiter().GetResult();

    static void Off(NetNode host,NetNode client)
    {
        int en0=Notices(false), ru0=Notices(true);
        russian=false;
        var h=Open(host);
        for(int i=0;i<257;i++)h.Channel.Author(Gold);
        h.Channel.Flush();
        string off=Sent.Single(); Want(h.Channel.Faulted && off=="LOOT_OFF|"+Coop,"overflow setup");
        string late="LOOT_READY|"+World.Scope;
        Framed(host,late);
        int charged=GetInbox(host).Count;
        if(charged!=0 && GetInbox(host).TryTake(false,out _)) SharedLootRun.Receive(host,h.Link,2,late);
        h.Channel.Flush();
        int count=Sent.Count;
        // M2 BETA1 B4: the LOOT_OFF notice shows once per run on each PC. A reconnect after OFF closes the new link and
        // announces OFF again, without a second notice.
        Sent.Clear();Link(host);SharedLootRun.Frame();
        int hostAgain=Sent.Count(l=>l==off), hostNotices=Notices(false)-en0;
        SharedLootRun.End("fixture");SharedLootRun.Frame();
        russian=true;
        var c=Open(client);
        SharedLootRun.Receive(client,c.Link,1,off);
        Framed(client,late);
        var taken=client.RunOneReceive(false);
        SharedLootRun.Frame();
        int echoes=Sent.Count;
        Link(client);SharedLootRun.Frame();
        int clientAgain=Sent.Count(l=>l==off), clientNotices=Notices(true)-ru0, english=Notices(false)-en0;
        russian=false;
        Check(charged==0 && count==1 && taken==null && echoes==0,
            $"overflow host late slots={charged} OFF={count}; client late slots={(taken!=null?1:0)} echoes={echoes}");
        Check(hostAgain==1 && clientAgain==1 && hostNotices==1 && clientNotices==1 && english==1,
            $"LOOT_OFF notices host EN={hostNotices} client RU={clientNotices} (EN total {english}) after reconnect OFF host={hostAgain} client={clientAgain}");
    }
    static TwinCells.Network.ReceiveInbox GetInbox(NetNode net) =>
        (TwinCells.Network.ReceiveInbox)AccessTools.Property(typeof(NetNode),"ClientReceive").GetValue(net);

    static void Swap(NetNode client)
    {
        var c=Open(client);var talisman=Blank<InventItem>();var drop=Blank<ItemDrop>();
        PairNativeFixture.Set(talisman,Blank<InventItemKind.Talisman>(),"kind");
        PairNativeFixture.Set(drop,talisman,"item");PairNativeFixture.Set(drop,level,"_level");
        Hook_ItemDrop.orig_init init=_=>{};
        AccessTools.Method(typeof(NativeLoot),"InitDrop").Invoke(c.Native,new object[]{init,drop});
        c.Channel.Flush();
        Check(!Dead.Contains(drop) && Sent.Count==0,$"client-only swapped talisman destroyed={Dead.Contains(drop)} host replacements=0");
    }
    static void Snapshot(NetNode host)
    {
        var h=Open(host);
        var old=Coin(11); var survivor=Coin(33);
        Observe(h.Native,old);Observe(h.Native,survivor);h.Channel.Flush();
        string survivorId=Sent.Single(l=>l.Contains("|33|")).Split('|')[1];
        Set(host,"_pairLink",null);SharedLootRun.Frame();
        Hook_Entity.orig_destroy destroy=e=>e.destroy();
        AccessTools.Method(typeof(NativeLoot),"Destroy").Invoke(h.Native,new object[]{destroy,old});
        Coin(22); // No Observe: the floor itself is the authoritative input to the replacement cut.
        var link=Link(host);SharedLootRun.Frame();Sent.Clear();
        SharedLootRun.Receive(host,link,2,"LOOT_READY|"+World.Scope);SharedLootRun.Frame();
        for (int i=0; !h.Channel.Settled && i<120; i++) SharedLootRun.Frame();
        var rows=Sent.Where(l=>l.StartsWith("LOOT_SPAWN|")).Select(l=>l.Split('|')).ToArray();
        string values=string.Join(",",rows.Select(r=>r[5]));
        Check(rows.Length==2 && rows.Any(r=>r[5]=="22") && rows.Any(r=>r[5]=="33" && r[1]==survivorId),
            $"replacement snapshot values={values}; survivor={survivorId}");
    }
    static void Cell(NetNode host)
    {
        var h=Open(host);var cell=Blank<GenericCell>();PairNativeFixture.Set(cell,level,"_level");
        PairNativeFixture.Set(cell,1,"value");PairNativeFixture.Set(cell,0.5d,"scale");
        Hook_Entity.orig_init init=_=>{};
        AccessTools.Method(typeof(NativeLoot),"Init").Invoke(h.Native,new object[]{init,cell});
        PairNativeFixture.Set(cell,17,"value");PairNativeFixture.Set(cell,true,"disableStats");
        for (int i=0;i<120 && !Sent.Any(l=>l.StartsWith("LOOT_SPAWN|"));i++) SharedLootRun.Frame();
        var body=Sent.Single(l=>l.StartsWith("LOOT_SPAWN|")).Split('|',3)[2];
        Want(LootSpawn.TryRead(body,out var item),"cell wire");
        Check(item.Value==17 && item.Flag,$"cell host=17/true wire={item.Value}/{item.Flag}");
    }
    static void PreHero(NetNode client)
    {
        var c=Open(client);
        Want(!LobbySession.IsInActualRun(),"fixture hero already exists");
        LobbySession.PairReturnToTitle();SharedLootRun.Frame();
        int first=c.Native.Hooks.Count;
        for(int i=1;i<60;i++)SharedLootRun.Frame();
        Check(first==0 && c.Native.Hooks.Count==0,$"actual pre-hero PairReturnToTitle hooks first={first} frame60={c.Native.Hooks.Count}");
    }
    static void FaultedTitle(NetNode client)
    {
        var cut = Open(client);
        SharedLootRun.Receive(client, cut.Link, 1, "LOOT_OFF|" + Coop);
        SharedLootRun.End("title");
        SharedLootRun.Frame();
        int before = adds;
        SharedLootRun.Begin(client);
        Framed(client, "LOOT_READY|" + World.Scope);
        var inbox = GetInbox(client);
        int slots = inbox.Count;
        if (slots != 0) inbox.TryTake(false, out _);
        Check(adds == before && slots == 0,
            $"faulted physical link after title added hooks={adds - before} late slots={slots}");
    }

    static void Replacement(NetNode client)
    {
        var c=Open(client);
        SharedLootRun.End("title");Link(client);
        int before=removes;
        MainThreadPump.EnqueueMainThreadCoalesced("game:difficulty-client-run",()=>SharedLootRun.Begin(client));
        ModEntry.PumpTitlePresence();
        int nested=removes-before;
        SharedLootRun.Frame();
        Check(nested==0 && removes==before+14 && adds-removes==14,
            $"title dispatch removes={nested} outer removes={removes-before} replacement hooks={adds-removes}");
    }
    static void Order(NetNode client)
    {
        var c=Open(client);var effects=new List<string>();
        Set(c.Channel,"<spawn>P",(Action<string,LootSpawn>)((_,_)=>effects.Add("spawn")));
        var cs=typeof(CoopSyncFixes);
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficLineCore"),
            prefix:new HarmonyMethod(cs,"ValidateWireReceive"),postfix:new HarmonyMethod(cs,"PreserveWireRelay"),finalizer:new HarmonyMethod(cs,"ReleaseWireReceive"));
        string death="MOBEPOCH|0000000000000007|MOBDIE|1|43|4|5|23|";
        string exit="EXITCOMMIT|5|4|5|fixture|next";
        string spawn="LOOT_SPAWN|"+World.Scope+":8|"+Gold.Encode();
        foreach(var line in new[]{death,exit,spawn})Framed(client,line);
        Want(client.RunOneReceive(false)==death,"death intake");
        var earlyExit=client.RunOneReceive(false);
        client.RunOneReceive(false);
        Want(client.TryConsumeMobDies(out var dies),"death batch");client.RunOneReceive(false);
        effects.Add("death");NetNode.ReleaseConsumedList(dies);
        if(earlyExit==null)Want(client.RunOneReceive(false)==exit,"exit intake");
        client.RunOneReceive(false);
        Want(client.TryConsumeExitTransitionCommits(out var commits),"exit batch");client.RunOneReceive(false);
        effects.Add("exit");NetNode.ReleaseConsumedList(commits);
        client.RunOneReceive(false);
        var order=string.Join(",",effects);
        Check(earlyExit==null && order=="death,exit,spawn",$"gameplay effect callbacks={order} earlyExit={earlyExit!=null}");
    }
    static void Identity(NetNode host,NetNode client)
    {
        var h=Open(host);Observe(h.Native,Coin(22));h.Channel.Flush();
        var line=Sent.Single(l=>l.StartsWith("LOOT_SPAWN|"));var id=line.Split('|')[1];
        var ledger=(LootLedger)AccessTools.Property(typeof(LootChannel),"Ledger")?.GetValue(h.Channel);
        bool accepted=ledger!=null && ledger.TryReserve("claim",id,2,1,ClaimAction.PickUp,0,1,out _);
        SharedLootRun.End("fixture");SharedLootRun.Frame();
        var c=Open(client); lastReplica=null;c.Channel.Receive(c.Link,1,line);
        var get=AccessTools.Method(typeof(NativeLoot),"TryOccurrence");object[] args={lastReplica,null};
        bool bound=lastReplica!=null && get!=null && (bool)get.Invoke(c.Native,args) && (string)args[1]==id;
        Check(bound && accepted,$"actual SPAWN {id} actor bound={bound} host ledger accepted={accepted}");
    }
    static void ClientCut(NetNode client)
    {
        var c=Open(client);
        c.Channel.Receive(c.Link,1,"LOOT_SPAWN|"+World.Scope+":9|"+Gold.Encode());
        var actor=lastReplica;Want(actor!=null,"initial replica");
        var link=Link(client);SharedLootRun.Frame();
        SharedLootRun.Receive(client,link,1,"LOOT_OPEN|"+World.Scope+"|0");
        SharedLootRun.Receive(client,link,1,"LOOT_END|"+World.Scope);
        Check(Dead.Contains(actor),$"empty replacement snapshot obsolete replica destroyed={Dead.Contains(actor)}");
    }
    static void Reopen(NetNode client)
    {
        var c=Open(client); Set(c.Csf,"ClientOpen",false);SharedLootRun.Frame();
        var coin=Coin(17);Observe(c.Native,coin);
        SharedLootRun.Receive(client,c.Link,1,"LOOT_SPAWN|"+World.Scope+":32|"+Gold.Encode());
        Set(c.Csf,"ClientOpen",true);SharedLootRun.Frame();
        Check(!Dead.Contains(coin) && Sent.Contains("LOOT_READY|"+World.Scope),
            $"closed CSF local destroyed={Dead.Contains(coin)} same-ticket READY={Sent.Count(l=>l.StartsWith("LOOT_READY|"))}");
    }
    static void ExitCut(NetNode client)
    {
        var c=Open(client);
        Set(client,"_hostCacheSync",new object());
        SharedLootRun.CommitExit(client,5L);
        lastReplica=null;
        SharedLootRun.Receive(client,c.Link,1,"LOOT_SPAWN|"+World.Scope+":11|"+Gold.Encode());
        Check(lastReplica==null,$"accepted exit commit, old native level still installed, late actor created={lastReplica!=null}");
    }

    static void ProbeActions(NetNode host,NetNode client)
    {
        var c=Open(client);
        var replay=AccessTools.Method(typeof(SharedLootRun),"ReplayReady");
        // M2 BETA1 B4: the mode runs without COOP_PROBE; the probe's actions still need it.
        bool replayRefused=RefusedWithoutProbe(()=>replay.Invoke(null,null));
        SharedLootRun.Frame();
        Want(replayRefused && Sent.Count==0,$"QA replay without COOP_PROBE refused={replayRefused} lines={Sent.Count}");
        var scope=AsProbe(()=>replay.Invoke(null,null) as string);
        SharedLootRun.Frame();
        bool ready=scope==World.Scope && Sent.SequenceEqual(new[]{"LOOT_READY|"+World.Scope});
        SharedLootRun.End("fixture");SharedLootRun.Frame();
        var h=Open(host);
        var hero=Blank<Hero>();PairNativeFixture.Set(game,hero,"hero");
        try
        {
            var burst=AccessTools.Method(typeof(SharedLootRun),"OverflowBurst");
            if(burst==null) { Check(false,$"native QA replay acknowledgement={ready}, overflow action missing");return; }
            // Replace the native init dispatcher with its installed post-init hook.
            activeInit=h.Native;
            var hook=Hooks.Patch(AccessTools.Method(typeof(Entity),"init"),prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(BurstInit)){priority=Priority.First});
            bool burstRefused=RefusedWithoutProbe(()=>burst.Invoke(null,new object[]{256}));
            Want(burstRefused && !h.Channel.Faulted && Sent.Count==0,$"QA burst without COOP_PROBE refused={burstRefused} lines={Sent.Count}");
            string control=AsProbe(()=>(string)burst.Invoke(null,new object[]{256}));
            bool atLimit=!h.Channel.Faulted;
            for(int i=0;i<32;i++)h.Channel.Flush();
            int sent=Sent.Count(l=>l.StartsWith("LOOT_SPAWN|"));Sent.Clear();
            string overflow=AsProbe(()=>(string)burst.Invoke(null,new object[]{257}));
            h.Channel.Flush();h.Channel.Flush();
            Check(ready && control.EndsWith(" 256") && overflow.EndsWith(" 257") && atLimit &&
                sent==256 && h.Channel.Faulted && Sent.SequenceEqual(new[]{"LOOT_OFF|"+Coop}),
                $"native QA READY={ready}, control lines={sent}, burst fault={h.Channel.Faulted}, OFF={Sent.Count}");
        }
        finally { activeInit=null; PairNativeFixture.Set<Hero>(game,null,"hero"); }
    }
    static NativeLoot activeInit;
    public static bool BurstInit(Entity __instance)
    {
        if(activeInit!=null)Observe(activeInit,__instance);
        return false;
    }
    public static void Measure(NetNode host,NetNode client)
    {
        Fixtures();
        foreach(var net in new[]{host,client})
        {
            var cut = Open(net);
            // Fixture compilation and tier promotion otherwise overlap the first role only.
            long warming = Stopwatch.GetTimestamp();
            do {
                for (int i = 0; i < 25000; i++) SharedLootRun.Frame();
            } while (Stopwatch.GetElapsedTime(warming).TotalSeconds < 2);
            var means=new double[7];
            long allocated=0;
            for(int n=0;n<means.Length;n++)
            {
                var b=GC.GetAllocatedBytesForCurrentThread();var t=Stopwatch.GetTimestamp();
                for(int i=0;i<100000;i++) SharedLootRun.Frame();
                means[n]=Stopwatch.GetElapsedTime(t).TotalMicroseconds/100000;
                allocated+=GC.GetAllocatedBytesForCurrentThread()-b;
            }
            string samples = string.Join(",", means.Select(v => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
            Array.Sort(means);
            Want(cut.Native.Enabled && Sent.Count == 0, "active idle measurement lost its world or emitted traffic");
            Console.WriteLine(FormattableString.Invariant($"FRAME {(net.IsHost?"host":"client")} median={means[3]:F3} us min={means[0]:F3} max={means[6]:F3} bytes={allocated} idleLines={Sent.Count} samples={samples} (7 x 100000 calls)"));
            SharedLootRun.End("fixture");SharedLootRun.Frame();
        }
        var sent=new List<string>();var h=new LootChannel(true,Coop,sent.Add,(_,_)=>{},_=>{});
        var link=new object();h.Enter(World,link);h.Flush();h.Receive(link,2,"LOOT_READY|"+World.Scope);h.Flush();
        foreach(var kind in new[]{SliceKind.Gold,SliceKind.Gem,SliceKind.Cell})
        {
            sent.Clear();
            for(int i=0;i<1200;i++){h.Author(Gold with {Kind=kind});h.Flush();}
            var sizes=sent.Select(s=>Encoding.UTF8.GetByteCount(s)+1).ToArray();
            Console.WriteLine($"WIRE {kind} count={sizes.Length} min={sizes.Min()} max={sizes.Max()} including LF");
        }
    }
    static void DrainEnd()
    {
        SharedLootRun.End("fixture");
        var current = AccessTools.Field(typeof(SharedLootRun),"current");
        for (int i=0;current.GetValue(null)!=null && i<12000;i++) SharedLootRun.Frame();
        Want(current.GetValue(null)==null,"fixture teardown did not finish");
    }
    static void Row(string name,Action test)
    {
        try {test();passed++;Console.WriteLine("PASS "+name);}
        catch(Exception ex){failed++;Console.WriteLine("FAIL "+name+" "+ex.GetBaseException());}
        finally {DrainEnd();}
    }
    public static void Run(NetNode host,NetNode client)
    {
        Fixtures();
        Row("one-off",()=>Off(host,client));Row("swap",()=>Swap(client));Row("host-cut",()=>Snapshot(host));
        Row("client-cut",()=>ClientCut(client));Row("same-ticket",()=>Reopen(client));Row("cell",()=>Cell(host));
        Row("pre-hero",()=>PreHero(client));Row("replacement",()=>Replacement(client));
        Row("world-order",()=>Order(client));Row("exit-cut",()=>ExitCut(client));Row("occurrence",()=>Identity(host,client));
        Row("probe-actions",()=>ProbeActions(host,client));
        Row("faulted-title",()=>FaultedTitle(client));
        Console.WriteLine($"shared loot regression rows pass={passed} fail={failed}");
        if(failed!=0)throw new Exception("shared loot regression failures="+failed);
    }
}
