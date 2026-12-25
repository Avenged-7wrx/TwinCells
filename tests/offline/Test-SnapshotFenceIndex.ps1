[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    # Optional second build for interleaved measurements against the actual old DLL.
    [string]$BeforeBuild
)
# Run in a fresh pwsh process. No session constructor, transport or native level access.
$ErrorActionPreference = 'Stop'
$work = [IO.Directory]::CreateTempSubdirectory('tc-fence-')
try {
    $env:DCCM_OverridePath_CORE_ROOT = "$($work.FullName)/dccm/coremod"
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    $proxy = "$($work.FullName)/GameProxy.dll"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json' |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $source = "$($work.FullName)/SnapshotFenceIndex.cs"
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using dc.pr;
using dc.en;
using HarmonyLib;
using HaxeProxy.Runtime;
using DeadCellsMultiplayerMod;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static class SnapshotFenceIndex
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly Harmony Hooks = new("TwinCells.Offline.SnapshotFenceIndex");
    static readonly _Game Class = Blank<_Game>();
    static readonly Game Game = Blank<Game>();
    static readonly Hero Hero = Blank<Hero>();
    static readonly Level Level = Blank<Level>();
    static int reads;
    static readonly List<(int,char)> rewards = new();
    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static bool ReadClass(ref _Game __result) { reads++; __result=Class; return false; }
    static bool ReadGame(ref Game __result) { __result=Game; return false; }
    static bool ReadHero(ref Hero __result) { __result=Hero; return false; }
    static bool ReadLevel(ref Level __result) { __result=Level; return false; }
    static bool ReadPointer(ref IntPtr __result) { __result=(IntPtr)7; return false; }
    static bool Reward(int __0, char __1) { rewards.Add((__0,__1)); return false; }
    static void Stub(MethodInfo method, string prefix) =>
        Hooks.Patch(AccessTools.GetDeclaredMember(method), new HarmonyMethod(typeof(SnapshotFenceIndex),prefix));
    static void Check(bool ok,string detail) { if(!ok) throw new Exception(detail); }
    static FieldInfo Field(object target,string key) => (target as Type ?? target.GetType()).GetField(key,Any)
        ?? throw new MissingFieldException(key);
    static void Set(object target,string key,object value) => Field(target,key).SetValue(target is Type ? null : target,value);
    static object Get(object target,string key) => Field(target,key).GetValue(target is Type ? null : target);

    // One world per assembly. Keep reflection, object creation and validation outside the timed loop.
    record Entry(int Id,bool Dead=false,char Marker='\0');
    sealed class World
    {
        public readonly Type Fix;
        public readonly object Join, Net;
        public object New(string name) => Activator.CreateInstance(Fix.GetNestedType(name,Any),true);
        public MethodInfo Method(string name) => Fix.GetMethod(name,Any);
        public World(Assembly dll)
        {
            Fix=dll.GetType("CoopSyncFixes",true);
            Net=RuntimeHelpers.GetUninitializedObject(dll.GetType("NetNode",true));
            Set(Net,"_role",Enum.Parse(dll.GetType("NetRole"),"Client"));
            Set(dll.GetType(typeof(ModEntry).FullName),"_net",Net);
            Join=New("WorldJoin");
            Set(Join,"ActivationOnly",true);
            Set(Join,"Complete",true);
            Set(Join,"LocalPointer",(IntPtr)7);
            Set(Join,"Request",New("ActivationRequest"));
            foreach(var key in new[]{"WorldJoins","ClientConnections"})
            {
                var store=Get(Fix,key);
                store.GetType().GetMethod("Add").Invoke(store,new[]{Net,key=="WorldJoins"?Join:New("JoinContext")});
            }
            var coordinator=Get(Fix,"Coordinator");
            Set(coordinator,"_remoteDescriptor",RuntimeHelpers.GetUninitializedObject(Field(coordinator,"_remoteDescriptor").FieldType));
            Set(Get(Fix,"Mobs"),"currentLevel",Level);
            Set(Get(Fix,"Mobs"),"s_levelIdentityReady",true);
        }
        public void Adopt(Entry[] rows,long epoch=1,long revision=1,bool stale=false,bool duplicateBirth=false)
        {
            var manifest=New("MobManifest");
            var header=New("WorldHeader");
            Set(header,"Epoch",epoch); Set(header,"MobRevision",revision); Set(header,"Generation",3);
            Set(manifest,"Epoch",stale?epoch-1:epoch); Set(manifest,"Revision",revision); Set(manifest,"Generation",3);
            Set(manifest,"Frame",12.5); Set(manifest,"HighWatermark",rows.Length*2);
            var entries=(IList)Get(manifest,"Entries");
            foreach(var row in rows)
            {
                var birth=New("MobBirth");
                Set(birth,"Id",row.Id); Set(birth,"BirthId",duplicateBirth?1:entries.Count+1);
                Set(birth,"Dead",row.Dead); Set(birth,"Type","Zombie"); Set(birth,"StoryReward",row.Marker);
                entries.Add(birth);
            }
            Method("ValidateManifest").Invoke(null,new[]{manifest,header});
            Set(Join,"Header",header); Set(Join,"Manifest",manifest); Set(Join,"ManifestApplied",true);
        }
        public Action Validation()
        {
            var validate=Method("ValidateManifest");
            var args=new[]{Get(Join,"Manifest"),Get(Join,"Header")};
            Action run=() => validate.Invoke(null,args);
            for(int i=0;i<32;i++) run();
            return run;
        }
        public IEnumerable<double> MoveOrder(List<NetNode.MobMoveSnapshot> input)
        {
            var type=Net.GetType().GetNestedType("MobMoveSnapshot",Any);
            var moves=Array.CreateInstance(type,input.Count);
            for(int i=0;i<input.Count;i++)
            {
                var x=input[i];
                moves.SetValue(Activator.CreateInstance(type,x.Index,x.X,0d,1,"",x.Generation,x.Time,0d,0d),i);
            }
            object[] args={moves};
            Method("FenceSnapshotMoves").Invoke(null,args);
            foreach(object move in (IEnumerable)args[0]) yield return (double)Get(move,"X");
        }
        public Action Batch(int count)
        {
            Adopt(Enumerable.Range(1,count).Select(i=>new Entry(i)).ToArray());
            var type=Net.GetType().GetNestedType("MobMoveSnapshot",Any);
            var moves=Array.CreateInstance(type,40);
            for(int i=0;i<moves.Length;i++)
                moves.SetValue(Activator.CreateInstance(type,1+(i*997)%count,0d,0d,1,"",3,12.5,0d,0d),i);
            return (Action)typeof(SnapshotFenceIndex).GetMethod(nameof(Bind),Any).MakeGenericMethod(type)
                .Invoke(null,new object[]{Method("FenceSnapshotMoves"),moves});
        }
    }
    delegate void Fence<T>(ref IReadOnlyList<T> rows);
    static Action Bind<T>(MethodInfo method,T[] moves)
    {
        var filter=method.CreateDelegate<Fence<T>>();
        return () => {
            IReadOnlyList<T> rows=moves;
            filter(ref rows);
            Check(ReferenceEquals(moves,rows),"all-live batch changed");
        };
    }

    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle,out long kernel,out long user);
    static (long idle,long total) Cpu()
    {
        Check(GetSystemTimes(out var idle,out var k,out var u),"CPU counters");
        return (idle,k+u);
    }
    static int Measure(string label,int size,Action batch,bool validating=false)
    {
        reads=0;
        var cpu=Cpu();
        var bytes=GC.GetAllocatedBytesForCurrentThread();
        var start=Stopwatch.GetTimestamp();
        int n=0;
        do {
            for(int i=0;i<128;i++) batch();
            n+=128;
        } while(Stopwatch.GetElapsedTime(start).TotalMilliseconds<180);
        var us=Stopwatch.GetElapsedTime(start).TotalMicroseconds/n;
        var allocated=GC.GetAllocatedBytesForCurrentThread()-bytes;
        var end=Cpu();
        double load=100*(1-(double)(end.idle-cpu.idle)/(end.total-cpu.total));
        if(validating)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"VALIDATE {label} entries={size} us/manifest={us:F4} B/manifest={(double)allocated/n:F3} CPU={load:F2}%"));
            return 0;
        }
        Console.WriteLine(FormattableString.Invariant(
            $"FENCE {label} entries={size} rows=40 batches={n} us/batch={us:F4} B/batch={(double)allocated/n:F3} reads/batch={reads/n} CPU={load:F2}%"));
        return reads==n?0:1;
    }
    delegate bool Hit(NetNode.MobHit hit,ref Mob result);
    static void Equivalent(World world,World old)
    {
        var states=world.Method("FenceSnapshotStates").CreateDelegate<Fence<NetNode.MobStateSnapshot>>();
        var moves=world.Method("FenceSnapshotMoves").CreateDelegate<Fence<NetNode.MobMoveSnapshot>>();
        var attacks=world.Method("FenceSnapshotAttacks").CreateDelegate<Fence<NetNode.MobAttack>>();
        var deaths=world.Method("FenceSnapshotDeaths").CreateDelegate<Fence<NetNode.MobDie>>();
        var registry=world.Method("FenceSnapshotRegistry").CreateDelegate<Action<List<NetNode.MobRegistryEntry>>>();
        var hit=world.Method("FenceSnapshotHit").CreateDelegate<Hit>();
        var rng=new Random(112);
        double[] frames={double.NaN,double.NegativeInfinity,double.PositiveInfinity,12.499,12.5,13};
        int batches=0, rows=0, wrongReads=0, badIndexes=0;
        object previousIndex=null;
        void CountReads(int expected=1)
        {
            if(reads!=expected) wrongReads++;
            reads=0;
        }
        void Compare<T>(Fence<T> filter,T[] input,Func<T,bool> allow)
        {
            var expected=input.Where(allow).ToArray();
            IReadOnlyList<T> result=input;
            reads=0;
            filter(ref result);
            CountReads();
            Check(result.SequenceEqual(expected) && ReferenceEquals(input,result)==(input.Length==expected.Length),
                $"batch {batches}: {typeof(T).Name} order, content or original list changed");
        }
        // Keep the 2fa06ad9 ordered-walk rule independent of the product index.
        foreach(int size in new[]{0,1,7,29,200,2000})
        for(int version=0;version<8;version++)
        {
            long epoch=1+version/4, revision=1+version/2%2;
            var entries=Enumerable.Range(1,size).Select(i=>new Entry(2*i-1,(i+version)%3==0))
                .OrderBy(_=>rng.Next()).ToArray();
            world.Adopt(entries,epoch,revision);
            old?.Adopt(entries,epoch,revision);
            var manifest=Get(world.Join,"Manifest");
            var index=(IDictionary)Get(manifest,"byId");
            if(index==null || index.Count!=size || ReferenceEquals(index,previousIndex)) badIndexes++;
            else foreach(var birth in (IList)Get(manifest,"Entries"))
                Check(ReferenceEquals(index[Get(birth,"Id")],birth),"index points outside the current manifest");
            previousIndex=index;
            bool Allows(int generation,int id,double? time=null)
            {
                if(generation!=3 || id<=0)return false;
                foreach(var e in entries)
                    if(e.Id==id)return !e.Dead && (!time.HasValue || double.IsFinite(time.Value) && time.Value>=12.5);
                return id>2*size && (!time.HasValue || double.IsFinite(time.Value) && time.Value>=12.5);
            }
            var input=new List<NetNode.MobMoveSnapshot>();
            foreach(int id in new[]{-1,0,1,1,2*size-1,2*size,2*size+1,int.MaxValue})
                foreach(double frame in frames) input.Add(new(id,input.Count,0,1,"",3,frame));
            for(int i=0;i<96;i++)
                input.Add(new(rng.Next(-1,2*size+4),input.Count,0,1,"",i%7==0?4:3,frames[rng.Next(frames.Length)]));
            var timed=input.Where(x=>Allows(x.Generation,x.Index,x.Time)).Select(x=>x.X);
            if(old!=null)Check(old.MoveOrder(input).SequenceEqual(timed),"baseline move oracle");
            Compare(moves,input.ToArray(),x=>Allows(x.Generation,x.Index,x.Time));
            Compare(states,input.Select(x=>new NetNode.MobStateSnapshot(x.Index,x.X,0,1,1,1,"","Zombie",generation:x.Generation,time:x.Time)).ToArray(),
                x=>Allows(x.Generation,x.Index,x.Time));
            Compare(attacks,input.Select(x=>new NetNode.MobAttack(x.Index,"",false,null,x.X,0,1,generation:x.Generation)).ToArray(),
                x=>Allows(x.Generation,x.Index));
            Compare(deaths,input.Select(x=>new NetNode.MobDie(1,x.Index,x.X,0,x.Generation,"Zombie")).ToArray(),
                x=>Allows(x.Generation,x.MobIndex));
            var list=input.Select(x=>new NetNode.MobRegistryEntry(x.Index,x.Generation,"Zombie",x.X,0)).ToList();
            var expected=list.Where(x=>Allows(x.Generation,x.NetId)).ToArray();
            registry(list); CountReads();
            Check(list.SequenceEqual(expected),"registry order");
            foreach(var x in input)
            {
                Mob result=null;
                Check(hit(new NetNode.MobHit(1,x.Index,1,0,0,"Zombie",x.Generation),ref result)==Allows(x.Generation,x.Index),"single hit");
                CountReads();
            }
            Check(ReferenceEquals(index,Get(manifest,"byId")),"rebuilt index during lookup");
            batches++; rows+=input.Count;
        }
        Console.WriteLine($"PASS ordered reference worlds={batches} rows/path={rows} paths=6 builtBaseline={old!=null}");

        // Check payload rejection in ValidateManifest. World handles header resets and retries.
        Entry[] valid={new(1,true,'T'),new(2,true),new(4)};
        foreach(var w in old==null?new[]{world}:new[]{world,old})
        {
            w.Adopt(valid,2,7);
            void Invalid(Action adopt,string reason)
            {
                try { adopt(); throw new Exception("accepted "+reason); }
                catch(TargetInvocationException ex) when(ex.InnerException is InvalidOperationException err && err.Message==reason) {}
            }
            Invalid(()=>w.Adopt(valid,2,7,stale:true),"Invalid mob snapshot identity");
            Invalid(()=>w.Adopt(new[]{new Entry(1),new Entry(1,true)},2,7),"Invalid mob snapshot entry");
            Invalid(()=>w.Adopt(valid,2,7,duplicateBirth:true),"Invalid mob snapshot entry");
        }
        NetNode.MobDie Die(int id,char mark='T',int gen=3,int user=1,string type="Zombie")=>new(user,id,0,0,gen,type,mark);
        var packet=new[]{Die(1),Die(1),Die(1,'W'),Die(1,gen:2),Die(1,user:2),Die(1,type:"Other"),
            Die(2,'V'),Die(2,'C'),Die(2,'W'),Die(2,'?'),Die(3),Die(4),Die(7)};
        Compare(deaths,packet,d=>d.MobIndex==4 || d.MobIndex==7);
        Check(rewards.SequenceEqual(new[]{(1,'T'),(1,'T'),(2,'V'),(2,'C'),(2,'W')}),"reward order, marker, sender, type");
        rewards.Clear();
        void Retry(bool bypass)
        {
            IReadOnlyList<NetNode.MobDie> retry=packet;
            deaths(ref retry);
            Check(ReferenceEquals(retry,packet)==bypass && retry.Count==(bypass?packet.Length:2),"retry fence");
            Check(rewards.Count==(bypass?0:5),"retry receipts"); rewards.Clear();
        }
        Set(world.Join,"ManifestApplied",false); Retry(true); Set(world.Join,"ManifestApplied",true);
        Set(world.Join,"LocalBuild",1); Retry(true); Set(world.Join,"LocalBuild",0);
        Set(world.Join,"LocalPointer",(IntPtr)8); Retry(true); Set(world.Join,"LocalPointer",(IntPtr)7);
        Set(Get(world.Join,"Request"),"Sequence",1); Retry(true); Set(Get(world.Join,"Request"),"Sequence",0);
        Set(world.Fix,"SnapshotApplyDepth",1); Retry(true); Set(world.Fix,"SnapshotApplyDepth",0);
        Set(world.Net,"_role",NetRole.Host); Retry(true); Set(world.Net,"_role",NetRole.Client);
        ModEntry._net=null; Retry(true); ModEntry._net=(NetNode)world.Net;
        Retry(false);
        Set(world.Join,"ActivationOnly",false); Retry(false); Set(world.Join,"ActivationOnly",true);
        reads=0;
        IReadOnlyList<NetNode.MobDie> empty=Array.Empty<NetNode.MobDie>();
        deaths(ref empty); registry(new());
        CountReads(0);
        Console.WriteLine("PASS stale epoch, duplicates, replacements, bypass, retries, story receipts");
        Check(wrongReads==0 && badIndexes==0,$"wrong activation count in {wrongReads} batches, invalid indexes={badIndexes}");
    }
    public static void Run(string baseline)
    {
        Stub(typeof(HaxeProxyBase).GetProperty("HashlinkPointer").GetMethod,nameof(ReadPointer));
        Stub(typeof(Game).GetProperty("Class").GetMethod,nameof(ReadClass));
        Stub(typeof(_Game).GetProperty("ME").GetMethod,nameof(ReadGame));
        Stub(typeof(Game).GetProperty("hero").GetMethod,nameof(ReadHero));
        Stub(typeof(dc.Entity).GetProperty("_level").GetMethod,nameof(ReadLevel));
        Stub(typeof(MS).GetMethod("ReceiveStoryReward",Any),nameof(Reward));
        var world=new World(typeof(CoopSyncFixes).Assembly);
        var old=string.IsNullOrEmpty(baseline)?null:new World(Assembly.LoadFile(baseline));
        int failures=0;
        foreach(int size in new[]{200,2000})
        {
            var after=world.Batch(size);
            var before=old?.Batch(size);
            for(int i=0;i<1500;i++) { before?.Invoke(); after(); }
            for(int round=0;round<5;round++)
            {
                if(before!=null) Measure("before",size,before);
                failures+=Measure("candidate",size,after);
            }
            // Charge the index to validation separately, once per received manifest.
            if(old!=null) Measure("before",size,old.Validation(),true);
            Measure("candidate",size,world.Validation(),true);
        }
        Equivalent(world,old);
        Check(failures==0,"expected one activation read per non-empty batch");
        Console.WriteLine("PASS snapshot fence index");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -References ($refs + $assembly.Location + $proxy) -Sources $source
    $baseline = if ($BeforeBuild) { (Resolve-Path -LiteralPath "$BeforeBuild/mod/TwinCells/TwinCells.dll").Path }
    if ($baseline) { "Before $((Get-FileHash -LiteralPath $baseline).Hash)" }
    "Candidate $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    $fixture.GetType('SnapshotFenceIndex',$true)::Run($baseline)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
} finally {
    if ($work.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\','/') -and
        $work.Name -like 'tc-fence-*' -and !($work.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
