# M1 B2b (TwinCells G9 suite rules.Diag): derived from Alpha2 verification files
# (48225911EC53E039B4792D5C9670C8238F79A024C9D319CF26B5D066FFDC67BD). Kept unchanged: its lines :8-10, :12-13, :15-17,
# :34-35 (suite 1, CoopDiagChecks on the pure rules). Removed: the -GameRoot parameter and its check (:7, :11; the audit
# host copy is never read in M1), suite 2 CoopDiagPinChecks (:19-25; deleted with the pin table, G-PATCH and G6 replace
# it) and suite 8 OptGuardChecks (:27-32; a bound suite on TwinCells.dll in batch B11). Prints "CoopDiagChecks: PASS n/n"
# and "ALL PASS". The original header :1-5 follows (its :6 named the audit host input and is dropped).
# G9 driver of the CoopDiag pack row (Alpha2 integration fragment, 2026-11-12; snapshot root tests\suite-files\CoopDiag).
# Derived from alpha2-diag\Test-Managed.ps1 (AE076EBF6522A9790B583DE0485DBA35029C880369AFF5A5072033DAA4906E3B): its suites
# 1 CoopDiagChecks (pure rules), 2 CoopDiagPinChecks (every IL/field/file pin of CoopDiagPinTable re-read from the pinned
# files, with mutants) and 8 OptGuardChecks (no patch target in CoopOpt's foreign-patch guards). Those lines are copied
# unchanged (Test-Managed.ps1 :23-36, :50, :74-78, :81-82); suites 3-7 are not run here (tests\suites.json notRun reasons).
param([Parameter(Mandatory)][string]$ModDir,[Parameter(Mandatory)][string]$RefDir,[switch]$Benchmark)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-PackSuite.ps1 must run under pwsh 7'}
$here=$PSScriptRoot
$failures=0
function Report([string]$Suite,[int]$Total,$Failed){if(@($Failed).Count){Write-Host ("{0}: FAIL {1}/{2} failed: {3}" -f $Suite,@($Failed).Count,$Total,(@($Failed) -join ', '));$script:failures++}else{Write-Host ("{0}: PASS {1}/{1}" -f $Suite,$Total)}}

