using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using Newtonsoft.Json;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using State = NetNode.MobStateSnapshot;

// Transportless. Stub native actors, the level clock and the transport boundary only.
public static class OptNetB
{
    const int Gen = 123456789;
    static readonly Type Csf = typeof(CoopSyncFixes), Sync = typeof(MS);
    static readonly Harmony Hooks = new("TwinCells.Offline.OptNetB");
    static readonly string RunId = new('a',32), Nonce = new('b',32);
    const string Header="MOBEPOCH|0000000000000007|", Fresh="MOBEPOCH|0000000000000008|";
    static int checks, failures, parses, dies;
    static bool wide;
    static double frame;
    static readonly Dictionary<Mob,int> Ids = new(ReferenceEqualityComparer.Instance);
    static readonly List<State[]> Batches = new();
    static void Check(bool ok,string name)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    }
    static object New(string name) => Activator.CreateInstance(AccessTools.Inner(Csf,name),true)!;
    static object Blank(Type type)
    {
        object item = RuntimeHelpers.GetUninitializedObject(type);
        GC.SuppressFinalize(item);
        return item;
    }
    static object Field(object obj,string name) => AccessTools.Field(obj as Type ?? obj.GetType(),name).GetValue(obj is Type ? null : obj)!;
    static void Set(object obj,string name,object value) => AccessTools.Field(obj as Type ?? obj.GetType(),name).SetValue(obj is Type ? null : obj,value);
    static void Put(string table,object key,object value)
    {
        object store = Field(Csf,table);
        AccessTools.Method(store.GetType(),"Add").Invoke(store,new[]{key,value});
    }
    static void Stub(Type type,string method,string prefix) =>
        Hooks.Patch(AccessTools.Method(type,method),prefix:new HarmonyMethod(typeof(OptNetB),prefix));
    static NetNode Node(bool host,out object state,bool replacement=false)
    {
        var node = (NetNode)Blank(typeof(NetNode));
        Set(node,"_role",host ? NetRole.Host : NetRole.Client);
        Set(node,"_sync",new object());
        Set(node,"_clientsLock",new object());
        Set(node,"_useSteamTransport",true);
        Set(node,"_cts",new CancellationTokenSource());
        foreach(var f in typeof(NetNode).GetFields(BindingFlags.Instance|BindingFlags.NonPublic))
            if(f.Name.StartsWith("_pendingMob"))
                f.SetValue(node,Activator.CreateInstance(f.FieldType,AccessTools.all,null,new object[]{8192},null));
        state = New("WireState");
        long epoch = replacement ? 2L : 1L;
        var nonce = replacement ? new string('f',32) : Nonce;
        var ticket = Activator.CreateInstance(AccessTools.Inner(Csf,"WireTicket"),RunId,epoch,Gen,1,nonce)!;
        Set(ticket,"Index",replacement ? 8UL : 7UL); Set(ticket,"Transfer",epoch);
        var auth = New("WireAuthority");
        Set(auth,"RunNonce",RunId); Set(auth,"Epoch",epoch); Set(auth,"Generation",Gen); Set(auth,"Floor",1);
        var context = New("JoinContext");
        Set(context,"Nonce",nonce);
        if (host)
        {
            Set(state,"Host",auth);
            var peer = New("WirePeer");
            var connection=new NetNode.SteamClientConnection(new Steamworks.CSteamID(202),2);
            connection.TryCompleteHandshake();
            Set(node,"_steamClients",new Dictionary<int, NetNode.SteamClientConnection>{{2,connection}});
            Put("HostConnections",connection,context);
            Set(peer,"Connection",connection); Set(peer,"Ticket",ticket); Set(peer,"Open",true);
            ((IDictionary)Field(state,"Peers")).Add(2,peer);
        }
        else
        {
            // The 48-row MOVE measurement uses the TCP budget.
            Set(node,"_useSteamTransport",false);
            Set(node,"_clientBaselineReceived",1);
            Set(node,"ID",2);
            Set(state,"Expected",auth); Set(state,"ClientTicket",ticket); Set(state,"ClientOpen",true);
            Put("ClientConnections",node,context);
        }
        Put("WireStates",node,state);
        return node;
    }
    static State Sample(int id) => new(id,240,120,1,100,100,"","Zombie|Zombie","~",Gen,123);
    // Protocol 113 always carries binary state, even with the legacy text override.
    static string BinaryWire(State[] states)
    {
        if(!MobWireBinary.TryBuildMobStatesBinary(states,out var bytes)) throw new Exception("codec");
        return "MOBSTATE2|" + Convert.ToBase64String(bytes!) + "\n";
    }
    static void Count() => parses++;
    static string? Receive(NetNode node,string line)
    {
        if (!node.TryHandleMobTrafficLineCore(line,node.IsHost ? 2 : 1,node.IsHost,out var forward))
            throw new Exception("not handled");
        return forward;
    }
    static void Measure(string name, Action invoke)
    {
        for(int i=0;i<256;i++) invoke();
        const int n=2048;
        var samples = new double[5];
        long start = GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<samples.Length;i++)
        {
            long ticks=Stopwatch.GetTimestamp();
            for(int j=0;j<n;j++) invoke();
            samples[i]=(Stopwatch.GetTimestamp()-ticks)*1e6/Stopwatch.Frequency/n;
        }
        long bytes=(GC.GetAllocatedBytesForCurrentThread()-start)/(samples.Length*n);
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant($"MEASURE {name} us={samples[2]:F3} bytes={bytes} n={n*samples.Length}"));
    }
    static void Ingress(NetNode host,NetNode guest)
    {
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficLineCore"),
            prefix:new HarmonyMethod(Csf,"ValidateWireReceive"),postfix:new HarmonyMethod(Csf,"PreserveWireRelay"),
            finalizer:new HarmonyMethod(Csf,"ReleaseWireReceive"));
        var rows=Enumerable.Range(1,48).Select(Sample).ToArray();
        string binary=Header+BinaryWire(rows).TrimEnd(), text=Header+MobWireCodec.BuildMobStatesLine(rows).TrimEnd();
        string Motion(params NetNode.MobMoveSnapshot[] batch)=>MobMoveBinary.TryBuildMovesLine(batch,1,out var built)
            ? Header+built!.TrimEnd() : throw new Exception("move codec");
        string moves=Motion(rows.Select(s=>new NetNode.MobMoveSnapshot(s.Index,240,120,1,"",Gen,123)).ToArray());
        void States(string line)
        {
            Receive(guest,line);
            if(!guest.TryConsumeMobStates(out var items) || items.Count!=48) throw new Exception("states");
            NetNode.ReleaseConsumedList(items);
        }
        Measure("STATE2-48",()=>States(binary));
        Receive(guest,text);
        Receive(guest,Header+$"MOBMOVE|1,240,120,1,{Gen},walk,123,0,0");
        Check(!guest.TryConsumeMobStates(out _) && !guest.TryConsumeMobMoves(out _),"archived text refused on 113");
        Measure("MOVE-48",()=>{
            Receive(guest,moves);
            if(!guest.TryConsumeMobMoves(out var items) || items.Count!=48) throw new Exception("moves");
            NetNode.ReleaseConsumedList(items);
        });
        foreach(string parser in new[]{"ParseMobStatesPayload","ParseMobMovesPayload","TryParseCombatEvents",
            "TryParseMobAttackPayload","TryParseMobDiePayload","TryParseMobDrawPayload","TryParseMobRegistryPayload"})
            Stub(typeof(NetNode),parser,nameof(Count));
        Stub(typeof(MobWireBinary),"TryParseMobStatesBase64",nameof(Count));
        Hooks.Patch(AccessTools.Method(typeof(MobMoveBinary),"ReadMoves"),prefix:new HarmonyMethod(typeof(OptNetB),nameof(Count)));
        string? Once(NetNode node,string kind,string line)
        {
            parses=0;
            string? relay=Receive(node,line);
            Check(parses==1,$"NET-10/O06 {kind} parses={parses}");
            return relay;
        }
        Once(guest,"STATE2",binary);
        Once(guest,"STATE2 repeat",binary);
        Once(guest,"MOVE",moves);
        Once(guest,"REG",Header+$"MOBREG|{Gen}|3,Zombie,1,1");
        Once(guest,"ATK",Header+$"MOBATTACK|3,claw,1,0,0,1,1,2,1,{Gen}");
        Once(guest,"DIE",Header+$"MOBDIE|1|3|1|1|{Gen}|Wg==|T");
        string strike=Header+$"MOBEVENT|3,1,2,0,{Gen},Z§hit2|1|77|0|0|0|-|0|0|0|0|0|0";
        Check(Once(host,"HIT",strike)==null,"a strike is never relayed");
        Once(host,"DRAW",Header+$"MOBDRAW|88|3|0|1|{Gen}");
        Once(guest,"VERDICT",Header+$"MOBEVENT|3,1,1,1,{Gen},Z§hitres|1|0|hit|5|0|60|0");
        // Records of protocol 112 and records of the other role.
        foreach(var (node,old) in new[]{(host,$"MOBHIT|88|3|77|1|2|{Gen}|Z"),(host,$"MOBEVENT|3,1,1,1,{Gen},Z§die"),(host,$"MOBEVENT|3,1,1,1,{Gen},Z§hit|5|5"),
            (host,$"MOBEVENT|3,1,1,1,{Gen},Z§hitres|1|0|hit|5|0|60|0"),(guest,$"MOBEVENT|3,1,1,1,{Gen},Z§hit|5"),(guest,$"MOBEVENT|3,1,1,1,{Gen},Z§hit2|1|77|0|0|0|-|0|0|0|0|0|0")})
            Check(Receive(node,Header+old)==null,"no relay of "+old);
        Check(guest.TryConsumeMobStates(out var s) && s.Count==96 && s[47].Index==48 && s[48].Index==1,"chunks survive scope reuse in order");
        Check(guest.TryConsumeMobRegistry(out var r) && r.Single().NetId==3 && guest.TryConsumeMobAttacks(out var a) && a.Single().Index==3,"registry and attack alias");
        Check(guest.TryConsumeMobDies(out var d) && d.Single().StoryReward=='T',"DIE reward intact");
        Check(guest.TryConsumeMobHits(out var v) && v.Single().Hp==60,"one verdict, nothing of 112");
        Check(host.TryConsumeMobHits(out var h) && h.Single().UserId==2 && h.Single().DamageHint==77 && host.TryConsumeMobDraws(out var w) && w.Single().UserId==2,"host forces sender");
        Receive(host,Header+$"MOBDIE|2|4|1|1|{Gen}");
        Check(!host.TryConsumeMobDies(out _),"host ignores client DIE");
        Receive(guest,Motion(new NetNode.MobMoveSnapshot(1,888,1,1,"",Gen)));
        Check(guest.TryConsumeMobMoves(out var mv) && mv.Count==48 && mv.Single(x=>x.Index==1).X==888,"latest MOVE replaces earlier value");
        Receive(guest,binary.Replace(Header,Fresh));
        Receive(guest,binary.Replace(Header,$"MOBEPOCH|{RunId},1,{Gen},1,{Nonce}|"));
        var bad = Convert.FromBase64String(binary[(Header.Length+10)..]);
        int second = 3 + 47 + "Zombie|Zombie".Length + 1;
        BitConverter.GetBytes(0).CopyTo(bad,second);
        Receive(guest,Header+"MOBSTATE2|"+Convert.ToBase64String(bad));
        BitConverter.GetBytes(2).CopyTo(bad,second);
        BitConverter.GetBytes(42).CopyTo(bad,second+4);
        Receive(guest,Header+"MOBSTATE2|"+Convert.ToBase64String(bad));
        Receive(guest,"MOBSTATE2|invalid");
        Receive(guest,Header+"MOBSTATE2|invalid");
        Receive(guest,Header+$"MOBREG|{Gen}|1,Z,1,2;0,Z,1,2");
        Check(!guest.TryConsumeMobStates(out _) && !guest.TryConsumeMobRegistry(out _),"nonce, epoch, floor, generation and malformed lines rejected atomically");
        Receive(guest,binary);
        Check(guest.TryConsumeMobStates(out var ok) && ok.Count==48 && !Monitor.IsEntered(Field(guest,"_sync")),"recovery and monitor release");
        // 8192 is the real queue capacity. A rejected line must leave the entire queue intact,
        // and a valid chunk that cannot fit must still signal backpressure to the transport.
        var full=Enumerable.Range(1,8192).Select(Sample).ToArray();
        Check(!MobWireBinary.TryBuildMobStatesBinary([..full,Sample(8193)],out _),"8193 records rejected");
        foreach(var chunk in full.Chunk(48)) Receive(guest,Header+BinaryWire(chunk).TrimEnd());
        bool overflow=false;
        try { Receive(guest,binary); }
        catch(Exception ex) when(ex.GetType().Name=="PendingReceiveFull") { overflow=true; }
        Check(overflow && !Monitor.IsEntered(Field(guest,"_sync")) &&
            guest.TryConsumeMobStates(out var prior) && prior.Count==8192,"full queue preserves order and releases monitor");
        nestedNode=guest;
        nestedLine=Header+BinaryWire(new[]{Sample(77)}).TrimEnd();
        Hooks.Patch(AccessTools.Method(typeof(MobWireBinary),"TryParseMobStatesBase64"),
            postfix:new HarmonyMethod(typeof(OptNetB),nameof(NestedReceive)));
        Receive(guest,binary);
        Check(guest.TryConsumeMobStates(out var nested) && nested.Count==49 && nested[0].Index==77 && nested[48].Index==48,
            "nested receive cannot borrow outer binary buffer");
        var replacement=Node(false,out _,true);
        Receive(replacement,binary);
        Receive(replacement,binary.Replace(Header,Fresh));
        Check(replacement.TryConsumeMobStates(out var current) && current.Count==48,"reconnect rejects previous ticket and accepts fresh ticket");
    }
    static NetNode? nestedNode;
    static string? nestedLine;
    static void NestedReceive()
    {
        if(nestedLine==null) return;
        string line=nestedLine;
        nestedLine=null;
        Receive(nestedNode!,line);
    }
    static bool Clock(ref double __result) { __result=frame; return false; }
    static bool Boss(Mob mob,ref bool __result) { __result=Ids[mob]==1; return false; }
    static bool Priority(Mob mob,ref MS.HostMobSyncPriority __result)
    {
        __result=Ids[mob]<=16 ? MS.HostMobSyncPriority.Active : MS.HostMobSyncPriority.Dormant;
        return false;
    }
    static bool Identify(Mob mob,ref int syncId,ref bool __result)
    {
        __result=Ids.TryGetValue(mob,out syncId);
        return false;
    }
    static bool Snapshot(int mobSyncId,ref bool sendStateSnapshot,ref State stateSnapshot,ref bool __result)
    {
        sendStateSnapshot=__result=true;
        stateSnapshot=wide ? new State(mobSyncId,12.5,-120.25,-1,50,100,new string('Ж',21),"Zombie|Zombie","~",Gen,123.5,-.075,1) : Sample(mobSyncId);
        return false;
    }
    static bool Send(IReadOnlyList<State> states) { Batches.Add(states.ToArray()); return false; }
    static bool Die() { dies++; return false; }
    static void Host(NetNode host,bool textMode)
    {
        string Wire(State[] states) => BinaryWire(states);
        ModEntry._net=host;
        AccessTools.Property(typeof(LobbySession),"NetRef").SetValue(null,host);
        Set(Sync,"s_levelIdentityToken",Gen); Set(Sync,"s_levelIdentityReady",true);
        var level=Blank(typeof(dc.pr.Level));
        var backing=Blank(typeof(Hashlink.Proxy.Objects.HashlinkObject));
        Set(backing,"<HashlinkPointer>k__BackingField",new IntPtr(123));
        Set(level,"<HashlinkObj>k__BackingField",backing);
        Set(Sync,"currentLevel",level);
        Stub(Sync,"GetCurrentFrame",nameof(Clock));
        Stub(typeof(BossSyncHelpers),"IsBossMob",nameof(Boss));
        Stub(Sync,"GetHostMobSyncPriority",nameof(Priority));
        Stub(Sync,"TryGetMobSyncId",nameof(Identify));
        Stub(Sync,"TryBuildHostMobDeltaSnapshot",nameof(Snapshot));
        Stub(typeof(NetNode),"SendMobStates",nameof(Send));
        Stub(typeof(NetNode),"SendMobDie",nameof(Die));
        Hooks.Patch(AccessTools.Method(Sync,"FlushHostPriorityResyncPass"),
            prefix:new HarmonyMethod(Csf,"SelectCatchupWindow"),finalizer:new HarmonyMethod(Csf,"RestoreCatchupWindow"));
        Hooks.Patch(AccessTools.Method(Sync,"FlushHostDeathTombstoneResends"),prefix:new HarmonyMethod(Csf,"RetainHostDeathUntilTtl"));
        var tracked=(List<Mob>)Field(Sync,"trackedMobs");
        for(int i=1;i<=129;i++)
        {
            var mob=(Mob)Blank(typeof(Mob));
            Ids[mob]=i; tracked.Add(mob);
        }
        MS.FlushHostPriorityResync(host);
        int[] first=Batches.SelectMany(b=>b.Select(s=>s.Index)).ToArray();
        Check(first.SequenceEqual(Enumerable.Range(1,48)),$"O07 first overlap records={first.Length} distinct={first.Distinct().Count()}");
        var seen=new HashSet<int>(first);
        int registry=0;
        for(int i=1;i<=17;i++)
        {
            frame+=i<6 ? 5 : 45;
            Set(Sync,"s_hostMobRegistryResendsRemaining",0);
            Batches.Clear();
            MS.FlushHostPriorityResync(host);
            foreach(var item in Batches.SelectMany(b=>b)) seen.Add(item.Index);
            if(i==2) Check(seen.Count==129 && tracked.Count==129,"O07 rotating window covers all 129 after three passes");
            if(i>=6 && (int)Field(Sync,"s_hostMobRegistryResendsRemaining")>0) registry++;
        }
        Check(registry>0 && registry<=4,$"O07 recovery registry arms={registry}/12 after bootstrap");
        // One 48-candidate dormant group at the next generation, using the same 48 rows in v4.
        tracked.RemoveRange(48,tracked.Count-48);
        Set(Sync,"s_levelIdentityGeneration",2);
        Batches.Clear();
        AccessTools.Method(Sync,"FlushHostPriorityResyncPass").Invoke(null,PrepareWindow(host,tracked));
        int[] sizes=Batches.Select(b=>Encoding.UTF8.GetByteCount(Header+Wire(b))).ToArray();
        Check(sizes.All(n=>n<=4096) && Batches.Sum(b=>b.Length)==48,$"O05 chunks={string.Join(",",Batches.Select(b=>b.Length))} bytes={string.Join(",",sizes)}");
        wide=true;
        Batches.Clear();
        MS.FlushHostDirtyMobQueue(host);
        AccessTools.Method(Sync,"FlushHostPriorityResyncPass").Invoke(null,PrepareWindow(host,tracked));
        var lengths=Batches.Select(b=>Encoding.UTF8.GetByteCount(Header+Wire(b))).ToArray();
        Check(lengths.All(n=>n<=4096) && Batches.SelectMany(b=>b).Select(x=>x.Index).Distinct().Count()==48,
            $"O05 UTF8 maximum envelope text={textMode} bytes={string.Join(",",lengths)}");
        var tombs=(IDictionary)Field(Sync,"s_hostDeathTombstonesBySyncId");
        void Remember(int gen)
        {
            var item=Activator.CreateInstance(AccessTools.Inner(Sync,"HostDeathTombstone"),true)!;
            Set(item,"MaxLife",100); Set(item,"Generation",gen); Set(item,"SyncId",7); Set(item,"SendsRemaining",18);
            tombs[7]=item;
        }
        Remember(Gen); Batches.Clear();
        var times=new List<int>();
        for(int i=0;i<600;i++)
        {
            frame=i;
            int previous=dies;
            MS.FlushHostDeathTombstoneResends(host);
            if(dies!=previous) times.Add(i);
        }
        Check(dies<=18 && dies>=6 && times.Take(4).SequenceEqual(new[]{0,8,16,24}) && times.Last()>=560 &&
            Batches.Count==dies && Batches.All(b=>b.Single().Life==0) && tombs.Count==1,
            $"O04 DIE+zero={dies} times={string.Join(",",times)}");
        // Drop the first 15 attempts, deliver zero before DIE and duplicate DIE.
        var late=Node(false,out _);
        var retry=Batches[15];
        var dieLine=Header+MobWireCodec.BuildMobDieLine(new NetNode.MobDie(1,7,0,0,Gen,"Zombie")).TrimEnd();
        Receive(late,Header+Wire(retry).TrimEnd());
        Receive(late,dieLine);
        Receive(late,dieLine);
        Check(late.TryConsumeMobStates(out var zero) && zero.Single().Life==0 &&
            late.TryConsumeMobDies(out var copies) && copies.Count==2 && copies.All(d=>d.MobIndex==zero[0].Index),
            "O04 late retry enters both queues even in reverse order");
        frame=600;
        MS.FlushHostDeathTombstoneResends(host);
        Check(tombs.Count==0,"O04 TTL expires");
        Remember(Gen+1); frame=1;
        MS.FlushHostDeathTombstoneResends(host);
        Check(tombs.Count==0 && times.Count==dies,"O04 old generation discarded");
        Manifest(host,tracked[0]);
    }
    static object[] PrepareWindow(NetNode host,List<Mob> tracked)
    {
        var scratch=(List<Mob>)Field(Sync,"s_batchMobsScratch");
        scratch.Clear(); scratch.AddRange(tracked);
        return new object[]{host,false,false,true};
    }
    static void Manifest(NetNode host,Mob mob)
    {
        object store=New("HostManifestStore");
        Put("HostManifests",host,store);
        object Install(int n)
        {
            object manifest=New("MobManifest");
            Set(manifest,"Generation",Gen);
            Set(store,"Active",manifest);
            var entries=(IList)Field(manifest,"Entries");
            for(int id=1;id<=n;id++)
            {
                var birth=New("MobBirth");
                Set(birth,"Id",id);
                entries.Add(birth);
            }
            return manifest;
        }
        var active=Install(129);
        var visit=AccessTools.Method(Csf,"ObserveRuntimeBirth").CreateDelegate<Action<Mob,int,bool>>();
        string json=JsonConvert.SerializeObject(active);
        int i=0;
        Measure("O03-host-129",()=>visit(mob,++i%129+1,true));
        Check(json==JsonConvert.SerializeObject(active),"O03 index invisible in JSON");
        AccessTools.Method(Csf,"RememberManifestDeath").Invoke(null,new object[]{host,129,Gen});
        var next=Install(129);
        visit(mob,129,true);
        Check((bool)Field(((IList)Field(active,"Entries"))[128]!,"Dead") &&
            !(bool)Field(((IList)Field(next,"Entries"))[128]!,"Dead"),"O03 active manifest isolation");
    }
    static void Anchor(NetNode host,object state)
    {
        object Seat(string nonce)
        {
            object key=new(),context=New("JoinContext");
            Set(context,"Nonce",nonce);
            Put("HostConnections",key,context);
            return key;
        }
        var one=Field(((IDictionary)Field(state,"Peers"))[2]!,"Connection");
        var two=Seat(new string('e',32));
        bool Allowed(object key) => (bool)AccessTools.Method(Csf,"AddressWireToPeer").Invoke(null,
            new object?[]{host,key,"SPAWNANCHOR|3|5|Prison\n",null,0})!;
        int sent=0;
        for(int i=0;i<60;i++) if(Allowed(one)) sent++;
        Check(sent==0 && Allowed(two),$"PLATFORM-O06 settled={sent}/60 late peer allowed={Allowed(two)}");
        ((IDictionary)Field(state,"Peers")).Clear();
        Check(Allowed(one) && Allowed(two),"PLATFORM-O06 reopen on level reset");
    }
    // The standalone driver compiles this file with its full source path. Reuse its
    // exact build and references, with a separate DCCM root and startup policy per child.
    const string ChildMode = "TC_OPT_NETB_CHILD_MODE";
    static int RunChild(string mode,[CallerFilePath] string source="")
    {
        var driver=Path.GetFullPath("../Test-OptNetB.ps1",Path.GetDirectoryName(source)!);
        var build=Path.GetFullPath("../..",Path.GetDirectoryName(typeof(NetNode).Assembly.Location)!);
        var work=Path.GetDirectoryName(Environment.GetEnvironmentVariable("DCCM_OverridePath_CORE_ROOT"))!;
        var start=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false };
        foreach(string arg in new[]{"-NoProfile","-NonInteractive","-File",driver,"-Build",build,
            "-RefDir",Path.GetDirectoryName(typeof(Harmony).Assembly.Location)!,"-WorkDir",Path.Combine(work,mode)})
            start.ArgumentList.Add(arg);
        start.Environment[ChildMode]=mode;
        if(mode=="Text") start.Environment["DCCM_MOB_WIRE_TEXT"]="1";
        else start.Environment.Remove("DCCM_MOB_WIRE_TEXT");
        using var child=Process.Start(start)!;
        child.WaitForExit();
        return child.ExitCode;
    }
    public static int Run()
    {
        var mode=Environment.GetEnvironmentVariable(ChildMode);
        if(mode==null) return RunChild("Binary") | RunChild("Text");
        if(mode!="Binary" && mode!="Text") throw new Exception("Unknown wire mode");
        bool textMode=mode=="Text";
        Check(MobWireBinary.UseBinaryWire,$"mandatory v4, legacy text override={textMode} pid={Environment.ProcessId}");
        var host=Node(true,out var state);
        var guest=Node(false,out _);
        Ingress(host,guest);
        Anchor(host,state);
        Host(host,textMode);
        Console.WriteLine($"OPT-NETB checks={checks} failures={failures}");
        return failures;
    }
}
