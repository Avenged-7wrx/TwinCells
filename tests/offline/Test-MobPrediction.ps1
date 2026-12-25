[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
      [ValidateSet('Local','Off','Host')][string]$Mode = 'Local')
# Exercise the compiled reader, ordered inbox, latest move queue and guest targets.
# Native fields and the registry binding come from the managed PetDamage peers.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-prediction-').FullName
$saved = $env:DCCM_OverridePath_CORE_ROOT,$env:TC_MOB_PREDICTION_DISABLE,$env:TC_MOB_HOST_CLOCK
$script:passed = $script:failed = 0
function Assert-Prediction([bool]$ok,[string]$name) {
    if (!$ok) { $script:failed++; Write-Host "FAIL $Mode $name"; return }
    $script:passed++
    Write-Host "PASS $Mode $name"
}
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $env:TC_MOB_PREDICTION_DISABLE = if ($Mode -eq 'Off') { '1' }
    # The kill switch must take precedence even when the experiment was requested.
    $env:TC_MOB_HOST_CLOCK = if ($Mode -ne 'Local') { '1' }
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $product = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
    $source = Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs'
    $probe = Join-Path $private 'PredictionProbe.cs'
    @'
using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

public static class PredictionProbe
{
    static readonly Harmony Hooks = new("TwinCells.Offline.MobPrediction");
    public static bool Boss, Paused;
    public static long Ticks = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
    public static long Now() => Ticks;
    public static double AppliedX;
    static bool Position(double __1) { AppliedX = __1; return false; }
    static bool IsBoss(ref bool __result) { __result = Boss; return false; }
    static bool IsPaused(ref bool __result) { __result = Paused; return false; }
    public static void Install(Assembly mod)
    {
        var boss = AccessTools.Method(mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers"), "IsBossMob");
        Hooks.Unpatch(boss, HarmonyPatchType.Prefix, "TwinCells.Offline.PetDamage");
        Hooks.Patch(boss, new HarmonyMethod(typeof(PredictionProbe), nameof(IsBoss)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(dc.libs.Process), "paused"),
            new HarmonyMethod(typeof(PredictionProbe), nameof(IsPaused)));
        var sync = mod.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization");
        Hooks.Patch(AccessTools.Method(sync, "SetWorldXKeepingY"),
            new HarmonyMethod(typeof(PredictionProbe), nameof(Position)));
    }
    public delegate double Stamp(dc.en.Mob mob, int generation, long arrival, double host,
        double x, double y, double dy, int life, bool placement);
    public static long TargetBytes(Stamp stamp, dc.en.Mob mob, int generation)
    {
        long start = 0;
        double sum = 0;
        Ticks += Stopwatch.Frequency / 100;
        for (int i = -512; i < 20000; i++)
        {
            if (i == 0) start = GC.GetAllocatedBytesForCurrentThread();
            sum += stamp(mob, generation, Ticks - 1, 100, 252, 168, 0, 80, false);
        }
        return sum > 0 ? GC.GetAllocatedBytesForCurrentThread() - start : -1;
    }
    public delegate double Sample(long arrival, long tick, double frame, double host, int generation, bool paused);
    public static long Bytes(Sample age, Func<double,double> pixels, Action<string,long,long> put, Func<string,long,long> take)
    {
        const string line = "MOBSTATE2|fixture";
        long baseline = 0;
        double sum = 0;
        for (int i = -512; i < 20000; i++)
        {
            if (i == 0) baseline = GC.GetAllocatedBytesForCurrentThread();
            long now = Ticks + (i + 512L) * Stopwatch.Frequency / 60;
            put(line, now - 10, 1);
            sum += pixels(1.51) * age(take(line, 1), now, 1000 + i, 900 + i, 1, false);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - baseline;
        return sum > 0 ? bytes : -1;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
    $trace = $checks.GetType('PredictionProbe',$true)
    $peer = $checks.GetType('PetDamageChecks',$true)
    $ns = 'DeadCellsMultiplayerMod.Mobs.MobsSynchronization.'
    $sync = $product.GetType($ns+'MobsSynchronization',$true)
    $static = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $inst = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $peer.GetMethod('Install',$static).Invoke($null,$null)
    $peer.GetMethod('FieldsOn',$static).Invoke($null,@([dc.Entity],'dx bdx'))
    $world = $peer.GetMethod('NewWorld',$static).Invoke($null,@($null,$null))
    $trace::Install($product)
    $mob = $world.Replica
    $level = $world.Client.Level
    $net = $world.Client.Net
    $id = $world.NetId
    $gen = $sync.GetField('s_levelIdentityToken',$static).GetValue($null)
    $targets = $sync.GetField('clientMobTargets',$static).GetValue($null)
    $binary = $product.GetType('DeadCellsMultiplayerMod.MobWireBinary',$true).GetMethod('TryBuildMobStatesBinary',$static)
    $send = [NetNode].GetMethod('DispatchReceivedLine',$inst)
    $drain = [NetNode].GetMethod('RunOneReceive',$inst)
    $hz = [Diagnostics.Stopwatch]::Frequency
    [NetNode].GetField('MotionClock',$inst).SetValue($net,$trace.GetMethod('Now').CreateDelegate([Func[long]]))
    function Send-Framed([string]$line,[int]$ms,[switch]$Ordered) {
        $tick = [long]($trace::Ticks - $ms*$hz/1000)
        $task = $send.Invoke($net,@($line,$tick,1,$null))
        if (!$task.IsCompletedSuccessfully) { throw "unexpected wait for $line" }
        if ($Ordered -and $drain.Invoke($net,@($false)) -cne $line) { throw "FIFO lost $line" }
    }
    function Read-Target { $peer.GetMethod('Frame',$static).Invoke($null,@($world.Client)) }
    function Assert-Age([double]$wanted,[string]$name) {
        $age = $level.ftime - $targets[$mob].ReceivedFrame
        Assert-Prediction ([Math]::Abs($age-$wanted) -lt 0.00001) "$name expected=$wanted actual=$age"
    }
    function Assert-BossStep([double]$elapsed) {
        # Stop just before the native position writer. Use the actual target and
        # fixed-step transform, including the 1.5F cap and minimum boss alpha.
        $trace::AppliedX = [double]::NaN
        $argsForStep = @($mob,$targets[$mob],$false,$null,$null)
        $result = $sync.GetMethod('ApplyAuthoritativeBossTransform',$static).Invoke($null,$argsForStep)
        # 0.1 cells per fixed step, which takes two units of the level clock (B57).
        $expected = 252 + 0.1 * 12 * $elapsed * 0.82
        Assert-Prediction ($result -and [Math]::Abs($trace::AppliedX-$expected) -lt 1e-6) "boss correction expected=$expected actual=$($trace::AppliedX)"
    }
    function Send-Move([int]$time,[int]$ms,[int]$x=252,[int]$y=168,[string]$anim='') {
        Send-Framed "MOBMOVE|$id,$x,$y,1,$gen,$anim,$time,0.1,0" $ms
    }
    function Send-State([int]$time,[int]$ms,[string]$anim='') {
        Send-Framed "MOBSTATE|$id,252,168,1,86,100,$gen,$anim,,,$time,0.1,0" $ms -Ordered
    }
    function Get-Rows([string]$name) {
        $q = [NetNode].GetField('_pendingMob'+$name,$inst).GetValue($net)
        return ,$q.GetType().GetField('_items',$inst).GetValue($q)
    }
    function Get-Stamp($row) {
        $property = $row.GetType().GetProperty('ArrivalTicks',$inst)
        if (!$property) { return 0L }
        return $property.GetValue($row)
    }
    $net.ClearMobSyncQueues()
    Send-State 10 5
    Read-Target
    Assert-Prediction ($targets[$mob].Time -eq 10 -and $mob.life -eq 86) 'bound state and HP'
    Assert-Age 0 'new admission domain'
    $trace::Ticks += [long]($hz/5)
    $level.ftime += 12
    $pixels = $sync.GetMethod('ToPredictionPixelsPerFrame',$static).CreateDelegate([Func[double,double]])
    $scale = if ($Mode -eq 'Off') { 36 } else { 18 }
    Assert-Prediction ($pixels.Invoke(1.5) -eq $scale -and $pixels.Invoke([double]::NaN) -eq 0) 'case scale and non-finite velocity'
    if ($Mode -eq 'Off') {
        Send-State 11 20
        Read-Target
        Assert-Age 0 'state stamped at apply'
        Send-Move 12 100
        Read-Target
        Assert-Age 0 'move stamped at apply'
        Assert-BossStep 0
        Assert-Prediction ($pixels.Invoke(1.51) -eq 1.51) 'legacy velocity rule'
    } elseif ($Mode -eq 'Local') {
        Assert-Prediction ([Math]::Abs($pixels.Invoke(-1.51)+18.12) -lt 1e-8 -and
            [Math]::Abs($pixels.Invoke(1.51)-18.12) -lt 1e-8) 'continuous scale across both signs'
        Send-State 11 10 'run'
        Send-State 12 15
        $rows = Get-Rows States
        Assert-Prediction ($rows.Count -eq 2 -and (Get-Stamp $rows[0]) -eq ($trace::Ticks-$hz/100) -and
            (Get-Stamp $rows[1]) -eq ($trace::Ticks-15*$hz/1000)) 'separate text arrivals before FIFO'
        Read-Target
        Assert-Age 0.9 'newest state retains its age across payload merge'
        $row = [NetNode+MobStateSnapshot]::new($id,252,168,1,75,100,'','','',$gen,13,0.1,0)
        $arguments = @([NetNode+MobStateSnapshot[]]@($row),$null)
        if (!$binary.Invoke($null,$arguments)) { throw 'binary encode failed' }
        $bytes = [Convert]::ToBase64String($arguments[1])
        Send-Framed "MOBSTATE2|$bytes" 20 -Ordered
        $rows = Get-Rows States
        $arguments = @([NetNode+MobStateSnapshot[]]@($rows[0]),$null)
        Assert-Prediction ($binary.Invoke($null,$arguments) -and [Convert]::ToBase64String($arguments[1]) -ceq $bytes) 'binary round trip excludes local ticks'
        Read-Target
        Assert-Age 1.2 'binary state reader age'
        Send-Move 14 60 252 168 'walk'
        Send-Move 15 10
        $rows = Get-Rows Moves
        Assert-Prediction ($rows.Count -eq 1 -and $rows[0].AnimPayload -ceq 'walk' -and
            (Get-Stamp $rows[0]) -eq ($trace::Ticks-$hz/100)) 'folded move keeps new tick and old animation'
        Read-Target
        Assert-Age 0.6 'move queue age'
        Assert-BossStep 0.6
        $level.ftime += 1
        Assert-BossStep 1.5
        $level.ftime -= 1
        Send-State 14 80
        Read-Target
        Assert-Age 0.6 'stale state cannot restamp the pose'
        Send-Move 16 100
        Read-Target
        Assert-Age 1.5 'ground cap'
        $mob.hasGravity = $false
        Send-Move 17 100
        Read-Target
        Assert-Age 4 'flyer cap'
        $trace::Boss = $true
        Send-Move 18 100
        Read-Target
        Assert-Age 1.5 'flying boss cap'
        $trace::Boss = $false
        $mob.hasGravity = $true
        Send-Move 19 -10
        Read-Target
        Assert-Age 0 'future arrival'
        $mob.isOnScreen = $false
        $mob.isOutOfGame = $true
        Send-Move 20 10
        Read-Target
        Assert-Age 0 'sleep placement'
        $mob.isOnScreen = $true
        $mob.isOutOfGame = $false
        Send-Move 21 15 252 144
        Read-Target
        Assert-Age 0 'below-floor recovery'
        Send-Move 22 15 500
        Read-Target
        Assert-Prediction $targets[$mob].ForcePositionSnap 'real teleport flag'
        Assert-Age 0 'teleport'
        Send-Move 23 10
        Read-Target
        Send-Move 24 10
        $sync.GetNestedType('ClientMobDraw','NonPublic').GetMethod('Reset',$static).Invoke($null,$null)
        Read-Target
        Assert-Age 0 'pre-cut arrival on same generation'
        $trace::Ticks += [long]($hz/10)
        Send-Move 25 10
        Read-Target
        Assert-Age 0.6 'post-cut movement resumes'
        $net.ClearMobSyncQueues()
        Send-State 26 10
        Read-Target
        Assert-Age 0 'same generation, new admission domain'

        # Production B11 admission unwraps the envelope and passes decoded lists
        # from a Harmony prefix. The stamp must still refer to the outer line.
        $state = [CoopSyncFixes].GetField('WireStates',$static).GetValue($null).GetOrCreateValue($net)
        $run = 'a' * 32
        $connection = 'b' * 32
        $state.ClientTicket = [Activator]::CreateInstance([CoopSyncFixes].GetNestedType('WireTicket','NonPublic'),
            @($run,1L,$gen,1,$connection))
        $state.ClientTicket.Index = 7UL
        $state.ClientTicket.Transfer = 5L
        $state.Expected = [Activator]::CreateInstance([CoopSyncFixes].GetNestedType('WireAuthority','NonPublic'),$true)
        $state.Expected.RunNonce = $run
        $state.Expected.Epoch = 1L
        $state.Expected.Generation = $gen
        $state.Expected.Floor = 1
        $context = [CoopSyncFixes].GetField('ClientConnections',$static).GetValue($null).GetOrCreateValue($net)
        $context.Nonce = $connection
        $state.ClientOpen = $true
        $core = [NetNode].GetMethod('TryHandleMobTrafficLineCore',$inst)
        $harmony = [HarmonyLib.Harmony]::new('TwinCells.Offline.MobPrediction.Epoch')
        $before = [HarmonyLib.HarmonyMethod]::new([CoopSyncFixes].GetMethod('ValidateWireReceive',$static))
        $after = [HarmonyLib.HarmonyMethod]::new([CoopSyncFixes].GetMethod('ReleaseWireReceive',$static))
        $null = $harmony.Patch($core,$before,$null,$null,$after)
        $envelope = "MOBEPOCH|0000000000000007|"
        $trace::Ticks += [long]($hz/10)
        $arguments = @([NetNode+MobStateSnapshot[]]@([NetNode+MobStateSnapshot]::new($id,252,168,1,80,100,'run','','',$gen,27,0.1,0)),$null)
        if (!$binary.Invoke($null,$arguments)) { throw 'binary encode failed' }
        Send-Framed ($envelope+'MOBSTATE2|'+[Convert]::ToBase64String($arguments[1])) 10 -Ordered
        Read-Target
        Assert-Age 0.6 'wrapped v4 through real epoch decoder'
        # The live gate takes movement as MOBMOVE2 only.
        $encode = $product.GetType('DeadCellsMultiplayerMod.MobMoveBinary',$true).GetMethod('TryBuildMovesLine',$static)
        $arguments = @([NetNode+MobMoveSnapshot[]]@([NetNode+MobMoveSnapshot]::new($id,252,168,1,'',$gen,28,0.1,0)),1,$null)
        if (!$encode.Invoke($null,$arguments)) { throw 'move encode failed' }
        Send-Framed ($envelope+$arguments[2].Trim()) 15
        Read-Target
        Assert-Age 0.9 'wrapped move'
        $arguments = @([NetNode+MobStateSnapshot[]]@([NetNode+MobStateSnapshot]::new($id,252,168,1,70,100,'','','',$gen,29,0.1,0)),$null)
        if (!$binary.Invoke($null,$arguments)) { throw 'binary encode failed' }
        Send-Framed ($envelope+'MOBSTATE2|'+[Convert]::ToBase64String($arguments[1])) 20 -Ordered
        Read-Target
        Assert-Age 1.2 'wrapped binary through reusable decoded list'
    } else {
        Send-Move 22 5
        Read-Target
        Assert-Age 0.3 'seed at arrival, no double count'
        $trace::Ticks += [long]($hz/10)
        $level.ftime += 6
        Send-Move 27 5
        Read-Target
        Assert-Age 1.3 'excess transit over host offset'
        $trace::Paused = $true
        Send-Move 28 5
        Read-Target
        Assert-Age 0 'paused level'
        $trace::Paused = $false
    }
    if ($Mode -ne 'Off') {
        $clockType = $product.GetType($ns+'MobPredictionClock')
        $tableType = $product.GetType('NetNode+MobStateArrivals')
        Assert-Prediction ($null -ne $clockType -and $null -ne $tableType) 'clock and state arrival storage'
        if ($clockType -and $tableType) {
            $clock = [Activator]::CreateInstance($clockType,$true)
            $table = [Activator]::CreateInstance($tableType,$true)
            $age = $clockType.GetMethod('Age',$inst).CreateDelegate($checks.GetType('PredictionProbe+Sample'),$clock)
            $put = $tableType.GetMethod('Record',$inst).CreateDelegate([Action[string,long,long]],$table)
            $take = $tableType.GetMethod('Take',$inst).CreateDelegate([Func[string,long,long]],$table)
            $outer = 'MOBEPOCH|0000000000000007|MOBSTATE2|body'
            $second = [string]::new($outer.ToCharArray())
            $put.Invoke($outer,123,1)
            $put.Invoke($second,456,1)
            Assert-Prediction ($take.Invoke($second,1) -eq 456 -and $take.Invoke($outer,1) -eq 123 -and
                $take.Invoke($outer,1) -eq 0) 'equal lines, independent outer references, consume once'
            $put.Invoke($outer,123,1)
            Assert-Prediction ($take.Invoke($outer,2) -eq 0) 'discard old pair'
            $bytes = $trace::Bytes($age,$pixels,$put,$take)
            Assert-Prediction ($bytes -eq 0) "20000 clock, velocity and arrival operations bytes=$bytes"
            $stamp = $sync.GetMethod('PredictionFrame',$static).CreateDelegate($checks.GetType('PredictionProbe+Stamp'))
            $bytes = $trace::TargetBytes($stamp,$mob,$gen)
            Assert-Prediction ($bytes -eq 0) "20000 target stamps with proxy doubles bytes=$bytes"
            if ($Mode -eq 'Host') {
                $clock = [Activator]::CreateInstance($clockType,$true)
                $age = $clockType.GetMethod('Age',$inst).CreateDelegate($checks.GetType('PredictionProbe+Sample'),$clock)
                function Sample-Age([int]$ms,[double]$frame,[double]$hostFrame,[int]$generation=1,[bool]$paused=$false) {
                    $tick = [long]($trace::Ticks + $ms*$hz/1000)
                    return $age.Invoke($tick,$tick,$frame,$hostFrame,$generation,$paused)
                }
                Assert-Prediction ((Sample-Age 0 1000 100) -eq 0) 'unrelated clock origins'
                Assert-Prediction ((Sample-Age 100 1006 104) -eq 2) 'window minimum'
                Assert-Prediction ((Sample-Age 200 1012 113) -eq 0) 'new minimum, no negative age'
                Assert-Prediction ((Sample-Age 300 1018 117) -eq 2) 'faster path retained'
                Assert-Prediction ((Sample-Age 400 1024 50 2) -eq 0 -and
                    (Sample-Age 500 1030 56 2) -eq 0) 'generation re-seed'
                Assert-Prediction ((Sample-Age 600 1036 60 2) -eq 2) 'minimum after generation'
                Assert-Prediction ((Sample-Age 700 1036 61 2 $true) -eq 0 -and
                    (Sample-Age 800 1042 62 2) -eq 0) 'pause and resume'
                Assert-Prediction ((Sample-Age 900 1042 63 2) -eq 0 -and
                    (Sample-Age 1000 1048 64 2) -eq 0) 'hit-stop and resume'
                Assert-Prediction ((Sample-Age 1100 1050 65 2) -eq 0 -and
                    (Sample-Age 1200 1056 66 2) -eq 0) 'slow motion and resume'
                for ($i=1; $i -le 19; $i++) { $before = Sample-Age (1200+100*$i) (1056+6*$i) (64+6*$i) 2 }
                Assert-Prediction ($before -eq 2) 'minimum survives 1.9 seconds'
                for (; $i -le 24; $i++) { $after = Sample-Age (1200+100*$i) (1056+6*$i) (64+6*$i) 2 }
                Assert-Prediction ($after -gt 1 -and $after -lt $before) "expired minimum leaks upward slowly age=$after"
                $t = $trace::Ticks + 4*$hz
                Assert-Prediction ([Math]::Abs($age.Invoke(($t-$hz/100),$t,1224,[double]::NaN,2,$false)-0.6) -lt 1e-8) 'untimed host uses queue only'
            }
        }
    }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT,$env:TC_MOB_PREDICTION_DISABLE,$env:TC_MOB_HOST_CLOCK = $saved
}
# SwitchTable reads once per process. Isolate both non-default combinations.
if ($Mode -eq 'Local') {
    foreach ($case in 'Off','Host') {
        $result = & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $case 2>&1
        $code = $LASTEXITCODE
        $result | ForEach-Object { Write-Host $_ }
        $script:passed += @($result | Where-Object { $_ -like "PASS $case *" }).Count
        $script:failed += @($result | Where-Object { $_ -like "FAIL $case *" }).Count
        if ($code -ne 0 -and !$script:failed) { throw "$case failed without verdict" }
    }
}
if ($script:failed) { throw "MobPrediction failures=$script:failed passed=$script:passed" }
Write-Host "MobPrediction $Mode PASS checks=$script:passed"