# 1. Rules.
$a=Add-Type -Path @((Join-Path $here 'source\CoopDiagRules.cs'),(Join-Path $here 'checks\CoopDiagChecks.cs')) -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1
$t=0;$f=[CoopDiagChecks]::Run([ref]$t);if($t -lt 60){Write-Host "CoopDiagChecks: FAIL only $t checks ran";$failures++}else{Report 'CoopDiagChecks' $t $f}
if($failures){throw "$failures managed check suite(s) failed"}
# B02. Bind the real player DLL. Deterministic output for G9, optional numbers for a standalone run.
foreach($name in '0Harmony','Serilog','Steamworks.NET','Newtonsoft.Json','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil','ModCore.Common','ModCore','HaxeProxy','HashlinkSharp','GameProxy'){
    $null=[Reflection.Assembly]::LoadFrom((Join-Path $RefDir "$name.dll"))
}
$tc=[Reflection.Assembly]::LoadFrom((Join-Path $ModDir 'TwinCells.dll'))
$flags=[Reflection.BindingFlags]'Static,Public,NonPublic'
$watch=$tc.GetType('DeadCellsMultiplayerMod.Tools.RuntimeHitchWatch',$true)
$hooks=$tc.GetType('CoopDiagHooks',$true)
$timers=$tc.GetType('CoopDiagTimers',$true)
$chain=$tc.GetType('ChainCache',$true)
$perf=$tc.GetType('TwinCells.Diagnostics.PerfCounters',$true)
$checks=$t
$failedChecks=[Collections.Generic.List[string]]::new()
function Confirm-Measurement([bool]$ok,[string]$what){
    if(!$ok){$failedChecks.Add($what)}
    $script:checks++
}
# Like G10 EntryCalls, inspect method operands in the built DLL without running game callbacks.
function Get-MethodCalls($type,[string]$pattern){
    $method=$type.Methods | Where-Object Name -CLike $pattern
    $method.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] }
}
$module=[Mono.Cecil.ModuleDefinition]::ReadModule($tc.Location)
try{
    $entry=$module.GetType('DeadCellsMultiplayerMod.ModEntry')
    $onFrame=@(Get-MethodCalls $entry 'OnFrameUpdate')
    $onHero=@(Get-MethodCalls $entry '*.OnHeroUpdate')
    Confirm-Measurement ($onFrame[0].Operand.DeclaringType.FullName -ceq 'TwinCells.Platform.ModuleHost' -and
        $onFrame[0].Operand.Name -ceq 'Frame') 'ModuleHost.Frame first in OnFrameUpdate (D-M1-02)'
    Confirm-Measurement ($onFrame[1].Operand.DeclaringType.FullName -ceq $watch.FullName -and
        $onFrame[1].Operand.Name -ceq 'MeasureFrame') 'MeasureFrame immediately after module forwarding'
    Confirm-Measurement ($onHero[0].Operand.DeclaringType.FullName -ceq $watch.FullName -and
        $onHero[0].Operand.Name -ceq 'MeasureHero') 'MeasureHero before hero early returns'

    $afterCalls=Get-MethodCalls ($module.GetType($hooks.FullName)) 'AfterFrame'
    $trackerCall=$afterCalls | Where-Object { $_.Operand.DeclaringType.FullName -ceq 'CoopDiagStallTracker' -and $_.Operand.Name -ceq 'Frame' }
    $aliveCall=$afterCalls | Where-Object { $_.Operand.DeclaringType.FullName -ceq 'NetNode' -and $_.Operand.Name -ceq 'get_IsAlive' }
    $watchCall=$afterCalls | Where-Object { $_.Operand.DeclaringType.FullName -ceq $watch.FullName -and $_.Operand.Name -ceq 'Frame' }
    $tickCall=$afterCalls | Where-Object { $_.Operand.DeclaringType.FullName -ceq $perf.FullName -and $_.Operand.Name -ceq 'Tick' }
    Confirm-Measurement ($trackerCall -and $aliveCall -and $watchCall -and $tickCall -and
        $trackerCall.Offset -lt $aliveCall.Offset -and $aliveCall.Offset -lt $watchCall.Offset -and
        $watchCall.Offset -lt $tickCall.Offset) 'AfterFrame Tracker.Frame -> IsAlive -> watch.Frame -> Tick'
    # Release IL merges the IsAlive and null paths into one local. The same bool must
    # be the watch's third argument and the condition for skipping Tick when offline.
    $online=$watchCall.Previous
    $guard=$tickCall.Previous.Previous
    Confirm-Measurement ($online.OpCode.Name -like 'ldloc*' -and $guard.OpCode.Name -like 'brfalse*' -and
        $guard.Operand.Offset -eq $tickCall.Next.Offset -and
        $guard.Previous.OpCode.Name -eq $online.OpCode.Name -and $guard.Previous.Operand -eq $online.Operand) 'AfterFrame Tick guarded by online'
    # B07. Inspect ordered calls on the built code, including the original D-M1-02 check above.
    function Confirm-Order($owner,$method,[string[]]$expected) {
        $names=@((Get-MethodCalls $owner $method) | ForEach-Object {$_.Operand.Name})
        $pos=0
        foreach($n in $names){if($pos -lt $expected.Count -and $n -ceq $expected[$pos]){$pos++}}
        Confirm-Measurement ($pos -eq $expected.Count) "$method -> $($expected -join ',')"
    }
    Confirm-Order $entry hook_boot_update @('BeginInputUpdate','Invoke')
    Confirm-Order $entry '*.OnHeroUpdate' @('MeasureHero','TryGetReadyLocalHero','SampleInput','ApplyDebugHeroRuntimeOptions')
    Confirm-Order $entry SampleInput @('get_controller','IsActionPressed','Consume')
    Confirm-Order $entry InputPresented @('get_Pending','get_isInForceRender','Start','get_visible','get_groupName','Present')
    Confirm-Order $entry Hook_AnimManager_play @('Invoke','IsAttackAnim','InputAnimation')
    Confirm-Order ($module.GetType('CoopDiagHooks')) AfterFrame @('CaptureModTime','Frame','Tick')
    Confirm-Order ($module.GetType('PlayerTint')) AfterPresent @('InputPresented')
    $adapter=($module.GetType('PlayerTint').Methods | Where-Object Name -eq Install).Body.Instructions
    $render=@($adapter | Where-Object {$_.OpCode.Name -eq 'ldstr'} | ForEach-Object Operand)
    Confirm-Measurement (($render -join '/') -cmatch 'BeforeRender/AfterPresent/AfterRender') 'dynamic render success stamp before tint finally'
    function Confirm-ProbeGuard($owner,$method,$stamp){
        $body=($owner.Methods | Where-Object Name -CLike $method).Body.Instructions
        $site=$body | Where-Object {$_.Operand.Name -ceq $stamp -or ($_.OpCode.Name -eq 'ldstr' -and $_.Operand -ceq $stamp)}
        $branch=$body | Where-Object {$_.OpCode.Name -like 'brfalse*' -and
            $_.Previous.Operand.Name -in 's_traceLevelLoads','get_TraceLevelLoads' -and
            $_.Offset -lt $site.Offset -and $_.Operand.Offset -gt $site.Offset}
        Confirm-Measurement ([bool]$branch) "probe-off bypasses $stamp at $method"
    }
    Confirm-ProbeGuard $entry hook_boot_update BeginInputUpdate
    Confirm-ProbeGuard $entry '*.OnHeroUpdate' SampleInput
    Confirm-ProbeGuard $entry Hook_AnimManager_play InputAnimation
    Confirm-ProbeGuard ($module.GetType('CoopDiagHooks')) AfterFrame CaptureModTime
    Confirm-ProbeGuard ($module.GetType('PlayerTint')) Install AfterPresent
    $emitSite=$adapter | Where-Object {$_.OpCode.Name -eq 'ldstr' -and $_.Operand -eq 'AfterPresent'}
    $outer=$adapter | Where-Object {$_.Operand.Name -eq 'Callvirt' -and $_.Offset -lt $emitSite.Offset} | Select-Object -Last 1
    $finally=$adapter | Where-Object {$_.Operand.Name -eq 'BeginFinallyBlock'} | Select-Object -First 1
    Confirm-Measurement ($outer -and $outer.Next.Next.Operand.Name -eq 'Emit' -and
        $emitSite.Next.Next.Next.Operand.Name -eq 'Emit' -and $emitSite.Next.Next.Next.Offset -lt $finally.Offset) 'emit orig.Invoke then QA present then finally'
    Confirm-Order $entry ProcessReviveHold @('TryConsumeOneFlask','SendPlayerReviveRequest','ResetReviveHold')
    Confirm-Order $entry ResetReviveHold @('SendRequest')
    Confirm-Order $entry EnterLocalFakeDeath @('AbortLocalDiveStateForFakeDeath','ResetAllDownedGameOverState','SendLocalDownedState')
    Confirm-Order $entry AbortLocalDiveStateForFakeDeath @('LocalDown','get_mainSkillsManager')
    Confirm-Order $entry SendLocalDownedState @('Converted','SendUp','SendPlayerDownState','Dispose')
    Confirm-Order $entry ConsumeReviveRequests @('Request','IsHomunculusNearCorpse','IsReviverPositionValidForLocalCorpse','Accept','ReviveLocalPlayer','Respawn','Dispose')
    Confirm-Order $entry ReviveLocalPlayer @('ResetAllDownedGameOverState','StopLocalDeadCine','RestoreLocalHeroPhysics','SnapHeroToDownedPosition','heal','SendLocalDownedState')
    Confirm-Order $entry MaintainPostRevivePositionLock @('GetTimestamp','LocalResume')
    Confirm-Order $entry ConsumeRemoteDownedStates @('RemoteUp','DisposeRemoteDownedCine','BeginRemoteReviveVisibilityRecovery','RemoteRespawn','RemoteDown')
    Confirm-Order $entry IsRemoteReviveVisibilityGraceActive @('Remove','RemoteResume')
    foreach($path in 'StartLocalDeadCine','EnsureRemoteDownedCine'){
        Confirm-Order $entry $path @('CineStart','.ctor','Dispose')
    }
    foreach($class in 'DeadBase','RemoteDownedCorpse'){
        Confirm-Order ($module.GetType("DeadCellsMultiplayerMod.$class")) onDispose @('Corpse','onDispose','DisposeCorpse','DisposeHomunculus','Dispose')
        Confirm-Order ($module.GetType("DeadCellsMultiplayerMod.$class")) DisposeCorpse @('RemoveBody')
    }
    Confirm-Order ($module.GetType('DeadCellsMultiplayerMod.RemoteDownedCorpse')) RemoveBody @('destroy','dispose','unregisterEntity')
    Confirm-Order ($module.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization')) RunHostPlayerCombatStateRepairIfPending @('Read','Start','Enter','TryRepairHostMobAfterPlayerCombatStateChange','Repair')
    Confirm-Order $entry Hook__LevelStruct_get @('PlayerLevelGraph','TryWaitApplyRemoteLevelSeed','ClaimedLevelPairReceiptTick')
    Confirm-Order $entry Hook_LevelGen_generateGraph @('PlayerLevelGraph','SendLevelGraph','get_TickCount64')
    Confirm-Order $entry hook_level_changed @('Invoke','GetCurrentLevelId','CompletePlayerLevel')
}finally{$module.Dispose()}
$frameMethod=$watch.GetMethod('Frame',$flags)
Confirm-Measurement ($null -ne $frameMethod) 'always-on gap watch missing'
$frame=$frameMethod.CreateDelegate([Func[long,long,bool,string]])
$session=$watch.GetMethod('Session',$flags).CreateDelegate([Func[object,string]])
$sample=$chain.GetMethod('SampleEnemy',$flags).CreateDelegate([Func[long,bool]])
$hz=[Diagnostics.Stopwatch]::Frequency
$threshold=[long][Math]::Ceiling($hz/40.0)
$now=2L*$hz
$env:COOP_PROBE=$null
$env:COOP_DIAG_DISABLE='1'
$hooks::Install()
$hooks.GetMethod('AfterFrame',$flags).Invoke($null,@($null))
Confirm-Measurement ($hooks::Disabled -and !$hooks::Ready -and !$hooks::Frames -and !$hooks::PatchedKeys.Count) 'disabled installs nothing'
$env:COOP_DIAG_DISABLE=$null
# No patch installation in the isolated process. Drive the same observation methods as the hooks.
Add-Type -ReferencedAssemblies "$RefDir/Serilog.dll" -TypeDefinition @"
using Serilog;
using Serilog.Core;
using Serilog.Events;
public sealed class FrameSink : ILogEventSink {
    public static string Last;
    public void Emit(LogEvent e) => Last = e.RenderMessage();
    public static void Start() => Log.Logger = new LoggerConfiguration().WriteTo.Sink(new FrameSink()).CreateLogger();
}
"@
[FrameSink]::Start()
$env:DOTNET_gcB02Fixture='value-must-never-appear'
$node=[object]::new()
Confirm-Measurement (!$session.Invoke($null)) 'idle session'
$info=$session.Invoke($node)
Confirm-Measurement ($info -cmatch '^\[CoopDiag\] GCINFO IsServerGC=[01] LatencyMode=\w+ DOTNET_gc=') 'GCINFO fields'
Confirm-Measurement ($info.Contains('DOTNET_gcB02Fixture') -and !$info.Contains('value-must-never-appear')) 'names only'
Confirm-Measurement (!$session.Invoke($node)) 'once on same session'
Confirm-Measurement ($session.Invoke([object]::new()) -like '*GCINFO*') 'new connection without an idle sample'
$null=$session.Invoke($null)
Confirm-Measurement ($session.Invoke($node) -like '*GCINFO*') 'rejoin'
Confirm-Measurement (!$sample.Invoke(61)) 'timing disabled'
$hooks.GetField('Published',$flags).SetValue($null,$true)
$snapshot=$tc.GetType('CoopDiagSnapshot',$true)
$snapshot::Role='host'
$timers::Enabled=$true
Confirm-Measurement ((@(1..183 | Where-Object {$sample.Invoke($_)}) -join ',') -ceq '61,122,183') 'one sample per 61 calls'
foreach($mobs in 64,96,128){
    $seen=[Collections.Generic.HashSet[int]]::new()
    for($i=1;$i -le 61*$mobs;$i++){
        if($sample.Invoke($i)){$null=$seen.Add(($i-1)%$mobs)}
    }
    Confirm-Measurement ($seen.Count -eq $mobs) "stable order samples every position among $mobs mobs"
}
$timers::SetGameThread([Environment]::CurrentManagedThreadId)
$timers::FrameCorePre()
$timers::FrameCoreFinal()
Confirm-Measurement ($null -eq $timers::TakeFlushWindow(5)) 'client still emits no FLUSH'
$timers::SlotPre(0,[ref]$now)
$timers::CreateFinal($now)
$timers::InitFinal($now)
$timers::GfxFinal($now)
$timers::SlotFinal($now)
Confirm-Measurement ($timers::Avatars -eq 1 -and ($timers::LastAvatarCounts[0,2,3] -join ',') -eq '1,1,1') 'avatar nested stamps'
Confirm-Measurement ([FrameSink]::Last -cmatch '^\[CoopDiag\] AVATAR #1 .* create=\d+\.\d+/1 .* init=\d+\.\d+/1 gfx=\d+\.\d+/1 .* jit=\d+\.\d+/\d+ gc=') 'AVATAR sub-stamps in emitted line'
$now=2L*$hz
Confirm-Measurement (!$frame.Invoke($now,0,$true)) 'first frame baseline'
Confirm-Measurement (!$frame.Invoke($now+1,1,$false)) 'solo frames excluded from FRAME'
Confirm-Measurement (!$frame.Invoke(($now+=$threshold-1),$threshold-1,$true)) 'below 25 ms'
$first=$now+$threshold
$now=$first
$tc.GetType('CoopDiagLog')::Info('measurement test')
$chain.GetField('HitCount',$flags).SetValue($null,7L)
foreach($method in 'MeasureFrame','MeasureHero'){
    $scope=$watch.GetMethod($method,$flags).Invoke($null,@())
    [Threading.Thread]::SpinWait(1000)
    $scope.Dispose()
}
$tc.GetType('TwinCells.Diagnostics.LastStep')::Enter('p2.select.enter')
$timers::FrameCorePre()
$timers::FrameCoreFinal()
$line=$frame.Invoke($now,$threshold,$true)
Confirm-Measurement ($line -cmatch '^\[CoopDiag\] HITCH role=\S+ gap=25\.00 ') 'inclusive threshold'
Confirm-Measurement ($line -cmatch ' gc=\d+/\d+/\d+ pause=\d+\.\d+ jit=\d+ hl=\d+ hooks=7 logs=1 ') 'runtime deltas'
Confirm-Measurement ($line -cmatch ' frameMs=\d+\.\d+ heroMs=\d+\.\d+ mobMs=\d+\.\d+ suppressed=0 worst=- .*last step ') 'time fields and breadcrumb'
Confirm-Measurement ($line -match ' frameMs=(?!0\.00 )\S+ heroMs=(?!0\.00 )\S+ .*last step p2.select.enter \(open\)') 'full callbacks and LastStep'
foreach($i in 1..5){
    $now+=$hz
    Confirm-Measurement ($frame.Invoke($now,$hz,$true) -cmatch ' hooks=0 logs=0 ') "admission $i and per-gap reset"
}
foreach($s in 6,58,59){
    $before=$now
    $now=$first+$s*$hz
    if($s -eq 58){
        $chain.GetField('HitCount',$flags).SetValue($null,18L)
        $tc.GetType('CoopDiagLog')::Info('worst gap marker')
        $durations=@{frameTicks=10;heroTicks=9;mobTicks=8}
        foreach($key in $durations.Keys){
            $watch.GetField($key,$flags).SetValue($null,[long]($hz/1000*$durations[$key]))
        }
    }
    Confirm-Measurement (!$frame.Invoke($now,$now-$before,$true)) "rolling cap $s"
}
$now=$first+60*$hz
$expiry=$frame.Invoke($now,$hz,$true)
Confirm-Measurement ($expiry -match ' hooks=0 logs=0 .* suppressed=3 ') 'first expiry with suppression'
Confirm-Measurement ($expiry -match ' worst=52000\.00:\d+/\d+/\d+:\d+\.\d\d:\d+:0:11:1:10\.00:9\.00:8\.00 ') 'worst suppressed interval with its own deltas'
Confirm-Measurement (!$frame.Invoke($now+$threshold,$threshold,$true)) 'no minute-boundary burst'
Confirm-Measurement ($frame.Invoke($now+$hz,$hz-$threshold,$true) -match ' suppressed=1 worst=25\.00:') 'independent expiry and worst reset'
$counters=$tc.GetType('DeadCellsMultiplayerMod.Tools.FrameCounters',$true)
# Match the delegate types actually installed in the cached chains. No game object is constructed.
foreach($kind in 'pre','fixed','post'){
    $type=[Type]::GetType("dc.en.Hook_Mob+hook_${kind}Update, GameProxy",$true)
    $arguments=[Linq.Expressions.ParameterExpression[]]@($type.GetMethod('Invoke').GetParameters() | ForEach-Object {
        [Linq.Expressions.Expression]::Parameter($_.ParameterType)
    })
    $handler=[Linq.Expressions.Expression]::Lambda($type,[Linq.Expressions.Expression]::Empty(),$arguments).Compile()
    $timer=$chain.GetMethod('EnemyTimer',$flags).Invoke($null,(,([Delegate[]]@($handler))))
    Confirm-Measurement ([object]::ReferenceEquals($timer,$counters.GetField($kind,($flags -bor [Reflection.BindingFlags]::IgnoreCase)).GetValue($null))) "Mob $kind handler"
    $timer.GetType().GetMethod('Observe',[Reflection.BindingFlags]'Instance,NonPublic').Invoke($timer,@(0.1))
}
foreach($method in 'MeasureStates','MeasureMoves'){
    $span=$counters.GetMethod($method,$flags).Invoke($null,@())
    [Threading.Thread]::SpinWait(1000)
    $span.Dispose()
}
$lines=[Collections.Generic.List[string]]::new()
$flush=$perf.GetMethod('TryFlush',$flags)
$emit=[Action[string]]$lines.Add
$flush.Invoke($null,@($emit,'Host',0L))
Confirm-Measurement ($lines.Count -eq 1 -and $lines[0] -cmatch '^\[TwinCells.Perf\] g=FRAME role=Host frames=13 hitches=12 suppressed=4 ') 'host window'
Confirm-Measurement ($lines[0] -match ' gc0=\d+ gc1=\d+ gc2=\d+ pauseUs=\d+ hl=\d+ ') 'host GC'
Confirm-Measurement ($lines[0] -match 'sendStatesMsMax=(?!0 )\S+ .*sendMovesMsMax=(?!0 )\S+ ') 'timed send spans'
$timers::Enabled=$false
foreach($method in 'MeasureStates','MeasureMoves'){$counters.GetMethod($method,$flags).Invoke($null,@()).Dispose()}
$snapshot::Role='client'
[GC]::Collect(0)
$null=$frame.Invoke($now+2*$hz,100,$true)
$flush.Invoke($null,@($emit,'Client',(5L*$hz)))
Confirm-Measurement ($lines.Count -eq 2 -and $lines[1] -cmatch 'g=FRAME role=Client frames=1 hitches=0 suppressed=0 gc0=[1-9]\d* gc1=\d+ gc2=\d+ pauseUs=\d+') 'client GC even with step timers off'
foreach($field in 'preMs','fixedMs','postMs','sendStatesMs','sendMovesMs','rebuildMs'){
    Confirm-Measurement ($lines[1].Contains(" ${field}P50=0 ${field}P95=0 ${field}Max=0")) "histogram $field"
}
$flush.Invoke($null,@($emit,'Client',(10L*$hz)))
Confirm-Measurement ($lines.Count -eq 2) 'idle window'
foreach($role in 'Host','Client'){
    $snapshot::Role=$role.ToLowerInvariant()
    $null=$frame.Invoke($now,0,$true)
    for($i=0;$i -lt 720;$i++){
        $next=$now+[long]($hz/144)
        $null=$frame.Invoke($next,$next-$now,$true)
        $now=$next
    }
    $flush.Invoke($null,@($emit,$role,([long](5*($lines.Count+1))*$hz)))
    Confirm-Measurement ($lines[-1].Contains("role=$role frames=720 hitches=0 suppressed=0 ")) "five seconds at 144 Hz on $role"
}
# Run the published postfix offline between snapshot frames, with a synthetic previous timestamp.
$tc.GetType('DeadCellsMultiplayerMod.ModEntry').GetField('_net',$flags).SetValue($null,$null)
$snapshot::Role='solo'
$hooks.GetField('frameNo',$flags).SetValue($null,1L)
[Array]::Clear($watch.GetField('Recent',$flags).GetValue($null))
$tracker=$tc.GetType('CoopDiagWatchdog')::Tracker
$gap=0L;$ended=$false
$tracker.Frame([Diagnostics.Stopwatch]::GetTimestamp()-$threshold,[ref]$gap,[ref]$ended)
[FrameSink]::Last=$null
$hooks.GetMethod('AfterFrame',$flags).Invoke($null,@($null))
Confirm-Measurement ($hooks::Ready -and $hooks::Frames -eq 1 -and $hooks::FrameGate.Faults -eq 0 -and
    [FrameSink]::Last -cmatch '^\[CoopDiag\] HITCH ') 'published offline AfterFrame emits HITCH'
$flush.Invoke($null,@($emit,'Client',(25L*$hz)))
Confirm-Measurement ($lines.Count -eq 4) 'published offline AfterFrame leaves FRAME empty'
Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
public static class FrameCost {
    public static long Suppressed(Func<long,long,bool,string> frame, long now, long gap) {
        for (int i=0; i<6; i++) frame(now+=gap, gap, true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<1000; i++) frame(now+=gap+i, gap+i, true);
        return GC.GetAllocatedBytesForCurrentThread()-before;
    }
    public static double Measure(Func<long,long,bool,string> frame, int count, out long bytes) {
        long last = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = last;
        for (int i=0; i<count; i++) {
            long now = Stopwatch.GetTimestamp();
            // The benchmark isolates the common path even when another job deschedules the thread.
            frame(now, Math.Clamp(now-last, 1, Stopwatch.Frequency/100), true);
            last = now;
        }
        long end = Stopwatch.GetTimestamp();
        bytes = GC.GetAllocatedBytesForCurrentThread()-before;
        return (end-start)*1e9/Stopwatch.Frequency/count;
    }
}
"@
$bytes=0L
$null=[FrameCost]::Measure($frame,50000,[ref]$bytes)
foreach($i in 1..5){
    $ns=[FrameCost]::Measure($frame,250000,[ref]$bytes)
    Confirm-Measurement ($bytes -eq 0) "watch allocated $bytes bytes"
    if($Benchmark){"run=$i ns/frame=$([Math]::Round($ns,2)) bytes/250000=$bytes"}
}
Confirm-Measurement ([FrameCost]::Suppressed($frame,[Diagnostics.Stopwatch]::GetTimestamp()+61*$hz,$threshold) -eq 0) 'suppressed hitches allocate zero bytes'
if($Benchmark){$lines; $line; $expiry}
# B07. Exercise real consumers and the revision gate in a fresh player process with QA off.
# NetNode's private warm-up constructor owns no transport. Empty proxies bypass all native
# calls: no hero, shell or corpse, and the local cine rejects the request before pose lookup.
$instanceFlags=[Reflection.BindingFlags]'Instance,Public,NonPublic'
$entryType=$tc.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
$nodeType=$tc.GetType('NetNode',$true)
$mobType=$tc.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
$lobbyNet=$tc.GetType('DeadCellsMultiplayerMod.LobbySession',$true).GetField('<NetRef>k__BackingField',$flags)
$entryNet=$entryType.GetField('_net',$flags)
$oldLobby=$lobbyNet.GetValue($null)
$oldEntry=$entryNet.GetValue($null)
$oldRole=$snapshot::Role
$window=30L*$hz
# Stub only native Process.onDispose and the two Game.ME accesses, as in DeadCamera.
# Leave the real managed disposal chains, visibility guards and stamp unwinding in place.
Add-Type -TypeDefinition 'public static class NoNativeDisposal {
    public static bool Skip() => false;
    public static bool Allow(ref bool __result) { __result=true; return false; }
}'
$seams=[HarmonyLib.Harmony]::new('Fixture.B07.Dispose')
$skip=[HarmonyLib.HarmonyMethod]::new([NoNativeDisposal].GetMethod('Skip'))
$deadTypes=@($tc.GetType('DeadCellsMultiplayerMod.DeadBase'),$tc.GetType('DeadCellsMultiplayerMod.RemoteDownedCorpse'))
$baseDispose=$deadTypes[0].BaseType.GetMethod('onDispose',$instanceFlags)
$null=$seams.Patch($baseDispose,$skip)
foreach($type in $deadTypes){$null=$seams.Patch($type.GetMethod('RestoreCineState',$instanceFlags),$skip)}
foreach($role in 'Host','Client'){
    $testNet=[Activator]::CreateInstance($nodeType,$true)
    try{
        $snapshot::Role=$role.ToLowerInvariant()
        $localId=if($role -eq 'Host'){1}else{2}
        $otherId=3-$localId
        $netRole=[Enum]::Parse($tc.GetType('NetRole',$true),$role)
        $nodeType.GetField('_role',$instanceFlags).SetValue($testNet,$netRole)
        $nodeType.GetField('ID',$instanceFlags).SetValue($testNet,$localId)
        $lobbyNet.SetValue($null,$testNet)
        $entryNet.SetValue($null,$testNet)
        $mod=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($entryType)
        $entryType.GetField('_netRole',$instanceFlags).SetValue($mod,$netRole)
        foreach($key in '_remoteDowned','_remoteDownedCines','_downedAnnouncements',
            '_remoteReviveVisibilityGraceUntilTicks','_remoteLastDoorMarkers','_pendingClientDisposeTicks'){
            $field=$entryType.GetField($key,$instanceFlags)
            $field.SetValue($mod,[Activator]::CreateInstance($field.FieldType))
        }
        # Player configuration, actual commit, per-load gate delta, graph and completion.
        $held=$tc.GetType('CoopSyncFixes').GetField('HeldTransitionFrames',$flags)
        $held.SetValue($null,41L)
        $entryType.GetMethod('ObserveLevelCommit',$instanceFlags).Invoke($mod,@($testNet,'exit','Castle',7L,1000L))
        $held.SetValue($null,44L)
        $load=$entryType.GetMethod('PlayerLevelGraph',$instanceFlags)
        $end=$entryType.GetMethod('CompletePlayerLevel',$instanceFlags)
        [FrameSink]::Last=$null
        if($load -and $end){
            $state=$load.Invoke($mod,@('Castle'))
            $state.GetType().GetField('Authority',$instanceFlags).SetValue($state,1123L)
            $end.Invoke($mod,@('Castle'))
        }
        Confirm-Measurement (!$entryType.GetProperty('TraceLevelLoads',$flags).GetValue($null) -and
            [FrameSink]::Last -cmatch "\[NetMod\]\[LoadSync\] role=`"$($role.ToLowerInvariant())`".*level=.*Castle.*pairMs=123 .*HeldTransitionFrames=3\b") "$role player load row"
        if($Benchmark){[FrameSink]::Last}
        # Exercise the post-send marker in the real reset. Only a fresh cooldown
        # armed after this hold may count. Releases and previous cooldowns do not.
        $hold=$entryType.GetMethod('ResetReviveHold',$instanceFlags)
        $press=[Diagnostics.Stopwatch]::GetTimestamp()-$hz
        foreach($cooldown in 0L,($press-1L),($press+$hz)){
            $entryType.GetField('_reviveHoldTargetId',$instanceFlags).SetValue($mod,$otherId)
            $entryType.GetField('_reviveHoldStartedTicks',$instanceFlags).SetValue($mod,$press)
            $entryType.GetField('_nextReviveAttemptTicks',$instanceFlags).SetValue($mod,$cooldown)
            $hold.Invoke($mod,$null)
        }
        # Avoid the announcement's UI, leave the actual downed map empty.
        $null=$entryType.GetField('_downedAnnouncements',$instanceFlags).GetValue($mod).Add($otherId)
        $states=$nodeType.GetField('_pendingPlayerDownStates',$instanceFlags).GetValue($testNet)
        $items=$states.GetType().GetField('_items',$instanceFlags).GetValue($states)
        foreach($down in $true,$true,$false,$false){
            $items.Add([NetNode+PlayerDownState]::new($otherId,$down,0,0,'X',$false,0,0,$false,$null))
        }
        $entryType.GetMethod('ConsumeRemoteDownedStates',$instanceFlags).Invoke($mod,@($testNet))
        Confirm-Measurement ($entryType.GetField('_remoteDowned',$instanceFlags).GetValue($mod).Count -eq 0 -and
            $entryType.GetField('_remoteReviveVisibilityGraceUntilTicks',$instanceFlags).GetValue($mod).ContainsKey($otherId)) "$role real down, refresh, up and duplicate up"

        $dead=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tc.GetType('DeadCellsMultiplayerMod.DeadBase',$true))
        $remote=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($tc.GetType('DeadCellsMultiplayerMod.RemoteDownedCorpse',$true))
        $entryType.GetField('_localFakeDead',$instanceFlags).SetValue($mod,$true)
        $entryType.GetField('_localDeadCine',$instanceFlags).SetValue($mod,$dead)
        $requests=$nodeType.GetField('_pendingPlayerReviveRequests',$instanceFlags).GetValue($testNet)
        $pending=$requests.GetType().GetField('_items',$instanceFlags)
        $pending.GetValue($requests).Add([NetNode+PlayerReviveRequest]::new($otherId,$localId))
        $entryType.GetMethod('ConsumeReviveRequests',$instanceFlags).Invoke($mod,@($testNet))
        Confirm-Measurement ($pending.GetValue($requests).Count -eq 0 -and
            $entryType.GetField('_localFakeDead',$instanceFlags).GetValue($mod) -and
            !$dead.IsHomunculusNearCorpse(64)) "$role invalid request drained without revival"
        foreach($cine in $dead,$remote){
            $cine.onDispose()
        }

        # Multiple revisions coalesce into one scan on host. There are no tracked game objects.
        $mobType.GetMethod('NotifyPlayerCombatStateChanged',$flags).Invoke($null,@('local-player-downed'))
        $repair=$mobType.GetMethod('RunHostPlayerCombatStateRepairIfPending',$flags)
        $repair.Invoke($null,$null)
        $repair.Invoke($null,$null)
        $lines.Clear()
        $flush.Invoke($null,@($emit,$role,$window))
        $downRows=@($lines | Where-Object {$_ -cmatch "^\[TwinCells.Perf\] g=DOWNED role=$role "})
        $revRows=@($lines | Where-Object {$_ -cmatch "^\[TwinCells.Perf\] g=REVIVE role=$role "})
        Confirm-Measurement ($downRows.Count -eq 1 -and $downRows[0] -cmatch ' local=0\b' -and
            $downRows[0] -cmatch ' remote=1\b') "$role count fresh down only"
        $repairs=if($role -eq 'Host'){1}else{0}
        Confirm-Measurement ($downRows[0] -cmatch " repairs=$repairs\b" -and
            $downRows[0] -cmatch ' repairMsMax=\d+(?:\.\d+)?(?: |$)' -and
            ($role -eq 'Client' -or $downRows[0] -cmatch ' repairMsP50=(?!0(?: |$))\S+')) "$role repair samples only pending host revision"
        Confirm-Measurement ($revRows.Count -eq 1 -and $revRows[0] -cmatch ' request=1\b' -and
            $revRows[0] -cmatch ' accept=0\b' -and $revRows[0] -cmatch ' remoteUp=1\b') "$role false up and rejected request excluded"
        Confirm-Measurement ($revRows[0] -match ' sent=1 ' -and $revRows[0] -match 'holdMsMax=\d{4,}') "$role completed hold only"
        foreach($key in 'localCorpseMs','remoteCorpseMs'){
            # A zero-tick sample still has a nonzero first histogram bucket.
            Confirm-Measurement ($revRows[0] -cmatch " ${key}P50=(?!0(?: |$))\S+" -and
                $revRows[0] -cmatch " ${key}Max=\d+(?:\.\d+)?(?: |$)") "$role $key measured even on empty cleanup"
        }
        if($Benchmark){$downRows; $revRows}
        $window+=5L*$hz
    }finally{
        $entryNet.SetValue($null,$oldEntry)
        $lobbyNet.SetValue($null,$oldLobby)
        $snapshot::Role=$oldRole
        $nodeType.GetField('_cts',$instanceFlags).GetValue($testNet).Dispose()
    }
}
$lines.Clear()
$flush.Invoke($null,@($emit,'Client',$window))
Confirm-Measurement ($lines.Count -eq 0) 'revive and downed windows return to idle'
# Positive request through the real consumer, local recovery and both resume gates.
# Stub the two eligibility answers, native leaves and outbound send. No native runtime.
$allow=[HarmonyLib.HarmonyMethod]::new([NoNativeDisposal].GetMethod('Allow'))
$null=$seams.Patch($deadTypes[0].GetMethod('IsHomunculusNearCorpse',$instanceFlags),$allow)
$null=$seams.Patch($entryType.GetMethod('IsReviverPositionValidForLocalCorpse',$instanceFlags),$allow)
$null=$seams.Patch($nodeType.GetMethod('SendPlayerDownState',$instanceFlags),$skip)
foreach($method in 'get_spr','get__level','get_targetSprPosX','get_targetSprPosY','cancelVelocities','set__targetable','get_life','get_maxLife','set_life'){
    $null=$seams.Patch([dc.Entity].GetMethod($method,$instanceFlags),$skip)
}
foreach($method in 'setPosPixel','cancelSkillControlLock','unlockControls','heal','fullHeal'){
    $null=$seams.Patch([dc.en.Hero].GetMethod($method,($instanceFlags -bor [Reflection.BindingFlags]::DeclaredOnly)),$skip)
}
foreach($method in 'destroy','disposeImmediately'){
    $null=$seams.Patch([dc.libs.Process].GetMethod($method,$instanceFlags),$skip)
}
$player=$entryType.GetField('me',$flags)
$oldPlayer=$player.GetValue($null)
$live=[Activator]::CreateInstance($nodeType,$true)
try{
    $nodeType.GetField('ID',$instanceFlags).SetValue($live,2)
    $nodeType.GetField('_role',$instanceFlags).SetValue($live,[NetRole]::Client)
    $player.SetValue($null,[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.en.Hero]))
    $queue=$nodeType.GetField('_pendingPlayerReviveRequests',$instanceFlags).GetValue($live)
    $pending.GetValue($queue).Add([NetNode+PlayerReviveRequest]::new(1,2))
    $entryType.GetMethod('ConsumeReviveRequests',$instanceFlags).Invoke($mod,@($live))
    $grace=$entryType.GetField('_remoteReviveVisibilityGraceUntilTicks',$instanceFlags).GetValue($mod)
    $grace[1]=1L
    foreach($repeat in 1,2){
        $entryType.GetMethod('MaintainPostRevivePositionLock',$instanceFlags).Invoke($mod,$null)
        $null=$entryType.GetMethod('IsRemoteReviveVisibilityGraceActive',$instanceFlags).Invoke($mod,@(1))
    }
    Confirm-Measurement (!$entryType.GetField('_localFakeDead',$instanceFlags).GetValue($mod) -and
        !$entryType.GetField('_localDeadCine',$instanceFlags).GetValue($mod)) 'accepted request exits fake death'
    $flush.Invoke($null,@($emit,'Client',(45L*$hz)))
    $positive=[string]($lines | Where-Object {$_ -match 'g=REVIVE '})
    Confirm-Measurement ($positive -match 'request=1 accept=1 remoteUp=0 resume=1 remoteResume=1 ') 'single local and peer resume across windows'
    foreach($key in 'accept','reset','stopCine','physics','snap','heal','sendUp','respawn','playout','remotePlayout'){
        Confirm-Measurement ($positive -match " ${key}MsP50=(?!0(?: |$))\S+ .*?${key}MsMax=\d+") "accepted request $key"
    }
    if($Benchmark){$positive}
}finally{
    $player.SetValue($null,$oldPlayer)
    $nodeType.GetField('_cts',$instanceFlags).GetValue($live).Dispose()
    $seams.UnpatchSelf()
}
# Feed timestamped edges to the same selection and percentile logic as the live hooks.
$inputType=$tc.GetType('DeadCellsMultiplayerMod.InputProbe',$false)
if(!$inputType){
    foreach($check in 'solo ranks','solo mod','host ranks','host mod','guest ranks','guest mod','slow render','allocation'){
        Confirm-Measurement $false "input probe missing for $check"
    }
}else{
    $begin=$inputType.GetMethod('Begin',$flags)
    $consume=$inputType.GetMethod('Consume',$flags)
    $anim=$entryType.GetMethod('InputAnimation',$flags)
    $present=$inputType.GetMethod('Present',$flags)
    $capture=$timers.GetMethod('CaptureModTime',$flags)
    $actor=[IntPtr]7; $world=[IntPtr]4; $idle=[IntPtr]11; $jump=[IntPtr]12
    foreach($mode in 'None','Host','Client'){
        $seat=[Enum]::Parse($tc.GetType('NetRole'),$mode)
        $name=@{None='offline-with-mod';Host='host';Client='guest'}[$mode]
        [FrameSink]::Last=$null
        for($i=1;$i -le 20;$i++){
            [long]$stamp=($i+1)*[long]($hz/10)
            $begin.Invoke($null,@($actor,$world,$seat,$idle,$stamp))
            $anim.Invoke($null,@('jumpUp',$false,$jump))
            $consume.Invoke($null,@($actor,$world,$seat,1))
            $watch.GetField('frameTicks',$flags).SetValue($null,[long]($hz/1000))
            $watch.GetField('heroTicks',$flags).SetValue($null,[long]($hz/500))
            $capture.Invoke($null,@($stamp))
            [long]$at=$stamp+$i*[long]($hz/1000)
            if($i -gt 10){$present.Invoke($null,@($actor,$world,$idle,($at-1L)))}
            $present.Invoke($null,@($actor,$world,$jump,$at))
            $present.Invoke($null,@($actor,$world,$jump,($at+1L)))
        }
        # Wrong action, then a different hero. Neither may yield a latency.
        $begin.Invoke($null,@($actor,$world,$seat,$idle,(3L*$hz)))
        $anim.Invoke($null,@('rolling',$false,$jump))
        $consume.Invoke($null,@($actor,$world,$seat,4))
        $present.Invoke($null,@($actor,$world,$jump,(3L*$hz+1L)))
        $anim.Invoke($null,@('w_sword',$true,$jump))
        $present.Invoke($null,@([IntPtr]8,$world,$jump,(3L*$hz+2L)))
        $capture.Invoke($null,@(6L*$hz))
        $row=[FrameSink]::Last
        Confirm-Measurement ($row -cmatch "INPUT role=$name samples=20 unmatched=1 presentMsP50=10 presentMsP95=19 ") "$mode exact nearest ranks, reject unrelated effects and duplicates"
        Confirm-Measurement ($row -match 'framesP50=1 framesP95=2 updates=20 modMsP50=3 modMsP95=3') "$mode B02 callback totals and first changed frame"
        if($Benchmark){$row}
    }
    $begin.Invoke($null,@($actor,$world,$seat,$idle,(10L*$hz)))
    $anim.Invoke($null,@('rolling',$false,$jump))
    $consume.Invoke($null,@($actor,$world,$seat,2))
    $present.Invoke($null,@($actor,$world,[IntPtr]99,(10L*$hz+1L)))
    $present.Invoke($null,@($actor,$world,$jump,(11L*$hz)))
    $capture.Invoke($null,@(16L*$hz))
    Confirm-Measurement ([FrameSink]::Last -match 'samples=1 unmatched=0 presentMsP50=1000 presentMsP95=1000 framesP50=2') 'queued animation, unrelated group and delayed successful render'
    # Direct delegates, no reflection or mock allocation inside the measured loop.
    Add-Type -TypeDefinition @"
using System;
public static class ProbeCost {
    public static long Measure<T>(T seat, Action<IntPtr,IntPtr,T,IntPtr,long> begin,
        Action<int,IntPtr> animation, Action<IntPtr,IntPtr,T,int> consume,
        Action<IntPtr,IntPtr,IntPtr,long> present, Action<long> update,
        Action<int> down, Action<int,long> send, Action<int> up, Action<int,long> recovered,
        Action<int> resume) {
        long start=System.Diagnostics.Stopwatch.GetTimestamp();
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<1000;i++){
            begin(7,4,seat,11,start);
            animation(1,12);
            consume(7,4,seat,1);
            update(start+1);
            present(7,4,12,start+2);
            down(1);
            send(1,start);
            up(1);
            recovered(1,start);
            resume(1);
        }
        return GC.GetAllocatedBytesForCurrentThread()-bytes;
    }
}
"@
    $rec=$entryType.GetField('_recovery',$instanceFlags).GetValue($mod)
    $arguments=@(
        $seat
        $begin.CreateDelegate([Action[IntPtr,IntPtr,NetRole,IntPtr,long]])
        $inputType.GetMethod('Animation',$flags).CreateDelegate([Action[int,IntPtr]])
        $consume.CreateDelegate([Action[IntPtr,IntPtr,NetRole,int]])
        $present.CreateDelegate([Action[IntPtr,IntPtr,IntPtr,long]])
        $capture.CreateDelegate([Action[long]])
        foreach($key in 'RemoteDown','SendRequest','RemoteUp','RemoteRespawn','RemoteResume'){
            $delegate=if($key -in 'SendRequest','RemoteRespawn'){[Action[int,long]]}else{[Action[int]]}
            $rec.GetType().GetMethod($key,$instanceFlags).CreateDelegate($delegate,$rec)
        }
    )
    $measure=[ProbeCost].GetMethod('Measure').MakeGenericMethod([NetRole])
    $null=$measure.Invoke($null,$arguments)
    $cost=$measure.Invoke($null,$arguments)
    Confirm-Measurement ($cost -eq 0) "allocated $cost bytes in probe and recovery loops"
    if($Benchmark){"input and recovery bytes/1000=$cost"}
}
$hooks.GetMethod('Stop',$flags).Invoke($null,@())
Confirm-Measurement (!$hooks::Ready -and !$timers::Enabled -and !$sample.Invoke(61)) 'rollback stops measurements'
if($failedChecks.Count){throw "Diag failed $($failedChecks.Count)/$checks checks: $($failedChecks -join ', ')"}
"CoopDiag FRAME: PASS checks=$checks"
'ALL PASS'
