# Fresh pwsh 7. Exercise the built interaction methods on the existing offline proxy heap.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Benchmark)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$RefDir) { $RefDir=(Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$work=[IO.Directory]::CreateTempSubdirectory('door-cache-').FullName
$env:DCCM_OverridePath_CORE_ROOT="$work/dccm/coremod"
$dll=(Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
"DoorFixtureCache sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
$refs=foreach ($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy') {
    $path=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy="$work/GameProxy.dll"
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$names=@('PairNativeFixture','PairDropFixture','PairPinnedGraph','PairPinnedWriter','PairShapeChecks',
    'PairProcessFixture','PairSteamFixture','StoryDiskFixture','PairStoryCrashFixture','PairPlayerRegression')
$sources=@($names | ForEach-Object {Join-Path $PSScriptRoot "fixtures/$_.cs"})
$sources+=@(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -File | ForEach-Object FullName)
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using dc.en;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;

public static partial class PairNativeFixture
{
    static int scans, reads;
    static readonly List<string> frames = new();
    static Action<Door> receivedClose;
    public static void ReceiveClose(Door door, HaxeProxy.Runtime.Ref<int> delay) => receivedClose(door);
    public static IEnumerable<CodeInstruction> GuestCloseCalls(IEnumerable<CodeInstruction> code)
    {
        var close = typeof(Door).GetMethod("close",All,null,new[]{typeof(HaxeProxy.Runtime.Ref<int>)},null);
        foreach (var instruction in code)
        {
            if (instruction.Calls(close))
            {
                instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                instruction.operand = typeof(PairNativeFixture).GetMethod(nameof(ReceiveClose));
            }
            yield return instruction;
        }
    }
    public static void Scan() => scans++;
    public static void ReadDoor() => reads++;
    public static void RecordState(string __0)
    {
        if (__0.StartsWith("INTERDOOR|") && __0.Contains("|state_")) frames.Add(__0.TrimEnd());
    }

    public static void DoorCache(string directory, bool benchmark)
    {
        root = directory;
        Install();
        var sync = Interactions();
        Properties(typeof(dc.Entity),"xr yr destroyed");
        Properties(typeof(Door),"broken locked _closed autoClose");
        Properties(typeof(Hashlink.Virtuals.virtual_contentClue_doorId_id_map_), "id");
        var type = typeof(InteractionSync);
        Clock(type, "GetInteractionCache", "RebuildInteractionCache", "BroadcastAuthoritativeDoorStates");
        Hooks.Patch(type.GetMethod("RebuildInteractionCache",All), prefix:new HarmonyMethod(typeof(PairNativeFixture),nameof(Scan)));
        // As installed by part 19. The collision flag, not the animated pose, controls the wire state.
        Hooks.Patch(type.GetMethod("GetAuthoritativeDoorState",All),
            prefix:new HarmonyMethod(typeof(CoopSyncFixes).GetMethod("ReadNativeDoorState",All)),
            postfix:new HarmonyMethod(typeof(PairNativeFixture),nameof(ReadDoor)));
        if (!benchmark)
            Hooks.Patch(typeof(NetNode).GetMethod("SendRaw",All), postfix:new HarmonyMethod(typeof(PairNativeFixture),nameof(RecordState)));
        var host = LobbySession.NetRef = Node(true);
        Field(host,"ID",1);
        var hero = ModEntry.me = Blank<Hero>();
        var main = FixtureLevel(false);
        hero._level = main;
        var doors = Enumerable.Range(0,30).Select(i => {
            var d = AtFixture<Door>(main);
            d.cx = 10 + i * 2; d.cy = 12; d._closed = true;
            return d;
        }).ToArray();
        var mobs = Enumerable.Range(0,100).Select(_ => Blank<Mob>()).ToArray();
        T Bind<T>(string name) where T:Delegate => type.GetMethod(name,All).CreateDelegate<T>(sync);
        var enter = Bind<Action<Level>>("EnsureInteractionRuntimeLevel");
        var send = Bind<Action<NetNode>>("BroadcastAuthoritativeDoorStates");
        // On the base build the interaction module has no subscribers to these existing events.
        Hook_Level.hook_registerEntity add = type.GetMethod("RegisterFixture",All)?.CreateDelegate<Hook_Level.hook_registerEntity>(sync)
            ?? ((orig, level, entity) => orig(level,entity));
        Hook_Level.hook_unregisterEntity remove = type.GetMethod("UnregisterFixture",All)?.CreateDelegate<Hook_Level.hook_unregisterEntity>(sync)
            ?? ((orig, level, entity) => orig(level,entity));
        Hook_Level.orig_registerEntity push = (level, e) => level.entities.push(e);
        Hook_Level.orig_unregisterEntity drop = (level, e) => level.entities.remove(e);
        nowMs = 10000;
        enter(main);
        send(host);
        Check(reads == 30, "first frame visits all doors");
        if (benchmark)
        {
            // 100 births, then 100 deaths. Reuse actors and isolate the cache, not mob construction.
            int frame = 0;
            long broadcastBytes = 0;
            void Tick()
            {
                int i = frame % 200;
                if (i < 100) add(push, main, mobs[i]);
                else remove(drop, main, mobs[i-100]);
                nowMs = 10000 + ++frame * 1000L / 60;
                long startBytes = GC.GetAllocatedBytesForCurrentThread();
                send(host);
                broadcastBytes += GC.GetAllocatedBytesForCurrentThread() - startBytes;
            }
            const int count = 24000;
            var samples = new long[count];
            for (int i=0; i<2400; ++i) Tick();
            scans = reads = 0;
            broadcastBytes = 0;
            if (!GetSystemTimes(out long idle, out long kernel, out long user)) throw new Exception("CPU sample");
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0; i<count; ++i)
            {
                long t = Stopwatch.GetTimestamp();
                Tick();
                samples[i] = Stopwatch.GetTimestamp()-t;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread()-allocated;
            if (!GetSystemTimes(out long id, out long k, out long u)) throw new Exception("CPU sample");
            Array.Sort(samples);
            double us = 1e6/Stopwatch.Frequency;
            double cpu = 100*(1-(double)(id-idle)/(k+u-kernel-user));
            Console.WriteLine(FormattableString.Invariant($"BENCH frames={count} scans={scans} reads={reads} meanUs={samples.Average()*us:F3} medianUs={samples[count/2]*us:F3} p99Us={samples[count*99/100]*us:F3} Bpf={(double)bytes/count:F3} broadcastBpf={(double)broadcastBytes/count:F3} cpu={cpu:F2}"));
            return;
        }
        scans = reads = 0;
        add(push, main, mobs[0]); send(host);
        Check(scans == 0, "mob birth keeps cache");
        remove(drop, main, mobs[0]); send(host);
        Check(scans == 0 && reads == 16, "mob death keeps cache and 8 reads per ordinary frame");
        var foreign = FixtureLevel(false);
        var chest = Blank<TreasureChest>();
        add(push,foreign,chest); send(host);
        Check(scans==0, "inactive owner isolated");
        int calls = 0;
        foreach (dc.Entity entity in new dc.Entity[] { chest, Blank<PressurePlate>(), Blank<Teleport>(),
            Blank<VineLadder>(), Blank<Portal>(), Blank<Elevator>(), Blank<SwitchBossRune>(),
            Blank<dc.en.inter.button.Button>(), Blank<Door>() })
        {
            // Registration precedes the _level write. Removal can run after it's cleared.
            scans = 0;
            add((l,e) => { ++calls; push(l,e); },main,entity);
            entity._level = main;
            send(host); send(host);
            Check(scans == 1, entity.GetType().Name+" added");
            entity._level = null;
            remove((l,e) => { ++calls; drop(l,e); },main,entity);
            send(host); send(host);
            Check(scans == 2, entity.GetType().Name+" removed");
        }
        Check(calls == 18, "exactly one native call per event");
        scans = 0;
        var late = AtFixture<Door>(main);
        late.cx = 100; late.cy = 12; late._closed = true;
        frames.Clear();
        nowMs += 1999; send(host);
        Check(scans == 0 && frames.Count == 0, "no early repair");
        nowMs++; send(host); send(host);
        Check(scans == 1 && frames.Count == 1 && frames[0].Contains("|2400|288|state_closed|"),
            "2000 ms repair discovers a missed addition once");
        remove(drop,main,late); send(host);
        // Replay the original full pass as an oracle, independently of the dirty set and cursor.
        // On entry the new contract requires a fresh snapshot, including closed doors.
        var sent = new Dictionary<Door,(string state,long at)>(ReferenceEqualityComparer.Instance);
        var open = Bind<Hook_Door.hook_open>("Hook_Door_open");
        var close = Bind<Hook_Door.hook_close>("Hook_Door_close");
        var die = Bind<Hook_Door.hook_onDie>("Hook_Door_onDie");
        var plate = Bind<Hook_PressurePlate.hook_trigger>("ObservePlateTrigger");
        void Open(Door d) => open((v,_,_,_)=>v._closed=false,d,1,null,null);
        void Close(Door d) => close((v,_)=>v._closed=true,d,HaxeProxy.Runtime.Ref<int>.Null);
        void Compare(string label, Door[] list, bool entry=false)
        {
            if (entry) sent.Clear();
            var wire = host.AddressInteraction(hero._level).Wire ?? throw new Exception(label+" no wire");
            var expected = new List<string>();
            foreach (var d in list)
            {
                string state = d.broken ? "state_broken" : d._closed ? "state_closed" : "state_open";
                if (sent.TryGetValue(d,out var last) && last.state==state &&
                    (state=="state_closed" || nowMs-last.at < 2000)) continue;
                sent[d]=(state,nowMs);
                expected.Add($"INTERDOOR|1|{d.cx*24}|{d.cy*24}|{state}|{(d.broken?1:0)}|{wire}");
            }
            frames.Clear(); reads = 0; send(host);
            if (!frames.SequenceEqual(expected))
                throw new Exception(label+" expected "+string.Join(",",expected)+" received "+string.Join(",",frames));
            if (entry && reads != list.Length) throw new Exception(label+" incomplete replay");
        }
        void Visit(Level level, Door[] list)
        {
            hero._level=level; enter(level);
            Compare("entry",list,true); Compare("steady",list);
        }
        var a = LinkedSibling(40); var b = LinkedSibling(41);
        RetainRooms(main,a,b);
        var da = AtFixture<Door>(a); da.cx=12; da.cy=12;
        var db = AtFixture<Door>(b); db.cx=12; db.cy=12; db._closed=true;
        Visit(a,[da]); Visit(b,[db]); Visit(a,[da]); Visit(main,doors);
        Check(sent.Count==30 && reads==8,"two sub-levels, same anchors, A-B-A re-entry and parent replay");
        int branch = CoopBranchVisibilityPatch.TokenFor(a,out _);
        void Marker(int token) => host.HandleLine($"ZROOM|2|Castle|{token}|b={token}",2,out _);
        Marker(0); Compare("peer join",doors,true);
        Marker(branch); Compare("peer away",doors);
        Marker(0); Compare("peer re-entry",doors,true);
        Marker(0); Compare("steady marker",doors);
        Check(frames.Count==0 && reads==8,"peer-only branch re-entry replays exactly once");
        main.isSubLevel=true;
        Compare("same level changes branch",doors,true);
        main.isSubLevel=false;
        Compare("main again",doors,true);
        RetainRooms(main,a,b,FixtureLevel(false));
        frames.Clear(); send(host);
        Check(frames.Count == 0,"ambiguous address suppressed");
        RetainRooms(main,a,b);
        Compare("address recovered",doors,true);
        Compare("advance cursor",doors);
        Open(doors[0]); Open(doors[29]); Compare("ordered simultaneous opens",doors);
        Close(doors[0]); Close(doors[29]); Compare("ordered simultaneous closes",doors);
        scans = 0;
        Open(doors[29]); Compare("dirty",doors);
        Check(scans==1 && reads==9, "open invalidates and reads dirty plus eight others");
        doors[29].locked=true; Close(doors[29]); Compare("boss seal",doors);
        Open(doors[29]); Compare("script opens while still locked",doors);
        die(v=>v.broken=true,doors[28]); Compare("broken",doors);
        nowMs+=1999; Compare("heartbeat not due",doors);
        nowMs++; Compare("heartbeat due",doors);
        Check(frames.Count==2,"exact heartbeat for open and broken only");
        var pad = AtFixture<PressurePlate>(main);
        int pulses=0;
        plate((_,_)=>{ pulses++; Open(doors[25]); },pad,hero);
        Compare("plate press",doors);
        Close(doors[25]); Compare("plate release",doors);
        Check(pulses==1, "momentary plate edge");
        var random = new Random(112);
        for (int i=0;i<500;i++)
        {
            nowMs += random.Next(1,45);
            for (int j=0;j<i%5;j++)
            {
                var door = doors[random.Next(28)];
                if (door._closed) Open(door); else Close(door);
            }
            Compare("generated frame "+i,doors);
        }
        Check(pulses==1,"500 generated full-scan comparisons without replaying plate edges");
        // An unhooked native write converges within one sweep, never by polling all 30.
        doors[21]._closed=!doors[21]._closed;
        frames.Clear();
        for (int i=0;i<4;i++) { reads=0; send(host); if (reads!=8) throw new Exception("rotation budget"); }
        Check(frames.Count==1 && frames[0].Contains("|1248|288|"),"silent change found within four frames");
        // Simulate the native close hook from the real remote apply loop. The guest
        // should not rebuild in between all the positional lookups in a snapshot.
        var guest = LobbySession.NetRef = Node(false);
        Field(guest,"ID",2);
        guest.HandleLine("ZROOM|1|Castle|0|b=0",1,out _);
        enter(main);
        int received = 0;
        receivedClose = d => { received++; Close(d); };
        Hooks.Patch(type.GetMethod("ApplyRemoteDoorEvents",All),
            transpiler:new HarmonyMethod(typeof(PairNativeFixture),nameof(GuestCloseCalls)));
        var batch = doors.Where(d=>!d.broken).Select(d =>
            new InterDoorEvent(1,d.cx*24,d.cy*24,"state_closed",false,"Castle"){Branch=0}).ToList();
        scans = 0;
        sync.ApplyRemoteDoorEvents(batch);
        Check(received==29 && scans==1, "guest reuses one lookup pass across 29 remote closes");
        var poll = Bind<Action<Level>>("PollLocalButtonActivations");
        poll(main); poll(main);
        Check(scans==2, "guest invalidates once after the replay");
        Bind<Action<Level>>("DisposeInteractionLevel")(main);
        Check(type.GetField("_cachedInteractionLevel",All).GetValue(null)==null,"dispose clears cache");
        Console.WriteLine("PASS DoorFixtureCache");
    }
}
'@ | Set-Content -LiteralPath "$work/DoorCache.cs" -Encoding utf8NoBOM
$fixture=& "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources ($sources+"$work/DoorCache.cs") -References ($refs+@($proxy,$dll))
try { $fixture.GetType('PairNativeFixture',$true)::DoorCache($work,$Benchmark.IsPresent) }
catch { throw $_.Exception.ToString() }
