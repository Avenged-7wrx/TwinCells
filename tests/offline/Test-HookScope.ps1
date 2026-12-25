# Run in a fresh process. Stop at HaxeProxyHelper, before any HashLink or game code.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$dir = [IO.Directory]::CreateTempSubdirectory('tc-hook-scope-').FullName
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
$env:DCCM_OverridePath_CORE_ROOT = "$dir/coremod"
$env:COOP_FRAME_TINT_DISABLE = $env:COOP_SYNC_DISABLE_COLORS = $null
$refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','HashlinkNET.Bytecode') {
    $path = (Resolve-Path "$RefDir/$name.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path "$Build/mod/TwinCells/TwinCells.dll").Path
$null = [Reflection.Assembly]::LoadFrom($dll)
Write-Output "HookScope DLL SHA256=$((Get-FileHash $dll).Hash)"
# DCCM's entry stub keeps a return address for each call, and only its own clean-up takes it off again. A native redirect on an entry that
# is in use skips the clean-up: after a few hundred calls the list has overwritten the heap, and the next GC ends the game.
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path "$RefDir/Mono.Cecil.dll").Path)
$module = [Mono.Cecil.ModuleDefinition]::ReadModule($dll)
try {
    $redirects = foreach ($type in $module.GetTypes()) { foreach ($method in $type.Methods) { if ($method.HasBody) {
        foreach ($call in $method.Body.Instructions) { if ($call.Operand -is [Mono.Cecil.MethodReference] -and $call.Operand.Name -ceq 'set_RedirectTarget') { $method.FullName } } } } }
} finally { $module.Dispose() }
if ($redirects) { throw "HookScope: the mod redirects a native entry: $($redirects -join '; ')" }
Write-Output 'PASS no code of the mod redirects a native entry'
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$dir/GameProxy.dll"
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using TwinCells.Platform;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static class HookScope
{
    // Function indices from the pinned proxy. Record requests, including redundant changes.
    const int Pre=1112, Fixed=1130, Post=1088, Cine=1210, Draw=1925;
    static readonly Type Sync = typeof(CoopSyncFixes);
    static readonly Harmony H = new("TwinCells.Offline.HookScope");
    static readonly Dictionary<int,Delegate> Active = new();
    static readonly List<int> Changes = new();
    static readonly List<string> Calls = new();
    static readonly int Owner = Environment.CurrentManagedThreadId;
    static bool frame = true, wrongThread, duplicate, prepared, unguarded;
    static int failAdd, failOnce, failRemove, pass, fail;
    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static object? Get(Type t, string name) => AccessTools.Field(t,name).GetValue(null);
    static void Set(Type t, string name, object value) => AccessTools.Field(t,name).SetValue(null,value);
    static object? Invoke(Type t, string name, params object?[] args) => AccessTools.Method(t,name).Invoke(null,args);
    static void Stub(MethodBase method, string prefix) => H.Patch(method, new HarmonyMethod(typeof(HookScope),prefix));
    static string[] Body(Type t,string name) => PatchProcessor.GetOriginalInstructions(AccessTools.Method(t,name))
        .Select(i=>i.operand).OfType<MethodBase>().Select(m=>m.Name).ToArray();
    static void Check(bool ok,string label)
    {
        if(ok) pass++; else fail++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + label);
    }
    static bool Present(ModuleId __0, ref bool __result)
    {
        __result = __0 == ModuleId.SyncFixes || (__0 == ModuleId.Frame && frame);
        return false;
    }
    static bool Skip() => false;
    // Each subscription during play asks for the locks around DCCM's handler list first.
    static void Prepared() => prepared = true;
    static bool resetFault;
    static void CheckReset()
    {
        if(resetFault) throw new Exception("injected stale registry failure");
    }
    static bool SyncMob(ref bool __result) { __result=true; return false; }
    static bool Record(MethodBase __originalMethod) { Calls.Add(__originalMethod.Name); return false; }
    static bool Add(int __0, Delegate __1)
    {
        wrongThread |= Owner != Environment.CurrentManagedThreadId;
        if (__0 is Pre or Fixed or Post or Cine or Draw)
        {
            Changes.Add(__0);
            unguarded |= !prepared;
            prepared = false;
            duplicate |= !Active.TryAdd(__0,__1);
            if(failOnce==__0) { failOnce=0; throw new Exception("injected first install failure"); }
            if(failAdd==__0) throw new Exception("injected after subscription");
        }
        return false;
    }
    static bool Remove(int __0, Delegate __1)
    {
        wrongThread |= Owner != Environment.CurrentManagedThreadId;
        Changes.Add(-__0);
        if(failRemove==__0) throw new Exception("injected before removal");
        if(Active.TryGetValue(__0,out var prior) && prior.Equals(__1)) Active.Remove(__0);
        return false;
    }
    static bool Table(params int[] ids) => Active.Keys.Order().SequenceEqual(ids.Order());
    static bool Delta(params int[] ids) => Changes.Order().SequenceEqual(ids.Order());
    static NetNode Peer(bool host)
    {
        var node = Blank<NetNode>();
        AccessTools.Field(typeof(NetNode),"_role").SetValue(node,host ? NetRole.Host : NetRole.Client);
        AccessTools.Field(typeof(NetNode),"_cts").SetValue(node,new CancellationTokenSource());
        AccessTools.Field(typeof(NetNode),"_useSteamTransport").SetValue(node,true);
        return node;
    }
    static void Publish(NetNode? node) =>
        AccessTools.Field(typeof(LobbySession),"<NetRef>k__BackingField").SetValue(null,node);

    sealed class Boundary : Exception {}
    static readonly Action<dc.Hook_Boot.orig_update,dc.Boot,double> Boot =
        AccessTools.Method(typeof(ModEntry),"hook_boot_update")
            .CreateDelegate<Action<dc.Hook_Boot.orig_update,dc.Boot,double>>(Blank<ModEntry>());
    static void Tick()
    {
        Changes.Clear();
        try { Boot((_,_)=>throw new Boundary(),null!,0.016); }
        catch(Boundary) { return; }
        throw new Exception("Boot did not propagate the native original");
    }
    static void Step(NetNode? node, string label, int[] expected, params int[] delta)
    {
        Publish(node);
        Tick();
        Check(Table(expected) && Delta(delta),label+" changes="+string.Join(",",Changes));
    }
    static void Dense(string role, int expected, string work)
    {
        int dispatched=0;
        var mob=Blank<dc.en.Mob>();
        var pattern=work.Split(',');
        bool ordered=true;
        for(int i=0;i<96;i++)
        {
            Calls.Clear();
            if(Active.TryGetValue(Pre,out var pre))
            {
                dispatched++;
                ((dc.en.Hook_Mob.hook_preUpdate)pre)(_=>Calls.Add("pre"),mob);
            }
            else Calls.Add("pre");
            if(Active.TryGetValue(Fixed,out var step))
            {
                dispatched++;
                ((dc.en.Hook_Mob.hook_fixedUpdate)step)(_=>Calls.Add("fixed"),mob);
            }
            else Calls.Add("fixed");
            if(Active.TryGetValue(Post,out var post))
            {
                dispatched++;
                ((dc.en.Hook_Mob.hook_postUpdate)post)(_=>Calls.Add("post"),mob);
            }
            else Calls.Add("post");
            ordered &= Calls.SequenceEqual(pattern);
        }
        Check(dispatched==expected*96 && ordered,
            role+" 96 enemies x 1 pre, fixed, post. Baseline 288, observed "+dispatched+"; last "+string.Join(",",Calls));
    }
    static void Mobs()
    {
        var init=Body(typeof(MS),"OnAdvancedModuleInitializing");
        var mobAccessors=PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(MS),"OnAdvancedModuleInitializing"))
            .Select(i=>i.operand).OfType<MethodBase>().Where(m=>m.DeclaringType==typeof(dc.en.Hook_Mob)).Select(m=>m.Name);
        Check(!mobAccessors.Intersect(new[]{"add_preUpdate","add_fixedUpdate","add_postUpdate"}).Any() &&
            init.Contains("Start") && init.Contains("add_onDispose"),"startup leaves Mob ticks parked and retains Level.onDispose");
        var boot=Body(typeof(ModEntry),"hook_boot_update");
        int boundary=Array.IndexOf(boot,"Reconcile");
        Check(boundary>=0 && boundary<Array.IndexOf(boot,"Invoke") &&
            Body(typeof(ModEntry),"OnFrameUpdate")[0]=="Frame","reconcile before Boot original, ModuleHost.Frame still first");
        var routes=typeof(MS).GetNestedType("MobUpdateRoutes",BindingFlags.NonPublic);
        Stub(AccessTools.Method(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.EarlyMoveConsume),"ConsumeEarlyHostMobMoves"),nameof(Skip));
        Stub(AccessTools.Method(typeof(MS),"IsSyncMob"),nameof(SyncMob));
        foreach(string name in new[]{"EnsureMobTracked","UpdateClientMobAiAuthority","TryMaintainHostBossSurvivorTarget",
            "TryApplyHostClientVisibilityInterest","TryAssignHostAttackTarget","ApplyInterpolatedState",
            "ObserveHostMobForDirtyQueue","TryRunPendingCulledMobDeath","ObserveClientMobForDirtyQueue",
            "ApplyClientAnimationStateBeforeUpdate","IsClientNetworkAttackActive"})
            Stub(AccessTools.Method(typeof(MS),name),nameof(Record));
        var host=Peer(true);
        var guest=Peer(false);
        var owner=Blank<MS>();
        if(routes==null)
        {
            // RED against 6321b251. Replay only the three unconditional subscriptions
            // found in the startup IL, without invoking unrelated game initializers.
            foreach(var (name,method) in new[]{("preUpdate","Hook_Mob_preUpdate"),("fixedUpdate","Hook_Mob_fixedupdate"),("postUpdate","Hook_Mob_postUpdate")})
            {
                if(!mobAccessors.Contains("add_"+name)) continue;
                var ev=typeof(dc.en.Hook_Mob).GetEvent(name)!;
                ev.AddEventHandler(null,AccessTools.Method(typeof(MS),method).CreateDelegate(ev.EventHandlerType!,owner));
            }
        }
        else Invoke(routes,"Start",owner);
        Step(null,"solo",[]);
        Dense("solo",0,"pre,fixed,post");
        Step(host,"host",[Pre,Post],Pre,Post);
        Dense("host",2,"EnsureMobTracked,TryMaintainHostBossSurvivorTarget,TryApplyHostClientVisibilityInterest,pre,TryAssignHostAttackTarget,fixed,post,ObserveHostMobForDirtyQueue");
        Step(host,"same host",[Pre,Post]);
        Publish(guest);
        Changes.Clear();
        Task.Run(()=>{ if(routes!=null) Invoke(routes,"Reconcile"); }).GetAwaiter().GetResult();
        Check(Table(Pre,Post) && Delta(),"worker cannot switch roles");
        Step(guest,"host to guest",[Pre,Fixed,Post],Fixed);
        Dense("guest",3,"EnsureMobTracked,UpdateClientMobAiAuthority,pre,fixed,ApplyInterpolatedState,post,TryRunPendingCulledMobDeath,ObserveClientMobForDirtyQueue,ApplyClientAnimationStateBeforeUpdate,IsClientNetworkAttackActive");
        if(routes==null) { Active.Clear(); Publish(null); return; }
        MS.ClearTrackingForLevelChange();
        Step(guest,"level change",[Pre,Fixed,Post]);
        Step(Peer(false),"live guest replacement",[Pre,Fixed,Post]);
        Step(host,"return to host",[Pre,Post],-Fixed);
        ((CancellationTokenSource)AccessTools.Field(typeof(NetNode),"_cts").GetValue(host)!).Cancel();
        Set(typeof(MS),"currentLevel",Blank<dc.pr.Level>());
        Stub(AccessTools.Method(typeof(MS),"ResetMobTrackingLocked"),nameof(CheckReset));
        resetFault=true;
        Step(host,"failed cleanup cannot skip Boot on dead net",[],-Pre,-Post);
        resetFault=false;
        Step(host,"repair on next Boot",[]);
        Check(Get(typeof(MS),"currentLevel")==null,"solo cleanup without mob preUpdate");
        failAdd=Fixed;
        Publish(guest);
        Tick();
        Check(Table(Pre,Post) && Changes.Contains(-Fixed),"partial guest install compensated");
        failAdd=0;
        Step(guest,"failed guest install retried",[Pre,Fixed,Post],Fixed);
        failRemove=Pre;
        Publish(null);
        Tick();
        Check(Table(Pre),"failed unpark cleanup isolated");
        failRemove=0;
        Step(null,"retry removal",[],-Pre);
        failOnce=Fixed;
        Step(guest,"reconnect with one transient install error",[Pre,Fixed,Post],Pre,Fixed,-Fixed,Fixed,Post);
        Step(null,"disconnect",[],-Pre,-Fixed,-Post);
    }

    static void Cinematics()
    {
        HookHub.Begin(ModuleId.SyncFixes);
        Invoke(Sync,"InitializeCineVisualManagers",H);
        HookHub.Commit(ModuleId.SyncFixes);
        Changes.Clear();
        Check(Table() && !Body(Sync,"InitializeCineVisualManagers").Contains("AddEvent"),"no idle _update");
        if(AccessTools.Method(Sync,"SetCineVisualRoute")==null) return;
        Check((bool)Invoke(Sync,"CineVisualThread",true)!,"adopt presentation thread");
        var admit=Body(Sync,"GetCineVisualManager");
        int enable=Array.IndexOf(admit,"SetCineVisualRoute");
        Check(enable>=0 && enable<Array.IndexOf(admit,"Add") && enable<Array.IndexOf(admit,"set__animManager")
            && !Body(Sync,"CineVisualShouldUpdate").Contains("SetCineVisualRoute"),"install before publishing, no mutation in update");
        bool Route(bool on) => (bool)Invoke(Sync,"SetCineVisualRoute",on)!;
        var leases=(IDictionary)Get(Sync,"CineVisualBySprite")!;
        var leaseType=leases.GetType().GetGenericArguments()[1];
        object Lease(int key)
        {
            var lease=RuntimeHelpers.GetUninitializedObject(leaseType);
            AccessTools.Field(leaseType,"SpritePtr").SetValue(lease,(IntPtr)key);
            leases.Add((IntPtr)key,lease);
            return lease;
        }
        void Frame() => Invoke(Sync,"__tcCounter_CineVisualBeforeOriginal_1");
        failAdd=Cine;
        Check(!Route(true) && Table(),"failed cinematic subscription never admits an unguarded manager");
        failAdd=0;
        Changes.Clear();
        failOnce=Cine;
        Check(Route(true) && Table(Cine) && Changes.SequenceEqual(new[]{Cine,-Cine,Cine}),
            "retry before first one-shot cinematic attack");
        var body=Lease(1);
        Changes.Clear();
        Check(Route(true) && Table(Cine) && Delta(),"head shares body guard");
        var head=Lease(2);
        int forwarded=0;
        ((dc.libs.heaps.slib.Hook_AnimManager.hook__update)Active[Cine])((_,_)=>forwarded++,null!,1);
        Check(forwarded==1,"ordinary animation forwarded once");
        Invoke(Sync,"CineVisualRetire",body,"level");
        Check(Table(Cine) && Delta(),"one remaining lease keeps route");
        Invoke(Sync,"CineVisualRetire",head,"render-scope-ended");
        Task.Run(Frame).GetAwaiter().GetResult();
        Check(Table(Cine) && Delta(),"no unsafe removal in render or worker");
        failRemove=Cine;
        Frame();
        Check(Table(Cine),"removal fault retained for retry");
        failRemove=0;
        Changes.Clear();
        Frame();
        Frame();
        Check(Table() && Delta(-Cine),"first safe boundary retires final lease once");
        int baseline=HookHub.InstallLines().Count;
        for(int i=0;i<8;i++)
        {
            if(!Route(true)) throw new Exception("repeat guard failed");
            Frame();
        }
        Check(Table() && HookHub.InstallLines().Count==baseline && Changes.Skip(1).SequenceEqual(
            Enumerable.Repeat(new[]{Cine,-Cine},8).SelectMany(a=>a)),"re-entry after reconnect, journal bounded");

        // A live lease must survive ordinary role reconciliation. End the native boundary
        // through the real frame prefix, replacing only the two HashLink scope queries.
        Stub(AccessTools.Method(Sync,"CineVisualScope"),nameof(Skip));
        Stub(AccessTools.Method(Sync,"CineVisualSameNativeBoundary"),nameof(Skip));
        Step(Peer(true),"host outside cine",[Pre,Post],Pre,Post);
        Changes.Clear();
        Check(Route(true) && Table(Pre,Post,Cine) && Delta(Cine),"host in cine");
        Lease(3);
        Step(Peer(false),"guest in cine",[Pre,Fixed,Post,Cine],Fixed);
        Changes.Clear();
        Frame();
        Check(Table(Pre,Fixed,Post) && Delta(-Cine) && leases.Count==0,"scope exit retains guest routes");
        Step(null,"solo after scene",[],-Pre,-Fixed,-Post);
    }
    static void Tint()
    {
        HookHub.Begin(ModuleId.Frame);
        PlayerTint.Install();
        HookHub.Commit(ModuleId.Frame);
        Changes.Clear();
        Invoke(Sync,"InitializePlayerColors");
        Check(Get(Sync,"BodyDrawHook")!=null && Table() && Delta(),"waiting render owns tint without opening draw");
        Invoke(typeof(PlayerTint),"TryTakeOver");
        Check(PlayerTint.Current==PlayerTint.Mode.TakenOver && Delta() && Table(),"take over on first render without remove");
        if(AccessTools.Field(Sync,"BodyDrawHookInstalled")==null) return;
        failAdd=Draw;
        Invoke(typeof(PlayerTint),"GiveBack",new Exception("simulated failure"));
        failAdd=0;
        Changes.Clear();
        Invoke(typeof(PlayerTint),"BeforeRender");
        Invoke(typeof(PlayerTint),"AfterRender");
        Check(Table(Draw) && Delta(Draw) && PlayerTint.Current==PlayerTint.Mode.Failed &&
            (bool)Get(Sync,"BodyDrawHookInstalled")!,"give-back survives failed add and retries");
        foreach(bool present in new[]{false,true})
        {
            var ev=typeof(dc.libs.heaps.slib.Hook_HSprite).GetEvent("draw")!;
            HookHub.Remove(ModuleId.Frame,ev,Active[Draw]);
            Set(Sync,"BodyDrawHookInstalled",false);
            Set(typeof(PlayerTint),"State",present ? PlayerTint.Mode.Disabled : PlayerTint.Mode.Waiting);
            frame=present;
            Changes.Clear();
            failOnce=Draw;
            Invoke(Sync,"InitializePlayerColors");
            Check(Table(Draw) && Changes.SequenceEqual(new[]{Draw,-Draw,Draw}) && (bool)Get(Sync,"BodyDrawHookInstalled")!,
                present ? "disabled tint keeps owner" : "missing Frame keeps owner");
        }
    }
    public static void Run()
    {
        var helper=Assembly.Load("HaxeProxy").GetType("HaxeProxy.Runtime.Internals.HaxeProxyHelper",true)!;
        Stub(AccessTools.Method(helper,"AddHook"),nameof(Add));
        Stub(AccessTools.Method(helper,"RemoveHook"),nameof(Remove));
        Stub(AccessTools.Method(typeof(ModuleHost),"Present"),nameof(Present));
        H.Patch(AccessTools.Method(typeof(NativeHookRoutes),"Prepare"),postfix:new HarmonyMethod(typeof(HookScope),nameof(Prepared)));
        // Avoid patching gameplay methods during cinematic setup. Native event accessors and journals are real.
        Stub(AccessTools.Method(typeof(HookHub),"Patch"),nameof(Skip));
        Mobs();
        Cinematics();
        Active.Clear();
        Tint();
        var manager=Assembly.Load("ModCore").GetType("ModCore.Hooks.HashlinkHookManager",true)!;
        Check(new[]{"AddHook","AddProcessor","RemoveHook"}.All(name=>{
            var info=Harmony.GetPatchInfo(AccessTools.Method(manager,name));
            return info!=null && info.Prefixes.Count(p=>p.PatchMethod.DeclaringType==typeof(NativeHookRoutes))==1 &&
                info.Finalizers.Count(p=>p.PatchMethod.DeclaringType==typeof(NativeHookRoutes))==1 &&
                info.Postfixes.All(p=>p.PatchMethod.DeclaringType!=typeof(NativeHookRoutes));
        }),"DCCM mutation guards installed exactly once with Pad absent, and nothing but the locks");
        Check(!wrongThread && !duplicate && !unguarded,
            "game thread, locks before every subscription, no double subscriptions");
        Console.WriteLine($"HookScope total={pass+fail} pass={pass} fail={fail}");
        if(fail!=0) throw new Exception("HookScope regression");
    }
}
'@ | Set-Content "$dir/HookScope.cs" -Encoding utf8NoBOM
$fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$dir/HookScope.cs" -References ($refs + "$dir/GameProxy.dll" + $dll) -AsPartsFixture
try { $fixture.GetType('HookScope',$true)::Run() } catch { throw $_.Exception.ToString() }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $folder = Get-Item -LiteralPath $dir
    if ($folder.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$folder.Name.StartsWith('tc-hook-scope-') -or $folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected scratch $dir"
    }
    Remove-Item -LiteralPath $folder.FullName -Recurse -Force
}
