[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Benchmark','Framing','Ids','Dispatch','Coordinates','Packets','Graphs','Wake','Decode','DecodeHold')]
    [string]$Case = 'All',
    [ValidateSet('Off','On')][string]$DecodeMode)
# Each mode gets a fresh process. The setting is sampled once by SwitchTable.
if ($DecodeMode) { $env:TC_RX_DECODE_OUTSIDE_LOCK = if ($DecodeMode -eq 'On') { '1' } else { $null } }
# Invoke in a fresh pwsh. The product readers use memory streams and managed bridge
# doubles. The Steam packet test replaces the three SDK entry points before any poll.
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$references = @('0Harmony.dll','Steamworks.NET.dll','Serilog.dll','ModCore.dll','ModCore.Common.dll') | ForEach-Object { Join-Path $RefDir $_ }
$references += Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$extra = @()
if ($DecodeMode) {
    $dir = [IO.Directory]::CreateTempSubdirectory('tc-rx-decode-').FullName
    $extra = @("$dir/Rx.cs","$dir/Hold.cs")
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Network;

public static partial class RxDecode
{
    static readonly Harmony Hooks = new("TwinCells.Offline.RxDecode");
    static readonly Type Csf = typeof(CoopSyncFixes);
    static readonly string Run = new('a',32), Nonce = new('b',32);
    const string Header = "MOBEPOCH|0000000000000001|", Fresh = "MOBEPOCH|0000000000000002|";
    static int checks, reads, locked, calls;
    static object gate = null!;
    static readonly ManualResetEventSlim parsed = new(false), resume = new(false);
    static bool pause;
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        checks++;
    }
    static string Binary(int count,int first=1)
    {
        var rows = Enumerable.Range(first,count).Select(id =>
            new NetNode.MobStateSnapshot(id,240,120,1,100,100,"idle","Bat","",7,123)).ToArray();
        if (!MobWireBinary.TryBuildMobStatesBinary(rows,out var bytes)) throw new Exception("binary");
        return Header + "MOBSTATE2|" + Convert.ToBase64String(bytes!);
    }
    static string Motion(params (int Id,double X)[] rows) => MobMoveBinary.TryBuildMovesLine(
        rows.Select(r=>new NetNode.MobMoveSnapshot(r.Id,r.X,2,-1,"",7,1)).ToArray(),1,out var line)
        ? Header+line!.TrimEnd() : throw new Exception("motion");
    static object Field(object obj,string name) => AccessTools.Field(obj.GetType(),name).GetValue(obj)!;
    static void Set(object obj,string name,object value) => AccessTools.Field(obj.GetType(),name).SetValue(obj,value);
    static long Count(string name) => (long)AccessTools.Field(Csf,"Wire"+name).GetValue(null)!;
    static object Ticket(long epoch)
    {
        var ticket=Activator.CreateInstance(AccessTools.Inner(Csf,"WireTicket"),Run,epoch,7,1,Nonce)!;
        Set(ticket,"Index",(ulong)epoch); Set(ticket,"Transfer",epoch);
        return ticket;
    }
    static void Adopt(object state,long epoch)
    {
        var auth=New("WireAuthority");
        Set(auth,"RunNonce",Run); Set(auth,"Generation",7); Set(auth,"Floor",1); Set(auth,"Epoch",epoch);
        Set(state,"Expected",auth); Set(state,"ClientTicket",Ticket(epoch));
    }
    static void Connection(string table,object key)
    {
        var store=AccessTools.Field(Csf,table).GetValue(null)!;
        var context=store.GetType().GetMethod("GetOrCreateValue")!.Invoke(store,[key])!;
        Set(context,"Nonce",Nonce);
    }
    static object New(string name) => Activator.CreateInstance(AccessTools.Inner(Csf,name),true)!;
    static object Admit(NetNode node)
    {
        gate = Field(node,"_sync");
        var state = New("WireState");
        if (!node.IsHost) { Connection("ClientConnections",node); Adopt(state,1); Set(state,"ClientOpen",true); }
        else
        {
            var auth = New("WireAuthority");
            Set(auth,"RunNonce",Run); Set(auth,"Generation",7); Set(auth,"Floor",1); Set(auth,"Epoch",1L);
            Set(state,"Host",auth);
            for (int id=2;id<=3;id++)
            {
                var peer = New("WirePeer");
                var ticket=Ticket(1);
                Set(ticket,"Index",(ulong)(id-1));
                Set(peer,"Ticket",ticket); Set(peer,"Open",true);
                ((IDictionary)Field(state,"Peers")).Add(id,peer);
            }
        }
        var table = AccessTools.Field(Csf,"WireStates").GetValue(null)!;
        AccessTools.Method(table.GetType(),"Add").Invoke(table,[node,state]);
        return state;
    }
    static void Observe()
    {
        Interlocked.Increment(ref calls);
        if (ReceiveLog.ReaderArrival.HasValue) Interlocked.Increment(ref reads);
        if (Monitor.IsEntered(gate)) Interlocked.Increment(ref locked);
        if (pause)
        {
            parsed.Set();
            if (!resume.Wait(10000)) throw new TimeoutException("world cut");
        }
    }
    public static void Install(bool timing)
    {
        if (timing) InstallTiming();
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficFastPath"),
            prefix:new HarmonyMethod(Csf,"KeepWireEventOrdered"));
        Hooks.Patch(AccessTools.Method(typeof(NetNode),"TryHandleMobTrafficLineCore"),
            prefix:new HarmonyMethod(Csf,"ValidateWireReceive"),postfix:new HarmonyMethod(Csf,"PreserveWireRelay"),
            finalizer:new HarmonyMethod(Csf,"ReleaseWireReceive"));
        if (timing) return;
        var probe = new HarmonyMethod(typeof(RxDecode),nameof(Observe));
        foreach (var name in new[] {"ParseMobMovesPayload","ParseMobStatesPayload","TryParseCombatEvents",
            "TryParseMobDiePayload","TryParseMobDrawPayload","TryParseMobAttackPayload"})
            Hooks.Patch(AccessTools.Method(typeof(NetNode),name),postfix:probe);
        Hooks.Patch(AccessTools.Method(typeof(MobMoveBinary),"ReadMoves"),postfix:probe);
        Hooks.Patch(AccessTools.Method(typeof(MobWireBinary),"TryParseMobStatesBase64"),postfix:probe);
    }
    public static void Timing(NetNode node,bool on) { Admit(node); Measure(node,on); }
    public static void Replay(NetNode node,bool steam,bool on)
    {
        var state = Admit(node);
        string move = Motion((3,1));
        string single = Binary(1,4);
        string bin = Binary(2);
        string die = Header+"MOBDIE|1|3|1|2|7|Wg==|T";
        string[] ordered = ["USER|1|first",single,"HP|1|8|9",bin,die,Header+"MOBEVENT|9,1,2,1,7,Bat§hitres|1|0|hit|5|0|60|0",
            Header+"MOBATTACK|3,claw,1,0,0,1,1,2,1,7","USER|1|last"];
        long a=Count("Accepted"), r=Count("Rejected"), initialRejected=r;
        calls=reads=locked=0;
        var wire = ordered.ToList();
        wire.Insert(2,move);
        wire.Add(Motion((3,42)));
        ReceiveProbeSink.Feed(node,steam,string.Join('\n',wire)+"\n",null,1);
        Check(node.TryConsumeMobMoves(out var moves) && moves.Single().X==42,"latest move outside FIFO");
        Check(!node.TryConsumeMobStates(out _) && !node.TryConsumeMobDies(out _) && Count("Accepted")==a+2,"early apply");
        foreach (var row in ordered) Check(node.RunOneReceive(false)==row,"FIFO "+row);
        Check(node.RunOneReceive(false)==null,"extra callback");
        Check(node.TryConsumeMobStates(out var s) && s.Select(x=>x.Index).SequenceEqual(new[]{4,1,2}),"state chunks");
        Check(node.TryConsumeMobDies(out var d) && d.Select(x=>x.MobIndex).SequenceEqual(new[]{3}) && d[0].StoryReward=='T',"deaths");
        Check(node.TryConsumeMobHits(out var v) && v.Single().MobIndex==9 && v.Single().Hp==60,"verdict");
        Check(node.TryConsumeMobAttacks(out var at) && at.Single().Index==3,"attack alias");
        Check(Count("Accepted")==a+7 && Count("Rejected")==r,"accepted set");
        Console.WriteLine($"DECODE steam={steam} on={on} parses={calls} reader={reads} locked={locked}");
        Check(calls==7 && reads==(on?7:2) && locked==(on?0:7),"expected one decode at the correct thread/lock boundary");
        var unstamped = Count("Unstamped");
        string BadSecondRow(int field,int value)
        {
            var bytes=Convert.FromBase64String(bin[(Header.Length+10)..]);
            const int second=3+47+7; // v4 prefix, first record, idle/Bat
            BitConverter.GetBytes(value).CopyTo(bytes,second+field);
            return Header+"MOBSTATE2|"+Convert.ToBase64String(bytes);
        }
        string BadSecondMove()
        {
            var bytes=Convert.FromBase64String(Motion((3,1),(5,1))[(Header.Length+9)..]);
            BitConverter.GetBytes(160000001).CopyTo(bytes,11+19+2);
            return Header+"MOBMOVE2|"+Convert.ToBase64String(bytes);
        }
        string[] bad = [BadSecondMove(),move+"AAAA",Header+"MOBSTATE|4,1,2,1,8,9,7,idle,Bat,",
            BadSecondRow(0,0),BadSecondRow(4,8),bin+".",Header+"MOBSTATE2|%%",
            bin[..^4],Header+"MOBDIE|1|5|NaN|2|7",Header+"MOBEVENT|9,NaN,2,1,7,Bat§hitres|1|0|hit|5|0|60|0",Header+"MOBEVENT|9,1,2,1,7,Bat§die",Header+"MOBEVENT|9,1,2,1,7,Bat§hit|5",
            Header+"MOBREG|7|5,Bat,1,2;0,Bat,2,3",die.Replace(Header,Fresh)];
        foreach (var row in bad)
        {
            ReceiveProbeSink.Feed(node,steam,row+"\n",null,1);
            Check(node.RunOneReceive(false)==(row.StartsWith(Header+"MOBMOVE") ? null : row),"bad FIFO");
            if (row.StartsWith(Header+"MOBSTATE|")) ++unstamped;
            else ++r;
            Check(Count("Rejected")==r && Count("Unstamped")==unstamped && Count("Accepted")==a+7,"failed atomic rejection "+row);
        }
        Check(!node.TryConsumeMobStates(out _) && !node.TryConsumeMobDies(out _) && !node.TryConsumeMobMoves(out _),"partial batch leaked");
        // A ticket replaced after framing must win over the speculative payload.
        ReceiveProbeSink.Feed(node,steam,bin+"\n"+die+"\n",null,1);
        lock(gate) Adopt(state,2);
        Check(node.RunOneReceive(false)==bin && node.RunOneReceive(false)==die && Count("Rejected")==r+2,"ordered world cut");
        Check(!node.TryConsumeMobStates(out _) && !node.TryConsumeMobDies(out _),"stale ordered data");
        lock(gate) Adopt(state,1);
        if (on)
        {
            parsed.Reset(); resume.Reset(); pause=true;
            var worker=Task.Run(()=>ReceiveProbeSink.Feed(node,steam,move+"\n",null,1));
            try
            {
                Check(parsed.Wait(5000) && Monitor.TryEnter(gate,1000),"move decode still holds _sync");
                try { Adopt(state,2); }
                finally { Monitor.Exit(gate); }
            }
            finally { pause=false; resume.Set(); worker.GetAwaiter().GetResult(); }
        }
        else
        {
            lock(gate) Adopt(state,2);
            ReceiveProbeSink.Feed(node,steam,move+"\n",null,1);
        }
        Check(!node.TryConsumeMobMoves(out _) && Count("Rejected")==r+3,"stale move");
        string fresh=bin.Replace(Header,Fresh);
        ReceiveProbeSink.Feed(node,steam,fresh+"\n",null,1);
        Check(node.RunOneReceive(false)==fresh && node.TryConsumeMobStates(out var freshStates) && freshStates.Count==2,"post-cut recovery");
        Console.WriteLine($"DECODE replay steam={steam} accepted={Count("Accepted")-a} rejected={Count("Rejected")-initialRejected} FIFO={ordered.Length}");
        lock(gate) Adopt(state,1);
        // A boss prerequisite can park a prefix. During an exit the next live
        // row can then pass that prefix. No queued result may be used twice.
        var inbox=(ReceiveInbox)Field(node,"_clientReceive");
        string reg=Header+"MOBREG|7|1,Bat,2,3";
        calls=reads=locked=0;
        ReceiveProbeSink.Feed(node,steam,string.Join('\n',bin,reg,die,single)+"\n",null,1);
        Check(inbox.TryTakeBossRegistry(out var registry) && registry!.Line==reg,"boss prerequisite");
        try { node.TryHandleMobTrafficLineCore(registry!.Line,1,false,out _); }
        finally { inbox.Applied(); }
        Check(inbox.TryTakeDuringExit(null,out var exit) && exit!.Line==die,"exit bypass");
        try { node.TryHandleMobTrafficLineCore(exit!.Line,1,false,out _); }
        finally { inbox.Applied(); }
        Check(node.RunOneReceive(false)==bin && node.RunOneReceive(false)==single &&
            node.TryConsumeMobStates(out var after) && after.Select(x=>x.Index).SequenceEqual(new[]{1,2,4}),"parked states");
        Check(node.TryConsumeMobDies(out var death) && death.Single().MobIndex==3,"exit death");
        Check(calls==3 && reads==(on?3:0),"reparsed parked or bypassed row");
        ReceiveProbeSink.Feed(node,steam,bin+"\n"+die+"\n",null,1);
        Check(inbox.TryTake(false,out var skipped) && skipped!.Line==bin,"retired item");
        inbox.Applied(); // A retired peer can skip the callback after the raw dequeue.
        Check(node.RunOneReceive(false)==die,"remaining death");
        ReceiveProbeSink.Feed(node,steam,single+"\n",null,1);
        Check(node.RunOneReceive(false)==single && node.TryConsumeMobStates(out var tail) && tail.Single().Index==4 &&
            calls==(on?6:5),"retirement pinned a stale head");
        // A live 113 epoch requires binary v4 state and MOBMOVE2.
        string sparse=Header+"MOBSTATE|;;bad,NaN,2,1,1,1,7,a,b,c;5,2,3,1,4,5,7,,,;short;6,1,2,1,3,4,7,x,y,z,8,9,10,ignore";
        string partial=Header+"MOBMOVE|9,3,2,1,7,,8,0,0";
        ReceiveProbeSink.Feed(node,steam,sparse+"\n"+partial+"\n",null,1);
        Check(node.RunOneReceive(false)==sparse && node.RunOneReceive(false)==null,"sparse FIFO");
        Check(!node.TryConsumeMobStates(out _),"archived text state rejected");
        Check(!node.TryConsumeMobMoves(out _),"archived text MOVE rejected");
    }
    public static void Concurrent(NetNode node,bool on)
    {
        var state=Admit(node);
        var add=AccessTools.Method(typeof(ReceiveHardening),"AddPeer");
        var tcp=add.Invoke(null,[node,false,2])!;
        var steam=add.Invoke(null,[node,true,3])!;
        foreach(var (id,physical) in new[]{(2,tcp),(3,steam)})
        {
            Connection("HostConnections",physical);
            Set(((IDictionary)Field(state,"Peers"))[id]!,"Connection",physical);
        }
        const int n=12;
        string Lines(int id) => string.Concat(Enumerable.Range(1,n).Select(i =>
            (id==2?Header:Fresh)+$"MOBEVENT|{100*id+i},1,2,0,7,Bat§hit2|{i}|77|0|0|0|-|0|0|0|0|0|0\n"+(id==2?Header:Fresh)+$"MOBDRAW|88|{100*id+i}|0|1|7\n"));
        calls=reads=locked=0;
        using var start=new Barrier(2);
        void Feed(bool useSteam,object peer,int id)
        {
            if (!start.SignalAndWait(5000)) throw new TimeoutException("parallel readers");
            ReceiveProbeSink.Feed(node,useSteam,Lines(id),peer,id);
        }
        Task.WaitAll(Task.Run(()=>Feed(false,tcp,2)),Task.Run(()=>Feed(true,steam,3)));
        // A live host has one transport. Select each fixture's table only after both readers are done.
        foreach (int id in new[]{2,3})
        {
            Set(node,"_useSteamTransport",id==3);
            foreach (string row in Lines(id).Split('\n',StringSplitOptions.RemoveEmptyEntries))
                Check(node.RunOneReceive(false)==row,"peer FIFO "+id);
            Check(node.TryConsumeMobHits(out var hits) && hits.All(x=>x.UserId==id) &&
                hits.Select(x=>x.MobIndex).SequenceEqual(Enumerable.Range(100*id+1,n)),"sender hits "+id);
            Check(node.TryConsumeMobDraws(out var draws) && draws.All(x=>x.UserId==id) &&
                draws.Select(x=>x.MobIndex).SequenceEqual(Enumerable.Range(100*id+1,n)),"sender draws "+id);
        }
        Check(calls==4*n && reads==(on?4*n:0) && locked==(on?0:4*n),"parallel parse counts");
        string evt=Fresh+$"MOBEVENT|3,1,1,1,7,Z§hit2|{n+1}|5|0|0|0|-|0|0|0|0|0|0";
        calls=reads=locked=0;
        ReceiveProbeSink.Feed(node,true,evt+"\n",steam,3);
        Check(!node.TryConsumeMobHits(out _) && node.RunOneReceive(false)==evt &&
            node.TryConsumeMobHits(out var strikes) && strikes.Single().MobIndex==3,"ordered host event");
        Check(calls==1 && reads==(on?1:0) && locked==(on?0:1),"ordered host event parser");
        Check(node.TryHandleMobTrafficLineCore(evt,3,true,out var relay) && relay==null && !node.TryConsumeMobHits(out _),"a repeated strike goes nowhere");
        var peer3=((IDictionary)Field(state,"Peers"))[3]!;
        string hit=Fresh+$"MOBEVENT|1,1,2,0,7,Bat§hit2|{n+2}|4|0|0|0|-|0|0|0|0|0|0";
        ReceiveProbeSink.Feed(node,true,hit+"\n",steam,3);
        lock(gate) Set(peer3,"Open",false);
        Check(node.RunOneReceive(false)==hit && !node.TryConsumeMobHits(out _),"peer retired before apply");
        Console.WriteLine($"DECODE on={on} parallel={4*n} checks={checks}");
    }
}
'@ | Set-Content -LiteralPath $extra[0] -Encoding utf8NoBOM
    @'
