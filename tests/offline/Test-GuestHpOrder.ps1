[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Reuse the two isolated peers, native field doubles and actual MOBREG binding from PetDamage.
# Exercise the compiled hook and receiver. Never call into the game's renderer.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-guest-order-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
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
    # Keep the actual queues, receiver, B17 floor and part 19 health postfix. Intercept
    # native phase application to model a cinematic refusal and observe successful retries.
    $probe = Join-Path $private 'GuestOrderProbe.cs'
    @'
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using dc.en;

public static class GuestOrderProbe
{
    static readonly Harmony Hooks = new("TwinCells.Offline.GuestHpOrder");
    public static string Payload = "";
    public static int Calls;
    public static bool Cine;
    public static NetNode.MobRegistryEntry EyeRow(int generation, int owner) =>
        new(56, generation, "Eye|Eye", 252, 168) { BossOwner = owner };
    static bool Boss(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.boss.Behemoth; return false; }
    static bool Phase(string __1, ref bool __result)
    {
        Calls++;
        __result = !Cine;
        if (__result) Payload = __1;
        return false;
    }
    // Same stable-subsequence contract as the elite, death and snapshot prefixes.
    static void Filter(ref IReadOnlyList<NetNode.MobStateSnapshot> states)
    {
        if (states.Count == 2 && states[0].Index == 909)
            states = new[] { states[1] };
    }
    public static void Install(Type ms, Assembly mod)
    {
        const string ns = "DeadCellsMultiplayerMod.Mobs.Bosses.";
        var boss = AccessTools.Method(mod.GetType(ns+"BossSyncHelpers"), "IsBossMob");
        Hooks.Unpatch(boss, HarmonyPatchType.Prefix, "TwinCells.Offline.PetDamage");
        Hooks.Patch(boss, new HarmonyMethod(typeof(GuestOrderProbe), nameof(Boss)));
        Hooks.Patch(AccessTools.Method(mod.GetType(ns+"BossStateSync"), "ApplyBossStateFromPayload"),
            new HarmonyMethod(typeof(GuestOrderProbe), nameof(Phase)));
        Hooks.Patch(AccessTools.Method(ms, "ApplyIncomingHostMobStates"),
            new HarmonyMethod(typeof(GuestOrderProbe), nameof(Filter)),
            new HarmonyMethod(typeof(CoopSyncFixes), "MergeReliableHealth"));
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
    $effects = $checks.GetType('GuestOrderProbe',$true)
    $peer = $checks.GetType('PetDamageChecks',$true)
    $sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $inst = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $incoming = [NetNode].GetMethod('ApplyMobTraffic',$inst)
    $binary = $product.GetType('DeadCellsMultiplayerMod.MobWireBinary',$true).GetMethod('TryBuildMobStatesBinary',$flags)
    $order = $sync.GetNestedType('GuestOrder','Public,NonPublic')
    $script:passed = $script:failed = 0
    function Assert-Order([bool]$ok, [string]$name) {
        if (!$ok) { $script:failed++; Write-Host "FAIL $name"; return }
        $script:passed++
        Write-Host "PASS $name"
    }
    function Start-GuestWorld([type]$actorType = [dc.en.mob.Zombie]) {
        $script:world = $peer.GetMethod('NewWorld',$flags).Invoke($null,@($null,$null))
        $script:mob = $world.Replica
        $script:net = $world.Client.Net
        $script:id = $world.NetId
        if ($actorType -ne [dc.en.mob.Zombie]) {
            $script:mob = $peer.GetMethod('NewMob',$flags).Invoke($null,@($actorType,$world.Client,$world.Client.TeamMob,10,6))
            $null = $sync.GetMethod('TryRebindTrackedMobSyncIdLocked',$flags).Invoke($null,@($mob,$id))
        }
        $script:gen = $sync.GetField('s_levelIdentityToken',$flags).GetValue($null)
        $script:targets = $sync.GetField('clientMobTargets',$flags).GetValue($null)
        $net.ClearMobSyncQueues()
    }
    function Send-Row([string]$line) {
        if (!$incoming.Invoke($net,@($line,1,$false,$null,$null))) { throw "Rejected $line" }
    }
    function Send-State([int]$hp, [int]$time=10, [string]$meta='', [int]$key=$id, [string]$kind='') {
        Send-Row "MOBSTATE|$key,252,168,1,$hp,100,$gen,old,$kind,$meta,$time,0,0"
    }
    function Send-Hit([int]$hp, [int]$key=$id, [string]$kind='') {
        Send-Row "MOBEVENT|$key,252,168,1,$gen,${kind}§hit|$hp"
    }
    function Read-Frame {
        $peer.GetMethod('Frame',$flags).Invoke($null,@($world.Client))
    }
    function Test-Health([int]$hp) {
        return $mob.life -eq $hp -and $targets[$mob].Life -eq $hp
    }
    function Read-Ordinal([int]$key=$id) {
        if (!$order) { return -1L }
        return $order.GetField('ById',$flags).GetValue($null)[$key].Item1
    }
    function Read-OrderCounters {
        $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
        $lines = [Collections.Generic.List[string]]::new()
        $sink = [Action[string]]{param($line) $lines.Add($line)}
        $now = [Math]::Max([Diagnostics.Stopwatch]::GetTimestamp(),$perf.GetField('_lastFlush',$flags).GetValue($null)) + 6L * [Diagnostics.Stopwatch]::Frequency
        $null = $perf.GetMethod('TryFlush',$flags).Invoke($null,@($sink,'Client',$now))
        $result = ($lines | Where-Object { $_ -match ' g=MOB_ORDER ' }) -join ' '
        Write-Host $result
        return $result
    }
    $peer.GetMethod('Install',$flags).Invoke($null,$null)
    $effects::Install($sync,$product)
    Start-GuestWorld
    Send-Hit 70
    Send-State 60
    Read-Frame
    Assert-Order (Test-Health 60) 'older higher hit cannot raise native or cached HP'
    Send-Hit 40
    $row = [NetNode+MobStateSnapshot]::new($id,252,168,1,77,100,'','','',$gen,11,0,0)
    $arguments = @([NetNode+MobStateSnapshot[]]@($row),$null)
    if (!$binary.Invoke($null,$arguments)) { throw 'binary encode failed' }
    Send-Row ('MOBSTATE2|' + [Convert]::ToBase64String($arguments[1]))
    Read-Frame
    Assert-Order (Test-Health 77) 'later binary state can heal past an earlier hit'
    Send-State 50 12
    Send-Hit 67
    Read-Frame
    Assert-Order (Test-Health 67) 'newer hit may raise HP'
    Send-State 58 13
    Send-Hit 44
    Read-Frame
    Assert-Order (Test-Health 44) 'newer hit may lower HP'
    Send-State 90 14 '' 909
    Send-Hit 20
    Send-State 80 14
    Read-Frame
    Assert-Order (Test-Health 80) 'filtered prefix preserves the surviving admission'
    Assert-Order ((Read-Ordinal) -eq 11) 'one shared ordinal across both encodings and hits'
    # Reverse dispatch deliberately: the old state matches clientLastReportedMobLife.
    # Part 19 must not merge it back after the hit has installed the lower HP.
    Send-State 80 15
    Send-Hit 37
    $sync.GetMethod('ConsumeIncomingMobHits',$flags).Invoke($null,@($net))
    Read-Frame
    Assert-Order ((Test-Health 37) -and $targets[$mob].Time -eq 15) 'old HP suppressed through postfix, fresh pose retained'
    Send-Hit 61
    $sync.GetMethod('TryRebindTrackedMobSyncIdLocked',$flags).Invoke($null,@($mob,$id))
    Assert-Order ((Read-Ordinal) -eq 13) 'same binding refresh preserves the watermark'
    Read-Frame
    Assert-Order ((Read-OrderCounters) -match 'hpOrderSkips=4 stalePoseMeta=0$') 'counter includes three stale hits and one stale state'
    Send-Hit 5
    $net.ClearMobSyncQueues()
    Send-State 88 15
    Read-Frame
    Assert-Order ((Test-Health 88) -and (Read-Ordinal) -eq 1) 'wire cut drops pending work and restarts the link'
    Send-State 83 16
    $net.GetType().GetMethod('ClearOrderedWorldReceiveLocked',$inst).Invoke($net,$null)
    Send-Hit 92
    Read-Frame
    Assert-Order ((Test-Health 92) -and (Read-Ordinal) -eq 1) 'world marker also restarts with a hit'
    $sync.GetMethod('ResetMobTrackingLocked',$flags).Invoke($null,@('guest-order'))
    Assert-Order ($order -and !$order.GetField('ById',$flags).GetValue($null).Count) 'tracking reset clears both ledgers'

    Start-GuestWorld ([dc.en.mob.boss.Behemoth])
    Send-State 90
    Read-Frame
    Send-Row "MOBMOVE|$id,267,168,-1,$gen,new,40,2,1"
    Read-Frame
    $effects::Calls = 0
    Send-State 79 20 'bp:2'
    Send-State 78 21
    Read-Frame
    $target = $targets[$mob]
    Assert-Order ((Test-Health 78) -and $target.X -eq 267 -and $target.Time -eq 40 -and $target.Dir -eq -1 -and
        $target.Dx -eq 2 -and $target.AnimPayload -ceq 'new') 'stale keyframe keeps move and animation'
    Assert-Order ($effects::Payload -ceq 'bp:2' -and $target.StatePayload -ceq 'bp:2') 'folded boss phase reaches cache and actor'
    Send-State 76 22 'bp:2'
    Read-Frame
    Assert-Order ($effects::Calls -eq 1) 'same phase is deduplicated'
    $effects::Cine = $true
    Send-State 74 23 'bp:3'
    Read-Frame
    Assert-Order ($effects::Calls -eq 2 -and $effects::Payload -ceq 'bp:2') 'cinematic defers phase'
    $effects::Cine = $false
    Send-State 73 24 'bp:3'
    Read-Frame
    Assert-Order ($effects::Calls -eq 3 -and $effects::Payload -ceq 'bp:3') 'next keyframe retries deferred phase'
    Send-State 72 25 '~'
    Read-Frame
    Assert-Order ($effects::Calls -eq 4 -and $effects::Payload -ceq '' -and $targets[$mob].StatePayload -ceq '') 'explicit clear survives stale pose'
    $mob.isOnScreen = $false
    $mob.isOutOfGame = $true
    Send-State 70 26 'bp:4'
    Read-Frame
    Assert-Order ($effects::Calls -eq 4 -and (Test-Health 70)) 'culled actor accepts HP without native affect calls'
    $mob.isOnScreen = $true
    $mob.isOutOfGame = $false
    Send-State 69 27 'bp:4'
    Read-Frame
    Assert-Order ($effects::Calls -eq 5 -and $effects::Payload -ceq 'bp:4') 'wake allows identical phase'
    Assert-Order ((Read-OrderCounters) -match 'hpOrderSkips=0 stalePoseMeta=4$') 'metadata count excludes dedupe, culling and cinematic refusal'
    Send-Hit 0
    Send-State 65 26
    Read-Frame
    Assert-Order (Test-Health 0) 'older zero hit still forces death'

    Start-GuestWorld
    Send-Hit 40
    Send-Row "MOBDIE|1|$id|252|168|$gen|"
    Send-State 86
    Read-Frame
    Assert-Order ($mob.life -eq 0 -and $sync.GetMethod('BirthIsDead',$flags).Invoke($null,@($id))) 'death between hit and state wins'

    # A MOVE records host time even without a target. Drain the later hit first.
    # The delayed state supplies the first pose and phase, but cannot undo the hit.
    $frames = $sync.GetField('clientLastAcceptedHostPositionFrameBySyncId',$flags).GetValue($null)
    $draw = $sync.GetNestedType('ClientMobDraw','Public,NonPublic')
    $findDraw = $draw.GetMethod('Find',$flags)
    $hostFrame = $draw.GetProperty('HostFrame',$inst)
    Start-GuestWorld ([dc.en.mob.boss.Behemoth])
    Send-Row "MOBMOVE|$id,267,168,-1,$gen,new,40,2,1"
    Read-Frame
    Send-State 79 20 'bp:5'
    Send-Hit 37
    $sync.GetMethod('ConsumeIncomingMobHits',$flags).Invoke($null,@($net))
    $missing = !$targets.ContainsKey($mob) -and $frames[$id] -eq 40
    Read-Frame
    $first = $targets[$mob]
    $frameAfterSeed = $frames[$id]
    Send-Row "MOBMOVE|$id,279,171,-1,$gen,run,50,3,1"
    Read-Frame
    $moved = $targets[$mob]
    Assert-Order ($missing -and $frameAfterSeed -eq 40 -and $first.Time -eq 20 -and $first.X -eq 252 -and $first.Y -eq 168 -and
        $first.Dir -eq 1 -and $first.AnimPayload -ceq 'old' -and $first.Life -eq 37 -and
        $first.StatePayload -ceq 'bp:5' -and $effects::Payload -ceq 'bp:5' -and
        $moved.Time -eq 50 -and $moved.X -eq 279 -and $moved.Y -eq 171 -and $moved.Dir -eq -1 -and
        $moved.AnimPayload -ceq 'run' -and (Test-Health 37) -and $moved.StatePayload -ceq 'bp:5') 'stale seed preserves newer hit and enables later moves'

    # Keep one rented batch with its original ordinals to replay it after a newer phase.
    Start-GuestWorld ([dc.en.mob.boss.Behemoth])
    Send-State 90 10
    Read-Frame
    Send-Row "MOBMOVE|$id,279,171,-1,$gen,run,50,3,1"
    Read-Frame
    Send-State 92 21 'bp:6'
    $older = $null
    if (!$net.TryConsumeMobStates([ref]$older)) { throw 'missing earlier state batch' }
    $live = $order.GetField('LiveStates',$flags)
    try {
        Send-State 63 22 'bp:7'
        Read-Frame
        $live.SetValue($null,$older)
        $sync.GetMethod('ApplyIncomingHostMobStates',$flags).Invoke($null,(,$older))
    } finally {
        $live.SetValue($null,$null)
        [NetNode]::ReleaseConsumedList($older)
    }
    $kept = $targets[$mob]
    $keptDraw = $findDraw.Invoke($null,@($mob))
    Assert-Order ((Test-Health 63) -and $kept.StatePayload -ceq 'bp:7' -and $effects::Payload -ceq 'bp:7' -and
        $kept.X -eq 279 -and $kept.Y -eq 171 -and $kept.Time -eq 50 -and $kept.Dir -eq -1 -and
        $kept.Dx -eq 3 -and $kept.Dy -eq 1 -and $kept.AnimPayload -ceq 'run' -and
        $null -ne $keptDraw -and $hostFrame.GetValue($keptDraw) -eq 50) 'stale states keep existing move and apply only newer HP and phase'

    # Leave a real binding behind when dropping the target, so omitting Forget is observable.
    Start-GuestWorld
    Send-State 90 40
    Read-Frame
    $binding = $findDraw.Invoke($null,@($mob))
    $removed = $targets.Remove($mob)
    Send-State 80 20
    Read-Frame
    $forgot = $targets.ContainsKey($mob) -and $null -eq $findDraw.Invoke($null,@($mob))
    Send-State 70 50
    Read-Frame
    $fresh = $findDraw.Invoke($null,@($mob))
    Assert-Order ($removed -and $null -ne $binding -and $hostFrame.GetValue($binding) -eq 40 -and $forgot -and
        $null -ne $fresh -and $hostFrame.GetValue($fresh) -eq 50) 'draw forgets stale seed and accepts fresh state'

    $fieldsOn = $peer.GetMethod('FieldsOn',$flags)
    $fieldsOn.Invoke($null,@([dc.en.mob.Boss],'ready'))
    $fieldsOn.Invoke($null,@([dc.en.mob.boss.Giant],'eye hands'))
    $fieldsOn.Invoke($null,@([dc.en.mob.boss.giant.Eye],'giant'))
    $roster = $sync.GetNestedType('BossPartRoster','Public,NonPublic')
    foreach ($case in 'before','after','cut','delta','move') {
        $after = $case -eq 'after'
        Start-GuestWorld ([dc.en.mob.boss.Giant])
        $mob.initDone = $false # his eye is still to come
        $null = $roster.GetMethod('Receive',$flags).Invoke($null,@($net,$effects::EyeRow($gen,$id)))
        if ($case -eq 'before') { Send-Hit 42 56 'Eye|Eye' }
        Send-State 63 10 '~' 56 'Eye|Eye'
        if ($after) { Send-Hit 71 56 'Eye|Eye' }
        Read-Frame
        $pending = $sync.GetField('s_deferredOwnedReplicas',$flags).GetValue($null)
        $held = $pending[56].LatestState.Life -eq 63
        if ($case -ne 'move') { Assert-Order $held "Eye waits for owner, $case" }
        if ($case -eq 'delta') {
            Send-State 54 11 '' 56 'Eye|Eye'
            Read-Frame
            Assert-Order ($pending[56].LatestState.StatePayload -ceq '~') 'held delta retains explicit clear'
        }
        $eye = $peer.GetMethod('NewMob',$flags).Invoke($null,@([dc.en.mob.boss.giant.Eye],$world.Client,$world.Client.TeamMob,10,6))
        $eye.giant = $mob
        $mob.eye = $eye
        $eye.initDone = $mob.initDone = $true
        if ($case -eq 'move') {
            # OwnerBindingsReady binds Eye before MOVE, then retry replays the held state.
            $roster.GetMethod('OwnerChanged',$flags).Invoke($null,$null)
            Send-Row "MOBMOVE|56,267,168,-1,$gen,new,40,2,1"
            Read-Frame
            Assert-Order ($held -and !$pending.Count -and $frames[56] -eq 40 -and $targets.ContainsKey($eye) -and
                $targets[$eye].Time -eq 10 -and $targets[$eye].X -eq 252 -and $targets[$eye].Life -eq 63 -and
                $eye.life -eq 63 -and (Read-Ordinal 56) -eq 1) 'deferred Eye retry creates target behind newer move'
            continue
        }
        if ($case -eq 'cut') {
            $net.ClearMobSyncQueues()
            $roster.GetMethod('OwnerChanged',$flags).Invoke($null,$null)
            Read-Frame
            Assert-Order ($eye.life -eq 100 -and !$pending.Count) "epoch cut before owner materialization, life=$($eye.life)"
            continue
        }
        $sync.GetField('s_nextOwnedReplicaRetry',$flags).SetValue($null,0L)
        $sync.GetMethod('RetryDeferredOwnedReplicas',$flags).Invoke($null,@($net))
        $expected = if ($after) { 71 } elseif ($case -eq 'delta') { 54 } else { 63 }
        Assert-Order (!$pending.Count -and $eye.life -eq $expected -and $targets[$eye].Life -eq $expected) "Eye final HP=$expected actual=$($eye.life)"
        Assert-Order ((Read-Ordinal 56) -eq 2) 'owner retry keeps the original ordinal'
        if ($case -eq 'delta') {
            Assert-Order ($order -and $order.GetField('ById',$flags).GetValue($null)[56].Item2 -eq 1) 'held metadata keeps the earlier explicit ordinal'
        }
    }
    if ($script:failed) { throw "GuestHpOrder failures=$script:failed passed=$script:passed" }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
}
Write-Host "GuestHpOrder PASS checks=$script:passed"
