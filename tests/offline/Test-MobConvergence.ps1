[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Flyer)
# Replay real STATE, MOVE and HIT on a managed replica. Replace the two native
# position writes with recorders. Only the multi-step recoil replay feeds X back.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-convergence-').FullName
$saved = $env:DCCM_OverridePath_CORE_ROOT,$env:TC_MOB_FLYER_ALPHA,$env:TC_MOB_PREDICTION_DISABLE,$env:TC_MOB_HOST_CLOCK
$script:passed = $script:failed = 0
function Assert-Motion([bool]$ok,[string]$what) {
    if (!$ok) { $script:failed++; Write-Host "FAIL $what"; return }
    $script:passed++
    Write-Host "PASS $what"
}
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $env:TC_MOB_FLYER_ALPHA = if ($Flyer) { '1' }
    $env:TC_MOB_PREDICTION_DISABLE = $env:TC_MOB_HOST_CLOCK = $null
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $product = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
    $probe = Join-Path $private 'ConvergenceProbe.cs'
    @'
using System;
using System.Diagnostics;
using HarmonyLib;

public static class ConvergenceProbe
{
    public static long Ms;
    public static long Now() => Stopwatch.Frequency + Ms * Stopwatch.Frequency / 1000;
    public static double X, Y, Alpha = .20;
    static bool Ground(double __1) { X = __1; Y = 168; return false; }
    static bool Pixel(double __0, double __1) { X = __0; Y = __1; return false; }
    static bool Quality(ref double __result) { __result = Alpha; return false; }

    public static void Install(Type sync)
    {
        var hooks = new Harmony("TwinCells.Offline.MobConvergence");
        void Replace(Type owner, string method, string prefix) =>
            hooks.Patch(AccessTools.Method(owner, method), new HarmonyMethod(typeof(ConvergenceProbe), prefix));
        Replace(sync, "SetWorldXKeepingY", nameof(Ground));
        Replace(typeof(dc.Entity), "setPosPixel", nameof(Pixel));
        Replace(sync, "GetClientInterpolationAlpha", nameof(Quality));
        AccessTools.Field(AccessTools.Inner(sync, "ClientMobDraw"), "Clock").SetValue(null, (Func<long>)Now);
    }

