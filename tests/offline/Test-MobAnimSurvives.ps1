[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Two isolated managed peers. PetDamage supplies the native fields, MOBREG binding
# and line transport. Use the built send, queue prefix, receive and animation cache.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-anim-').FullName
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
    $probe = Join-Path $private 'MobAnimProbe.cs'
    @'
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.libs.heaps.slib;
using HarmonyLib;

public static class MobAnimProbe
{
    static readonly AnimManager Manager = (AnimManager)RuntimeHelpers.GetUninitializedObject(typeof(AnimManager));
    public static int Plays;
    public static string Group = "";
    static bool Animator(ref AnimManager __result) { __result = Manager; return false; }
    static bool Text(string __0, ref dc.String __result)
    {
        Group = __0;
        __result = (dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
        return false;
    }
    static bool Play(ref AnimManager __result) { Plays++; __result = Manager; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Empty(ref string __result) { __result = ""; return false; }
    static bool Skip() => false;

    public static void Install(Type sync)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var hooks = new Harmony("TwinCells.Offline.MobAnimSurvives");
        void Stub(Type t, string method, string prefix) =>
            hooks.Patch(t.GetMethod(method, any)!, new HarmonyMethod(typeof(MobAnimProbe), prefix));
        Stub(sync, "BuildHostMobStatePayload", nameof(Empty));
        Stub(sync, "HasValidLivingPlayerCombatTarget", nameof(Yes));
        Stub(sync, "SpriteHasAnimGroup", nameof(Yes));
        Stub(typeof(HSprite), "get__animManager", nameof(Animator));
        // The one-shot has finished by the next frame. There is no matching
        // group left on the sprite to mask a second play call.
        Stub(typeof(HSprite), "get_groupName", nameof(Skip));
        Stub(typeof(AnimManager), "get_stack", nameof(Skip));
        Stub(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Text));
        Stub(typeof(AnimManager), "play", nameof(Play));
        Stub(typeof(AnimManager), "loop", nameof(Skip));
        var hub = sync.Assembly.GetType("TwinCells.Platform.HookHub", true)!;
        var network = Enum.Parse(sync.Assembly.GetType("TwinCells.Platform.ModuleId", true)!, "Network");
        hub.GetMethod("Begin", any)!.Invoke(null, new[]{network});
        MobMoveQueuePatch.Install();
        hub.GetMethod("Commit", any)!.Invoke(null, new[]{network});
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -AsPartsFixture -Sources @($source,$probe,"$PSScriptRoot/fixtures/Move2Wire.cs") -References ($refs + $proxy + $dll)
    $effects = $checks.GetType('MobAnimProbe',$true)
    $peer = $checks.GetType('PetDamageChecks',$true)
    $sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $null = $peer.GetMethod('Install',$flags).Invoke($null,$null)
    $null = $peer.GetMethod('FieldsOn',$flags).Invoke($null,@([dc.Entity],'dx dy bdx bdy'))
    $effects::Install($sync)
    $world = $peer.GetMethod('NewWorld',$flags).Invoke($null,@($null,$null))
    $id = $world.NetId
    $generation = $sync.GetField('s_levelIdentityToken',$flags).GetValue($null)
    $guest = $world.Client.Net
    # These peers have no part 19. The gate double binds MOBMOVE2 rows to the floor and generation of this world.
    $checks.GetType('Move2Wire',$true)::OpenGate(1,$generation)
    $prepare = $guest.GetType().GetMethod('TryPrepareMobMove',[Reflection.BindingFlags]'Instance,NonPublic')
    function Send-Rows([NetNode+MobMoveSnapshot]$move) {
        $named = @($move,1)
        if (!$prepare.Invoke($world.Host.Net,$named)) { throw "unnamed animation $($move.AnimPayload)" }
        $world.Host.Net.SendMobMoves([NetNode+MobMoveSnapshot[]]@($named[0]))
    }
    $world.Replica.spr = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.heaps.slib.HSprite])
    $windup = 'windup~0~1'
    $run = 'run~1~1.25'
    $script:passed = $script:failed = 0
    function Assert-MobAnim([bool]$ok, [string]$name) {
        if (!$ok) { $script:failed++; Write-Host "FAIL $name"; return }
        $script:passed++
        Write-Host "PASS $name"
    }
    function Send-Move([double]$time, [string]$anim, [int]$index=$id) {
        Send-Rows ([NetNode+MobMoveSnapshot]::new($index,250+$time,168,-1,$anim,$generation,$time,0.25,-0.5))
    }
    function Receive-Moves {
        $null = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Host,$world.Client))
        $rows = $null
        if (!$guest.TryConsumeMobMoves([ref]$rows)) { throw 'Empty move queue' }
        return $rows
    }

    $rejected = [MobMoveQueuePatch]::ReorderedUpdatesRejected
    Send-Move 11 $windup
    Send-Move 12 ''
    Send-Move 13 ''
    Send-Move 12 $run
    Send-Move 14 '' ($id+1)
    $rows = @(Receive-Moves)
    $first = $rows[0]
    Assert-MobAnim ($rows.Count -eq 2 -and $first.Time -eq 13 -and $first.X -eq 263 -and
        $first.Y -eq 168 -and $first.Dir -eq -1 -and $first.Dx -eq 0.25 -and $first.Dy -eq -0.5 -and
        $first.AnimPayload -ceq $run) 'newest motion with the newest explicit animation'
    Assert-MobAnim ([MobMoveQueuePatch]::ReorderedUpdatesRejected -eq $rejected+1 -and
        !$rows[1].AnimPayload) 'older pose rejected by part 12, keys isolated'
    Send-Move 14 ''
    Assert-MobAnim (!(Receive-Moves).AnimPayload) 'consume ends the carry window'
    Send-Move 16 $windup
    Send-Move 16 $run
    Send-Move 16 ''
    Assert-MobAnim ((Receive-Moves).AnimPayload -ceq $run) 'equal times keep the last explicit change'
    Send-Move 17 $run
    Send-Move 0 ''
    $row = Receive-Moves
    Assert-MobAnim ($row.Time -eq 0 -and $row.AnimPayload -ceq $run) 'untimed arrival inherits animation'
    Send-Move 18 $windup
    $null = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Host,$world.Client))
    $guest.ClearMobSyncQueues()
    Send-Move 19 ''
    Assert-MobAnim (!(Receive-Moves).AnimPayload) 'world cut ends the carry window'

    $active = [Enum]::Parse($sync.GetNestedType('HostMobSyncPriority',[Reflection.BindingFlags]'Public,NonPublic'),'Active')
    function Send-Delta([double]$time, [double]$x, [string]$anim, [switch]$Full) {
        $null = $peer.GetMethod('Use',$flags).Invoke($null,@($world.Host))
        $world.Host.Level.ftime = $time
        $world.HostEnemy.xr = ($x / 24) - $world.HostEnemy.cx
        $delta = [object[]]@($world.HostEnemy,$id,[bool]$Full,$null,$null,$null,$active,$anim)
        if (!$sync.GetMethod('TryBuildHostMobDeltaSnapshot',$flags).Invoke($null,$delta)) { return }
        $null = $sync.GetMethod('RecordHostMobSendFrame',$flags).Invoke($null,@($id))
        if ($delta[3]) {
            $world.Host.Net.SendMobStates([NetNode+MobStateSnapshot[]]@($delta[4]))
            return $delta[4]
        }
        Send-Rows $delta[5]
        Write-Host $world.Host.Sent[-1].Trim()
        return $delta[5]
    }
    function Receive-Target {
        $null = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Host,$world.Client))
        $null = $peer.GetMethod('Frame',$flags).Invoke($null,@($world.Client))
        return $sync.GetField('clientMobTargets',$flags).GetValue($null)[$world.Replica]
    }
    function Show-Anim($target) {
        return $sync.GetMethod('ApplyAnimPayload',$flags).Invoke($null,@($world.Replica,$target.AnimPayload))
    }

    $null = Send-Delta 20 252 $run -Full
    $initial = Receive-Target
    Assert-MobAnim ($initial.AnimPayload -ceq $run) 'reliable baseline bound by MOBREG'
    $change = Send-Delta 21 254 $windup
    $line = $world.Host.Sent[-1]
    Assert-MobAnim ($change -is [NetNode+MobMoveSnapshot] -and $line.StartsWith('MOBMOVE2|') -and
        $change.AnimPayload -ceq $windup) 'a changed animation goes out with its MOBMOVE2 row'
    $world.Host.Sent.RemoveAt($world.Host.Sent.Count-1) # Drop just this unreliable line before the guest reader.
    $idle = Send-Delta 21.1 254 $windup
    $early = Send-Delta 21.5 256 $windup
    Assert-MobAnim ($null -eq $idle -and $null -eq $early) 'no extra sends or early repeat'
    $repeat1 = Send-Delta 22 256 $windup
    $target = Receive-Target
    Assert-MobAnim ($repeat1 -is [NetNode+MobMoveSnapshot] -and $repeat1.AnimPayload -ceq $windup -and
        $target.X -eq 256 -and $target.AnimPayload -ceq $windup) 'one lost MOVE repaired by first due MOVE'
    $played = Show-Anim $target
    $group = $effects::Group
    $repeat2 = Send-Delta 23 258 $windup
    $again = Show-Anim (Receive-Target)
    $plain = Send-Delta 24 260 $windup
    $inherited = Show-Anim (Receive-Target)
    Assert-MobAnim ($repeat2 -is [NetNode+MobMoveSnapshot] -and $repeat2.AnimPayload -ceq $windup -and
        $plain -is [NetNode+MobMoveSnapshot] -and !$plain.AnimPayload) 'exactly two due repeats'
    Assert-MobAnim ($played -and !$again -and !$inherited -and $effects::Plays -eq 1 -and
        $group -ceq 'windup') 'completed one-shot plays once across repeat and blank'
    Send-Move 24.5 $windup
    $null = Show-Anim (Receive-Target)
    $before = $effects::Plays
    Send-Move 24.75 $windup
    $replayed = Show-Anim (Receive-Target)
    Assert-MobAnim (!$replayed -and $before -gt 0 -and $effects::Plays -eq $before) 'separate explicit duplicate does not replay'
    $null = Send-Delta 25 262 $run
    $null = Send-Delta 26 264 $windup
    $r1 = Send-Delta 27 266 $windup
    $r2 = Send-Delta 28 268 $windup
    $last = Send-Delta 29 270 $windup
    $fold = Receive-Target
    Assert-MobAnim ($r1.AnimPayload -ceq $windup -and $r2.AnimPayload -ceq $windup -and
        !$last.AnimPayload -and $fold.AnimPayload -ceq $windup -and $fold.X -eq 270) 'new change replaces and rearms repeats'
    $null = Send-Delta 30 272 $run
    $keyframe = Send-Delta 31 274 $run -Full
    $after = Send-Delta 32 276 $run
    Assert-MobAnim ($keyframe -is [NetNode+MobStateSnapshot] -and $keyframe.AnimPayload -ceq $run -and
        $after -is [NetNode+MobMoveSnapshot] -and !$after.AnimPayload) 'full keyframe stops repeats'
    $null = Send-Delta 33 278 $windup
    $world.HostEnemy.life--
    $hp = Send-Delta 34 280 $windup
    $after = Send-Delta 35 282 $windup
    Assert-MobAnim ($hp -is [NetNode+MobStateSnapshot] -and $hp.AnimPayload -ceq $windup -and
        $after -is [NetNode+MobMoveSnapshot] -and !$after.AnimPayload) 'intervening HP state repairs and stops repeats'
    $null = Receive-Target

    # MOVE can be admitted before a reliable line that was earlier on the wire.
    # A folded pose must not promote the animation's original timestamp.
    foreach ($order in 'between','after','before') {
        $t = $world.Host.Level.ftime + 1
        $start = $world.Host.Sent.Count
        $null = Send-Delta $t 284 $run
        $null = Send-Delta ($t+1) 286 $windup -Full
        $null = Send-Delta ($t+2) 288 $windup
        if ($order -eq 'after') { $world.Host.Sent.Reverse($start+1,2) }
        if ($order -eq 'before') { $world.Host.Sent.Reverse($start,2) }
        $target = Receive-Target
        Assert-MobAnim ($target.Time -eq $t+2 -and $target.X -eq 288 -and $target.Life -eq 99 -and
            $target.AnimPayload -ceq $windup) "newer explicit state wins over carried run ($order)"
    }
    $start = $world.Host.Sent.Count
    $null = Send-Delta 50 290 $windup -Full
    $null = Send-Delta 51 292 $run
    Send-Move 52 ''
    $world.Host.Sent.Reverse($start,3)
    # Deliver the two moves in time order, followed by the older keyframe.
    $world.Host.Sent.Reverse($start,2)
    $target = Receive-Target
    Assert-MobAnim ($target.Time -eq 52 -and $target.AnimPayload -ceq $run) 'older state cannot erase newer folded animation'

    $null = Send-Delta 56 294 $windup -Full
    $target = Receive-Target
    # The fold keeps the time of the change. The game thread compares it with the animation it has applied last.
    Send-Move 55 $run
    Send-Move 57 ''
    $after = Receive-Target
    Assert-MobAnim ($target.Time -eq 56 -and $target.AnimPayload -ceq $windup -and
        $after.Time -eq 57 -and $after.AnimPayload -ceq $windup) 'late move cannot carry over a drained explicit state'
    Send-Move 58 $run
    $prior = Receive-Target
    Send-Move 57.5 $windup
    Send-Move 59 ''
    $after = Receive-Target
    Assert-MobAnim ($prior.Time -eq 58 -and $prior.AnimPayload -ceq $run -and
        $after.Time -eq 59 -and $after.AnimPayload -ceq $run) 'late M57.5 cannot carry over drained M58 into M59'

    # The FIFO marker of a restart comes after the reader cut. It must not discard the new world's pending MOVE.
    $inst = [Reflection.BindingFlags]'Instance,NonPublic'
    Send-Move 59.5 $windup
    $null = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Host,$world.Client))
    $guest.GetType().GetMethod('FinishReceiveRestart',$inst).Invoke($guest,$null)
    Send-Move 59.75 ''
    $row = Receive-Moves
    Assert-MobAnim ($row.Time -eq 59.75 -and $row.AnimPayload -ceq $windup) 'ordered world marker keeps the pending pose and animation'

    # Steam: MOVE is unreliable. It can be applied before a retransmitted reliable STATE.
    # Keep the newer pose, but not at the price of the animation that only the STATE carried.
    function Send-State([double]$time, [string]$anim, [int]$life=97) {
        $state = [NetNode+MobStateSnapshot]::new($id,250+$time,168,-1,$life,100,$anim,'','',$generation,$time,0.25,-0.5)
        $world.Host.Net.SendMobStates([NetNode+MobStateSnapshot[]]@($state))
    }
    $null = Send-Delta 60 298 $run -Full
    $null = Receive-Target
    Send-Move 63 ''
    $moved = Receive-Target
    Send-State 62 $windup
    $late = Receive-Target
    Assert-MobAnim ($moved.AnimPayload -ceq $run -and $moved.X -eq 313 -and $late.X -eq 313 -and $late.Time -eq 63 -and
        $late.Dx -eq $moved.Dx -and $late.ReceivedFrame -eq $moved.ReceivedFrame -and $late.Life -eq 97 -and
        $late.AnimPayload -ceq $windup) 'late state gives its animation and health without moving the mob back'
    Send-Move 64 ''
    $target = Receive-Target
    Assert-MobAnim ($target.Time -eq 64 -and $target.AnimPayload -ceq $windup) 'next blank move keeps the recovered animation'
    Send-State 61.5 $run
    Assert-MobAnim ((Receive-Target).AnimPayload -ceq $windup) 'state older than the recovered animation is ignored'
    Send-Move 67 $run
    $null = Receive-Target
    Send-State 66 $windup
    $target = Receive-Target
    Assert-MobAnim ($target.Time -eq 67 -and $target.AnimPayload -ceq $run) 'late state cannot replace a newer explicit animation'
    Send-Move 69 ''
    $null = Receive-Target
    Send-State 68 ''
    Assert-MobAnim ((Receive-Target).AnimPayload -ceq $run) 'late state without animation keeps the current one'
    # Two retransmitted states drain together. The newest has no animation and inherits the one from 71,
    # which is older than the explicit animation applied at 72.
    Send-Move 72 $run
    $null = Receive-Target
    Send-Move 75 ''
    $null = Receive-Target
    Send-State 71 $windup
    Send-State 74 ''
    Assert-MobAnim ((Receive-Target).AnimPayload -ceq $run) 'inherited animation keeps its own host frame'
    Send-Move 79 ''
    $null = Receive-Target
    Send-State 76 $windup
    Send-State 78 ''
    Assert-MobAnim ((Receive-Target).AnimPayload -ceq $windup) 'newer inherited animation is recovered'
    Send-Move 82 $run
    $null = Receive-Target
    Send-State 81 $windup
    Send-State 84 ''
    $target = Receive-Target
    Assert-MobAnim ($target.Time -eq 84 -and $target.X -eq 334 -and $target.AnimPayload -ceq $run) 'fresh state does not inherit an older animation'
    # The reader folds two undrained moves. The pose is from 93, its animation is still the one from 90.
    Send-Move 90 $run
    Send-Move 93 ''
    $folded = Receive-Target
    Send-State 92 $windup
    $target = Receive-Target
    Assert-MobAnim ($folded.Time -eq 93 -and $folded.AnimPayload -ceq $run -and $target.Time -eq 93 -and
        $target.AnimPayload -ceq $windup) 'late state replaces the older animation of a folded move'
    Send-Move 96 $run
    Send-Move 97 ''
    Send-Move 98 ''
    $null = Receive-Target
    Send-State 97.5 $windup
    Send-State 99 ''
    $target = Receive-Target
    Assert-MobAnim ($target.Time -eq 99 -and $target.AnimPayload -ceq $windup) 'fresh state inherits an animation newer than a folded one'
    Send-Move 102 $run
    Send-Move 104 ''
    $null = Receive-Target
    Send-State 101 $windup
    Assert-MobAnim ((Receive-Target).AnimPayload -ceq $run) 'late state cannot replace the newer animation of a folded move'

    # Part 12 decides only about the pose. The newest explicit animation stays in both cases.
    # Remove the prefix last, as with TC_NETWORK_DISABLE.
    foreach ($mode in 'on','off') {
        if ($mode -eq 'off') {
            $hub = $product.GetType('TwinCells.Platform.HookHub',$true)
            $network = [Enum]::Parse($product.GetType('TwinCells.Platform.ModuleId',$true),'Network')
            $rollback = $hub.GetMethod('Rollback',$flags).Invoke($null,@($network))
            if (!$rollback.Complete -or $rollback.Done -ne 1) { throw $rollback.Text }
        }
        $guest.ClearMobSyncQueues()
        Send-Move 60 $run
        Send-Move 64 ''
        Send-Move 63 $windup
        $state = [NetNode+MobStateSnapshot]::new($id,296,168,-1,99,100,$run,'','',$generation,62,0,0)
        $world.Host.Net.SendMobStates([NetNode+MobStateSnapshot[]]@($state))
        $row = Receive-Moves
        if ($mode -eq 'on') {
            Assert-MobAnim ($row.Time -eq 64 -and $row.AnimPayload -ceq $windup) 'part 12 on keeps the newer pose with the newer animation'
        } else {
            Assert-MobAnim ($row.Time -eq 63 -and $row.AnimPayload -ceq $windup) 'part 12 off keeps accepted explicit animation after state'
        }
    }
    if ($script:failed) { throw "MobAnimSurvives failures=$script:failed passed=$script:passed" }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $dir = Get-Item -LiteralPath $private
    if ($dir.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$dir.Name.StartsWith('tc-mob-anim-') -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected fixture directory $private"
    }
    Remove-Item -LiteralPath $dir.FullName -Force -Recurse
}
Write-Host "MobAnimSurvives PASS checks=$script:passed"