using System;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using HarmonyLib;

public static partial class RxDecode
{
    // Time only the outer WireEpoch monitor. Do not patch Monitor itself or
    // charge wait, queue draining or the finalizer's buffer return to the hold.
    [ThreadStatic] static long enteredAt, heldTicks;
    [ThreadStatic] static int acquisitions, holds;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void TimedEnter(object gate)
    {
        Monitor.Enter(gate);
        acquisitions++;
        enteredAt = Stopwatch.GetTimestamp();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TimedTryEnter(object gate)
    {
        if (!Monitor.TryEnter(gate)) return false;
        acquisitions++;
        enteredAt = Stopwatch.GetTimestamp();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void TimedExit(object gate)
    {
        long end = Stopwatch.GetTimestamp();
        Monitor.Exit(gate);
        heldTicks += end - enteredAt;
        holds++;
    }

    static IEnumerable<CodeInstruction> TimeMonitor(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var i in instructions)
        {
            if (i.operand is MethodInfo m && m.DeclaringType == typeof(Monitor) &&
                m.Name is "Enter" or "TryEnter" or "Exit" && m.GetParameters().Length == 1)
                i.operand = AccessTools.Method(typeof(RxDecode), "Timed" + m.Name);
            yield return i;
        }
    }

    public static void InstallTiming()
    {
        foreach (string method in new[] { "ValidateWireReceive", "ReleaseWireReceive" })
            Hooks.Patch(AccessTools.Method(Csf, method),
                transpiler: new HarmonyMethod(typeof(RxDecode), nameof(TimeMonitor)));
    }

    public static void Measure(NetNode guest, bool on)
    {
        const int rows = 48, n = 256, batches = 7;
        long? saved = TwinCells.Network.ReceiveLog.ReaderArrival;
        try
        {
            for (int kind = 0; kind < 2; kind++)
            {
                bool move = kind == 0;
                string name = move ? "MOVE" : "STATE2";
                string line = move ? Motion(Enumerable.Range(1, rows).Select(id => (id, 240d)).ToArray()) : Binary(rows);
                long arrival = Stopwatch.GetTimestamp();
                long[] ticks = new long[batches], bytes = new long[batches];
                for (int b = -1; b < batches; b++) // first batch warms both parser and queues
                {
                    heldTicks = acquisitions = holds = 0;
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < n; i++)
                    {
                        // Include staging and recycling, omitting only framing and
                        // raw inbox allocation common to both modes.
                        TwinCells.Network.ReceiveLog.ReaderArrival = arrival;
                        if (!move)
                        {
                            if (guest.TryHandleMobTrafficFastPath(line,1)) throw new Exception("STATE2 passed FIFO");
                            TwinCells.Network.ReceiveLog.ReaderArrival = null;
                        }
                        if (!guest.TryHandleMobTrafficLineCore(line, 1, false, out _))
                            throw new Exception("unhandled " + name);
                        if (move)
                        {
                            if (!guest.TryConsumeMobMoves(out var moves) || moves.Count != rows) throw new Exception(name);
                            NetNode.ReleaseConsumedList(moves);
                        }
                        else
                        {
                            if (!guest.TryConsumeMobStates(out var states) || states.Count != rows) throw new Exception(name);
                            NetNode.ReleaseConsumedList(states);
                        }
                    }
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                    if (acquisitions != n || holds != n || heldTicks <= 0) throw new Exception($"{name} on={on} timing missed monitor acquisitions={acquisitions} holds={holds}/{n}");
                    if (b >= 0) { ticks[b] = heldTicks; bytes[b] = allocated; }
                }
                Array.Sort(ticks);
                Array.Sort(bytes);
                long t = ticks[batches / 2], a = bytes[batches / 2];
                Console.WriteLine(FormattableString.Invariant($"HOLD {name} ns={t * 1e9 / Stopwatch.Frequency / n:F2} bytes={(double)a / n:0.########}"));
            }
        }
        finally { TwinCells.Network.ReceiveLog.ReaderArrival = saved; }
    }
}
'@ | Set-Content -LiteralPath $extra[1] -Encoding utf8NoBOM
}
$lib = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -AsPartsFixture -Sources ($extra + @(
    "$PSScriptRoot/fixtures/ReceiveHardening.cs", "$PSScriptRoot/fixtures/ReceiveProbeSink.cs",
    "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/RestartRecordingBridge.cs"
)) -References $references
if ($DecodeMode) { $probe = $lib.GetType('RxDecode',$true) }
$test = $lib.GetType('ReceiveHardening', $true)
$errorsFound = [Collections.Generic.List[string]]::new()
function Test-Group([string]$group, [scriptblock]$body) {
    if ($Case -notin 'All',$group) { return }
    try {
        & $body
        Write-Host "PASS $group"
    } catch {
        Write-Host "FAIL $group $($_.Exception.GetBaseException())"
        $errorsFound.Add($group)
    }
}
function Get-SystemCpu {
    (Get-CimInstance -ClassName Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
}
function New-ReadyClient([bool]$steam) {
    $node = New-Client $steam
    Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    return $node
}
Test-Group Benchmark {
    $null = $test::Benchmark((New-ReadyClient $false), 8192, 4096, 4)
    foreach ($row in @(@(128000,4096),@(128000,1460),@(1000000,4096))) {
        $cpu = Get-SystemCpu
        $samples = $test::Benchmark((New-ReadyClient $false), $row[0], $row[1], 3)
        $median = ($samples | Sort-Object)[1]
        $ms = ($samples | ForEach-Object { $_.ToString('F3',[Globalization.CultureInfo]::InvariantCulture) }) -join ','
        Write-Host "NET-11/HOST-01 chars=$($row[0]) read=$($row[1]) ms=[$ms] median_ms=$($median.ToString('F3',[Globalization.CultureInfo]::InvariantCulture)) CPU start/end $cpu%/$(Get-SystemCpu)%"
        if ($row[0] -eq 1000000 -and $median -ge 50) { throw '1M/4096 median exceeded 50 ms' }
    }
}
Test-Group Graphs {
    $badBounds = 0
    $mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
    $owner = $mod.GetProperty('Instance',$static)
    $previous = $owner.GetValue($null)
    $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
    $entry.levelId = 'Ossuary'
    $seen = $syncType.GetField('_lastReceivedLevelGraphSequenceByLevelId',$static).GetValue($null)
    $cache = $syncType.GetField('_remoteLevelGraphs',$static).GetValue($null)
    $reset = $syncType.GetMethod('ClearSessionWorldState',$static)
    function New-GraphText($name,$seq) {
        '{"LevelId":"' + $name + '","Seq":' + $seq + ',"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
    }
    try {
        $owner.SetValue($null,$entry)
        foreach ($steam in $false,$true) {
            foreach ($graphFirst in $false,$true) {
                $reset.Invoke($null,$null)
                $node = New-Client $steam
                Receive-Wire $node $steam 'RESTART|baseline|1|1|1'
                Receive-Wire $node $steam 'LSEED|Ossuary|40|17'
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 41)"
                Assert-Value ($cache['Ossuary'].Seq -eq 41) 'active pair missing'
                # A higher orphan advances the fence without replacing the bound pair.
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 45)"
                $syncType.GetMethod('ConsumeRemoteLevelGraph',$static).Invoke($null,@('Ossuary',$cache['Ossuary']))
                foreach ($id in 1..20) {
                    $level = "Biome$id"
                    $graph = "LGRAPH|$(New-GraphText $level ($id+50))"
                    if ($graphFirst) { Receive-Wire $node $steam $graph }
                    Receive-Wire $node $steam "LSEED|$level|$($id+50)|17"
                    Receive-Wire $node $steam $graph
                }
                Write-Host "HOST-06 steam=$steam graphFirst=$graphFirst cached=$($cache.Count) received=$($seen.Count) current=$($seen['Ossuary'])"
                Receive-Wire $node $steam 'LSEED|Ossuary|46|17'
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 44)"
                Assert-Value (!$cache.ContainsKey('Ossuary') -and $seen['Ossuary'] -eq 45) 'current stale graph republished'
                if ($seen.Count -ne 9 -or $cache.Count -ne 8) { $badBounds++ }
                foreach ($name in $cache.Keys) {
                    Assert-Value ($seen[$name] -eq $cache[$name].Seq) 'lost cached sequence'
                }
                # A restart claims PrisonStart without publishing a normal cached graph.
                $parts = @('RESTART|begin|2|-43|2|2','LSEED|PrisonStart|81|17|2',"LGRAPH|R|2|82|$(New-GraphText PrisonStart 82)")
                foreach ($index in $(if ($graphFirst) {2,1,0} else {0,1,2})) { Receive-Wire $node $steam $parts[$index] }
                Assert-Value (Try-Claim $node) 'restart not claimed'
                Write-Host "HOST-06 restart cached=$($cache.Count) received=$($seen.Count) current=$($seen['PrisonStart'])"
                if ($seen.Count -gt 9 -or $seen['PrisonStart'] -ne 82) { $badBounds++ }
                $reset.Invoke($null,$null)
                $next = New-ReadyClient $steam
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 400)"
                Receive-Wire $next $steam 'LSEED|Ossuary|1|17'
                Receive-Wire $next $steam "LGRAPH|$(New-GraphText Ossuary 1)"
                Assert-Value ($seen.Count -eq 1 -and $cache['Ossuary'].Seq -eq 1) 'reconnect / Continue retained an old fence'
            }
        }
        Assert-Value ($badBounds -eq 0) "cached eight plus current violated $badBounds times"
    } finally {
        $owner.SetValue($null,$previous)
        $reset.Invoke($null,$null)
    }
}
Test-Group Framing {
    $failed = 0
    foreach ($hostRole in $false,$true) {
        $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $false }
        try { $test::Framing($node,$hostRole) }
        catch { $failed++; Write-Host $_.Exception.GetBaseException() }
    }
    if ($failed) { throw "framing failures on $failed role(s)" }
    $test::Limits((New-ReadyClient $false))
}
Test-Group Dispatch {
    $test::InstallFault()
    $failed = 0
    foreach ($hostRole in $true,$false) {
        foreach ($steam in $true,$false) {
            foreach ($faultFirst in $true,$false) {
                $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $steam }
                try { $test::Dispatch($node,$hostRole,$steam,$faultFirst) }
                catch {
                    $failed++
                    Write-Host "HOST-03 host=$hostRole steam=$steam faultFirst=$faultFirst $($_.Exception.GetBaseException())"
                }
            }
        }
    }
    if ($failed) { throw "dispatch failed $failed/8" }
}
Test-Group Packets { $test::Packets() }
Test-Group Wake {
    foreach ($hostRole in $false,$true) {
        $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $true }
        $test::WorkerWake($node, $hostRole)
    }
}
Test-Group Ids {
    $failed = 0
    foreach ($first in $false,$true) {
        foreach ($steam in $true,$false) {
            foreach ($hostRole in $false,$true) {
                $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $steam }
                try { $test::Ids($node,$hostRole,$steam,$first) }
                catch { $failed++; Write-Host $_.Exception.GetBaseException() }
            }
        }
        try {
            $lines = $test::Relay((New-TestServer),$first)
            $test::Relayed((New-ReadyClient $true),$lines)
        } catch { $failed++; Write-Host $_.Exception.GetBaseException() }
    }
    if ($failed) { throw "id checks failed $failed/10" }
}
Test-Group Coordinates {
    $failures = 0
    foreach ($steam in $false,$true) {
        $failures += $test::Coordinates((New-ReadyClient $steam),$false,$steam)
        $failures += $test::Coordinates((New-TestServer),$true,$steam)
    }
    if ($failures) { throw "coordinates leaked in $failures groups" }
}
# These cases install WireEpoch only in child processes. The existing fixtures
# also test unwrapped traffic with the epoch hooks absent.
function Test-DecodePair([string]$group) {
    $baseline = @{}
    foreach ($mode in 'Off','On') {
        $lines = @(& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Case $group -DecodeMode $mode)
        $rc = $LASTEXITCODE
        $lines | ForEach-Object { Write-Host "$mode $_" }
        if ($rc -or $lines -notcontains "PASS $group") { throw "$group $mode failed ($rc)" }
        if ($group -eq 'DecodeHold') {
            $seen = 0
            foreach ($line in $lines) {
                if ($line -notmatch '^HOLD (MOVE|STATE2) ns=([\d.]+) bytes=([\d.]+)$') { continue }
                $kind = $Matches[1]
                $ns = [double]$Matches[2]
                $bytes = [double]$Matches[3]
                if ($mode -eq 'Off') { $baseline[$kind] = @($ns,$bytes) }
                elseif ($ns -ge $baseline[$kind][0] -or $bytes -gt $baseline[$kind][1]) {
                    throw "$kind hold time or allocation regression"
                }
                $seen++
            }
            if ($seen -ne 2) { throw "missing timing samples" }
        }
    }
}
Test-Group Decode {
    if (!$DecodeMode) { Test-DecodePair Decode; return }
    $on = $DecodeMode -eq 'On'
    $probe::Install($false)
    foreach ($steam in $false,$true) { $probe::Replay((New-ReadyClient $steam),$steam,$on) }
    $probe::Concurrent((New-TestServer),$on)
}
Test-Group DecodeHold {
    if (!$DecodeMode) { Test-DecodePair DecodeHold; return }
    $probe::Install($true)
    $probe::Timing((New-ReadyClient $false),($DecodeMode -eq 'On'))
}
$current.SetValue($null, $null)
if ($errorsFound.Count) { throw "Failed receive groups: $($errorsFound -join ', ')" }