    // Bind once outside the measured loop. Include the same per-binding event
    // and episode writers used by receive/finish, including active PERF buckets.
    public static long Bytes(object draw)
    {
        var type = draw.GetType();
        var health = AccessTools.Method(type,"ObserveHealth")?.CreateDelegate<Action<int>>(draw);
        var anim = AccessTools.Method(type,"ObserveAnimation")?.CreateDelegate<Action<string>>(draw);
        var attack = AccessTools.Method(type,"ObserveAttack")?.CreateDelegate<Action<double>>(draw);
        var snap = AccessTools.Method(type,"ObserveCorrection")?.CreateDelegate<Action<double>>(draw);
        var impulse = AccessTools.Method(type,"InImpulseWindow")?.CreateDelegate<Func<bool>>(draw);
        var cap = AccessTools.Method(type,"GroundStepLimit")?.CreateDelegate<Func<double,double,bool,bool,double>>();
        if (health == null || anim == null || attack == null || snap == null || impulse == null || cap == null) return -1;
        long before = 0;
        double sum = 0;
        for (int i = -1024; i < 20000; i++)
        {
            if (i == 0) before = GC.GetAllocatedBytesForCurrentThread();
            Ms += 201;
            bool even = (i & 1) == 0;
            health(even ? 90 : 100);
            anim(even ? "walk~0~1" : "run~0~2");
            attack(even ? i : double.NaN);
            sum += cap(24, 2, impulse(), false);
            snap(even ? 36 : 0);
        }
        return sum > 0 ? GC.GetAllocatedBytesForCurrentThread() - before : -1;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $source = Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs'
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
    $trace = $checks.GetType('ConvergenceProbe',$true)
    $peer = $checks.GetType('PetDamageChecks',$true)
    $sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $static = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $inst = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $drawType = $sync.GetNestedType('ClientMobDraw','NonPublic')
    $peer.GetMethod('Install',$static).Invoke($null,$null)
    $peer.GetMethod('FieldsOn',$static).Invoke($null,@([dc.Entity],'dx bdx dy bdy easeSpritePos lastSprX lastSprY'))
    $world = $peer.GetMethod('NewWorld',$static).Invoke($null,@($null,$null))
    $trace::Install($sync)
    $net = $world.Client.Net
    $level = $world.Client.Level
    $mob = $world.Replica
    $id = $world.NetId
    $gen = $sync.GetField('s_levelIdentityToken',$static).GetValue($null)
    $targets = $sync.GetField('clientMobTargets',$static).GetValue($null)
    $net.ClearMobSyncQueues()
    $script:frame = 10
    $level.ftime = 100
    $incoming = [NetNode].GetMethod('ApplyMobTraffic',$inst)
    function Send-Row([string]$line) {
        if (!$incoming.Invoke($net,@($line,1,$false,$null,$null))) { throw "Rejected $line" }
    }
    function Read-Frame { $peer.GetMethod('Frame',$static).Invoke($null,@($world.Client)) }
    function Send-Pose([double]$dx,[double]$speed=0,[double]$dy=0,[string]$anim='') {
        $script:frame++
        Send-Row "MOBMOVE|$id,$(252+$dx),$(168+$dy),1,$gen,$anim,$frame,$speed,0"
        Read-Frame
        if ($targets[$mob].Time -ne $frame) { throw "MOVE $frame not applied" }
    }
    function Send-Hit([int]$hp) {
        Send-Row "MOBEVENT|$id,252,168,1,$gen,§hit|$hp"
        Read-Frame
        if ($targets[$mob].Life -ne $hp -or $mob.life -ne $hp) { throw "HIT $hp not applied" }
    }
    function Assert-Step([double]$dx,[string]$name,[double]$dy=0) {
        $trace::X = $trace::Y = [double]::NaN
        $sync.GetMethod('ApplyInterpolatedState',$static).Invoke($null,@($mob))
        $x = $trace::X-252
        $y = $trace::Y-168
        Assert-Motion ([math]::Abs($x-$dx) -lt 1e-6 -and [math]::Abs($y-$dy) -lt 1e-6) "$name expected=($dx,$dy) actual=($x,$y)"
    }
    function Assert-Snaps([string]$expected,[string]$name,[int]$floor=0) {
        $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
        $lines = [Collections.Generic.List[string]]::new()
        $sink = [Action[string]]{param($line) $lines.Add($line)}
        $now = [math]::Max([Diagnostics.Stopwatch]::GetTimestamp(),$perf.GetField('_lastFlush',$static).GetValue($null)) + 6L * [Diagnostics.Stopwatch]::Frequency
        $null = $perf.GetMethod('TryFlush',$static).Invoke($null,@($sink,'Client',$now))
        $line = ($lines | Where-Object { $_ -match ' g=SNAP ' }) -join ' '
        $want = if ($expected) { "[TwinCells.Perf] g=SNAP role=Client $expected floor=$floor down=0 rewrapped=0" } else { '' }
        Assert-Motion ($line -ceq $want) "$name [$line]"
    }

    Send-Row "MOBSTATE|$id,252,168,1,100,100,$gen,walk~0~1,,,$frame,0,0"
    Read-Frame
    $cap = $drawType.GetMethod('GroundStepLimit',$static)
    Assert-Motion ($cap -and $cap.Invoke($null,@(0.0,0.0,$false,$false)) -eq 2.25) 'minimum cap'
    Assert-Motion ($cap -and $cap.Invoke($null,@(80.0,8.0,$false,$true)) -eq 10) 'action limit'
    Send-Pose 24
    Assert-Step 8.25 'error term with zero velocity'
    Send-Pose 32
    Assert-Step 10.25 'eight more pixels add two to the cap'
    Send-Pose -24 -0.125
    Assert-Step -9.75 'signed speed converted to 1.5 px per ftime unit'
    Send-Pose 40 0.5
    Assert-Step 12 'ordinary limit'
    Send-Pose 0.19
    Assert-Step 0 'dead zone'
    Send-Pose 1
    Assert-Step (0.35+1/192) 'no overshoot below base cap'
    Send-Pose 24 0 19
    Assert-Step 0 'vertical mismatch gate'

    $mob.hasGravity = $false
    $alpha = if ($Flyer) { 0.65 } else { 0.20 }
    Send-Pose 20 0 -10
    Assert-Step (20*$alpha) "flyer enabled=$Flyer both axes" (-10*$alpha)
    $trace::Alpha = 0.9
    Assert-Step 18 'higher existing setting survives' -9
    $trace::Alpha = 0.2
    Send-Pose 0 0 245
    Assert-Step 0 'flyer hard placement survives' 245
    $mob.hasGravity = $true
    Send-Pose 0
    Assert-Step 0 'return to origin'
    # Clear all prelude episodes without asserting the count of placements.
    $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
    $sink = [Action[string]]{param($line)}
    $null = $perf.GetMethod('TryFlush',$static).Invoke($null,@($sink,'Client',([Diagnostics.Stopwatch]::GetTimestamp()+6L*[Diagnostics.Stopwatch]::Frequency)))
    # Discard earlier counters. A new episode needs a fresh crossing even across flushes.
    $trace::Ms = 500
    Send-Pose 15 0 0 'walk~0~2'
    Assert-Step 6 'threshold from speed-only animation refresh'
    Assert-Step 6 'same episode'
    Assert-Snaps 'hit=0 attack=0 anim=0 other=1' 'inclusive six, one episode'
    Assert-Step 6 'still over in next PERF window'
    Assert-Snaps '' 'no second count at flush'
    Send-Pose 14
    Assert-Step 5.75 'subthreshold rearm'
    Send-Pose 15 0 0 'run~0~1'
    $trace::Ms = 600
    Assert-Step 6 '100 ms after group change'
    Send-Pose 0
    Assert-Step 0 'rearm animation'
    $trace::Ms = 601
    Send-Pose 15
    Assert-Step 6 'unchanged group at 101 ms'
    Assert-Snaps 'hit=0 attack=0 anim=1 other=1' 'animation window, empty delta not a change'
    Send-Pose 0
    Assert-Step 0 'rearm contact'
    $reason = $sync.GetNestedType('DrawClearReason','NonPublic')
    $sync.GetMethod('ClearDrawOffset',$static).Invoke($null,@($mob,[enum]::Parse($reason,'Contact')))
    $trace::Ms += 100
    Send-Pose 15 0 0 'attack~0~1'
    Assert-Step 6 'contact with animation'
    Send-Pose 0
    Assert-Step 0 'rearm network attack'
    $trace::Ms += 101
    $sync.GetMethod('RegisterClientNetworkAttackExecuted',$static).Invoke($null,@($mob))
    Send-Pose 15
    Assert-Step 6 'network attack start'
    Send-Pose 0
    Assert-Step 0 'rearm sustained attack'
    $trace::Ms += 101
    Send-Pose 15
    Assert-Step 6 'ongoing attack'
    Assert-Snaps 'hit=0 attack=2 anim=0 other=1' 'attack start beats animation, sustained attack expires'
    $sync.GetField('clientActiveNetworkAttackMobs',$static).GetValue($null).Clear()
    $sync.GetField('clientNetworkAttackStartFrame',$static).GetValue($null).Clear()
    Send-Pose 0
    Assert-Step 0 'rearm hit'

    $trace::Ms = 1500
    Send-Hit 94
    Send-Pose 24 0.125 0 'hurt~0~1'
    $received = $targets[$mob].ReceivedFrame
    $level.ftime = $received+5
    $trace::Ms = 1600
    Assert-Step 10 'hit at 100 ms'
    Send-Pose 0
    Assert-Step 0 'rearm inside impulse'
    $trace::Ms = 1601
    Send-Pose 24 0.125
    Assert-Step 10 'wider step remains at 101 ms'
    Assert-Snaps 'hit=1 attack=0 anim=0 other=1' 'hit beats animation, attribution expires before impulse'
    Send-Hit 94
    Send-Pose 8 0.125
    $received = $targets[$mob].ReceivedFrame
    $level.ftime = $received+5
    $trace::Ms = 1699
    # B57: 0.125 cells per fixed step are 1.5 px per ftime unit, and the window after a hit extrapolates like any other pose.
    Assert-Step (10.25*(0.35+10.25/192)) 'prediction inside the window at 199 ms'
    $trace::Ms = 1700
    Assert-Step (10.25*(0.35+10.25/192)) 'the same prediction at 200 ms, equal HP did not renew'
    Assert-Motion ($targets[$mob].ReceivedFrame -eq $received) 'age stamp preserved through correction'
    Send-Pose 24
    Assert-Step 8.25 'ordinary step restored'
    Assert-Snaps 'hit=0 attack=0 anim=0 other=1' 'expired hit is not a new cause'

    # It has fallen through the floor on which the host's enemy stands. Every lift counts, and a warp to a place above the ground does not.
    Send-Pose 0
    Assert-Step 0 'rearm lift'
    $mob.cy = 7; $mob.yr = 0.8
    Assert-Step 0 'lifted above the floor' -18
    Assert-Snaps 'hit=0 attack=0 anim=0 other=1' 'a lift is counted' 1
    $mob.cy = 6; $mob.yr = 1
    Assert-Step 0 'stands again'
    Send-Pose 104 0 0 'blink'
    Assert-Step 104 'a warp lands on the floor' -18
    Assert-Snaps 'hit=0 attack=0 anim=1 other=0' 'a warp is no lift'
    Send-Pose 0 0 0 'walk'
    Assert-Step 0 'back at the start'
    Assert-Snaps '' 'and nothing else'

    # B19 consumes STATE before HIT. A newer unchanged STATE invalidates a
    # delayed, lower HIT. A real loss on STATE followed by the same HP is one event.
    Send-Row "MOBEVENT|$id,252,168,1,$gen,§hit|80"
    $script:frame++
    Send-Row "MOBSTATE|$id,276,168,1,94,100,$gen,walk,,,$frame,0,0"
    Read-Frame
    Assert-Step 8.25 'B19 rejected hit cannot open an impulse'
    $script:frame++
    Send-Row "MOBEVENT|$id,252,168,1,$gen,§hit|89"
    Send-Row "MOBSTATE|$id,276,168,1,89,100,$gen,walk,,,$frame,0,0"
    Read-Frame
    Assert-Step 10 'coalesced authoritative damage still opens one window'
    Send-Pose 40
    Assert-Step 10 'impulse cap even for an error normally capped at 12'
    Send-Pose 24 0 20
    Assert-Step 0 'impulse respects vertical gate'
    Send-Pose 104
    Assert-Motion $targets[$mob].ForcePositionSnap 'real horizontal discontinuity'
    Assert-Step 10 'bounded recoil instead of unlabelled horizontal snap'
    Assert-Motion (!$targets[$mob].ForcePositionSnap) 'softened placement flag consumed once'
    Send-Pose 218
    Assert-Step 218 'magnitude backstop'
    Send-Pose -20
    Assert-Step -20 'previous target also protects the magnitude backstop'
    Send-Pose 0
    Send-Pose 104 0 0 'blink'
    Assert-Step 104 'labelled warp keeps safe landing' -18
    Send-Pose 24 0 0 'walk'
    $mob.hasGravity = $false
    Assert-Step (24*$alpha) 'hit does not change flyer policy'
    $mob.hasGravity = $true

    # A diagonal blink reaches the 24 px animation threshold, but neither axis
    # reaches the landing threshold. Only the label in Accept vetoes softening.
    Send-Pose 0 0 0 walk
    Send-Pose 23 0 8 blink
    Assert-Motion ($targets[$mob].ForcePositionSnap -and !$targets[$mob].ForceVerticalPositionSnap) 'blink without landing'
    Assert-Step 23 'horizontal-only labelled blink'

    # Feed each recorded write back to the replica. Fresh MOVEs to the same X
    # can reflag the live gap on every step, including after the window ends.
    function Assert-Recoil([int]$hp,[int]$gap,[int[]]$positions) {
        $start = $trace::Ms + 250
        $trace::Ms = $start
        Send-Pose 0 0 0 walk
        Send-Hit $hp
        $i = 0
        foreach ($age in 0,34,67,100,134,167,201,234) {
            $trace::Ms = $start + $age
            Send-Pose $gap 0 0 walk
            $previous = ($mob.cx + $mob.xr) * 24
            Assert-Step $positions[$i] "recoil gap=$gap age=$age ms"
            if ($age -eq 201) {
                $step = [math]::Abs($trace::X - $previous)
                Assert-Motion ($step -le 12.000001) "no residual snap gap=$gap step=$step"
            }
            $mob.cx = [math]::Floor($trace::X/24)
            $mob.xr = $trace::X/24 - $mob.cx
            $i++
        }
        $mob.cx = 10
        $mob.xr = 0.5
    }
    Assert-Recoil 88 155 @(10,20,30,40,50,60,72,84)
    Assert-Recoil 87 180 @(180,180,180,180,180,180,180,180)
    Send-Pose 0 0 0 walk
    Send-Hit 86
    Send-Pose 156
    Assert-Step 156 'six steps would still leave exactly 96 px'
    Send-Pose 0
    $trace::Ms += 199
    Send-Pose -105
    Assert-Step -10 'one step left can get below the threshold'
    Send-Pose 0
    Send-Pose -106
    Assert-Step -106 'one step left cannot leave exactly 96 px'
    Send-Pose 0
    Send-Pose 24 0 0 walk

    $trace::Ms += 250
    Send-Row "MOBSTATE|$id,252,168,1,85,100,$gen,run,,,$($frame-1),0,0"
    Read-Frame
    Assert-Motion ($targets[$mob].Life -eq 85 -and $targets[$mob].Time -eq $frame) 'fresh HP on stale pose'
    $trace::Ms += 201
    Assert-Step 8.25 'late fixed step cannot restart stale-pose damage window'
    Send-Hit 79
    Assert-Step 10 'second loss rearms impulse'
    $accept = $drawType.GetMethod('Accept',$static)
    $accept.Invoke($null,@($mob,$gen,($id+1),[double]$frame,79))
    Assert-Step 8.25 'replacement binding does not inherit impulse'
    $draw = $drawType.GetMethod('Find',$static).Invoke($null,@($mob))
    $bytes = $trace::Bytes($draw)
    Assert-Motion ($bytes -eq 0) "20000 correction and event iterations allocated=$bytes"
} finally {
    $env:DCCM_OverridePath_CORE_ROOT,$env:TC_MOB_FLYER_ALPHA,$env:TC_MOB_PREDICTION_DISABLE,$env:TC_MOB_HOST_CLOCK = $saved
}
# The inner setting is read once per process.
if (!$Flyer) {
    $result = & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Flyer 2>&1
    $code = $LASTEXITCODE
    $result | ForEach-Object { Write-Host $_ }
    $script:passed += @($result | Where-Object { $_ -like 'PASS *' }).Count
    $script:failed += @($result | Where-Object { $_ -like 'FAIL *' }).Count
    if ($code -ne 0 -and !($result -like 'FAIL *')) { throw 'Flyer child failed without verdict' }
}
Write-Host "MobConvergence flyer=$Flyer passed=$script:passed failed=$script:failed"
if ($script:failed) { exit 1 }
