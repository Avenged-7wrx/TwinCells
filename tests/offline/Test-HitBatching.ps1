# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$Limit)
# Run each switch value in a fresh process. The mod reads inner settings once.
$ErrorActionPreference = 'Stop'
if (!$Limit) {
    if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $PSScriptRoot '../../build/local.json') | ConvertFrom-Json).RefDir }
    $failures = $cases = 0
    foreach ($value in 'off','1','3000') {
        $log = & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Limit $value
        $code = $LASTEXITCODE
        $log | ForEach-Object { Write-Host $_ }
        if ($log[-1] -notmatch '^cases=(\d+) failures=(\d+)') { throw "Incomplete run, limit=$value" }
        $cases += [int]$Matches[1]
        $failures += [int]$Matches[2]
        if ($code -and [int]$Matches[2] -eq 0) { throw "Unexpected exit $code" }
    }
    Write-Host "HitBatching cases=$cases failures=$failures"
    exit [int]($failures -ne 0)
}
$env:TC_HELD_HIT_MAX_MS = if ($Limit -ne 'off') { $Limit }
$env:DCCM_MOB_SYNC_TRACE = $null
$env:DCCM_MOB_WIRE_TEXT = '1'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$private = [IO.Directory]::CreateTempSubdirectory('tc-hits-').FullName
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
# PetDamage supplies two independent registries, native field doubles and the capture below SendLineSafe.
$source = Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs'
$probe = Join-Path $private 'HitCosts.cs'
@'
using System;
using System.Collections.Generic;
using System.Reflection;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
public static class HitCosts
{
    // The only native branch observation we fake is which level the hero now owns.
    public static dc.pr.Level Branch = null!;
    public static object Registry = null!;
    public static bool Nested;
    public static bool Active(ref dc.pr.Level __result) { __result = Branch; return false; }
    public static bool GameClass(ref dc.pr._Game __result)
    {
        __result = (dc.pr._Game)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(dc.pr._Game));
        return false;
    }
    public static bool NoGame(ref dc.pr.Game __result) { __result = null!; return false; }
    public static void WatchSend() => Nested |= System.Threading.Monitor.IsEntered(Registry);
    // One recorded strike of any enemy, as the damage hook leaves it.
    public static void Record(dc.en.Mob owner, int id, int gen, double x, double y, string type, int damage, string? source) =>
        GuestStrikes.Record(owner, id, gen, x, y, type, new StrikeTerms(damage, 0, 0, 0, 1, source), 0, null);
    public static bool Strike(NetNode net, int id, int gen, string type, int seq) =>
        net.SendCombatRow(new(id, 5.25, -2.5, 1, NetNode.HitEvent.Strike((uint)seq, new(5,0,0,0,1)), type, gen));
    public static bool Admit(NetNode net, string line, int sender, ulong wire)
    {
        var payload = new NetNode.DecodedMobTraffic { Wire = wire };
        if (!NetNode.TryParseCombatEvents(line.AsSpan("MOBEVENT|".Length), net.IsHost, sender, out payload.Hits, out payload.Attacks)) return false;
        return net.ApplyMobTraffic(line, net.IsHost ? sender : null, net.IsHost, out _, payload);
    }
    public static long MeasureAges(Type counters)
    {
        var record = counters.GetMethod("RecordSent", BindingFlags.Static | BindingFlags.NonPublic)?.CreateDelegate<Action<long>>();
        if (record == null) return -1;
        void Edges()
        {
            for (int i = 0; i < 256; i++)
                for (int ms = 1000; ms <= 8000; ms *= 2)
                {
                    record(ms);
                    record(ms + 1);
                }
        }
        Edges();
        long start = GC.GetAllocatedBytesForCurrentThread();
        Edges();
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
    // Exclude the immutable output string handed to the transport. Exercise both
    // borrowed record forms, ticket reads, appends, clears and idle frame guards.
    public static long Measure(Type sync, NetNode client, NetNode server, int gen)
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var node = typeof(NetNode);
        var clear = node.GetMethod("DiscardMobHits",all)!.CreateDelegate<Action<NetNode>>();
        var flush = node.GetMethod("FlushMobHits",all)!.CreateDelegate<Action<NetNode>>();
        void Frame()
        {
            for (int i=1; i<=16; i++)
            {
                client.SendCombatRow(new(i, 1.25, -2.5, 1, NetNode.HitEvent.Strike((uint)i, new(i,1u<<30,3,-1000,1,"C")), "Z|Z", gen));
                server.SendCombatRow(new(i, 1.25, -2.5, 1, NetNode.HitEvent.Verdict(2, (uint)i, HitOutcome.Hit, i, 3, 100-i, 10240), "Z|Z", gen));
            }
            clear(client); clear(server);
            flush(client); flush(server);
        }
        for (int i=0; i<128; ++i) Frame();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<256; ++i) Frame();
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
$checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll) -AsPartsFixture
$peer = $checks.GetType('PetDamageChecks',$true)
$sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
$static = [Reflection.BindingFlags]'Static,Public,NonPublic'
$inst = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$cases = $failures = 0
function Assert-Hit([bool]$ok, [string]$name) {
    $script:cases++
    if ($ok) { Write-Host "PASS $Limit $name" }
    else { $script:failures++; Write-Host "FAIL $Limit $name" }
}
function Invoke-Mob([string]$name,[object[]]$values) {
    $sync.GetMethod($name,$static).Invoke($null,$values)
}
function Set-Ticket($seat,[long]$epoch=1) {
    $table = [CoopSyncFixes].GetField('WireStates',$static).GetValue($null)
    $state = $table.GetOrCreateValue($seat.Net)
    $auth = [Activator]::CreateInstance([CoopSyncFixes].GetNestedType('WireAuthority','NonPublic'),$true)
    $auth.RunNonce = 'a' * 32
    $auth.Generation = $gen
    $auth.Epoch = $epoch
    $auth.Floor = 1
    $auth.Level = 'PrisonCourtyard'
    $auth.Seed = 123.0
    if ($seat.Host) { $state.Host = $auth }
    else {
        $state.Expected = $auth
        $state.ClientTicket = [Activator]::CreateInstance([CoopSyncFixes].GetNestedType('WireTicket','NonPublic'),
            @($auth.RunNonce,$epoch,$gen,1,('b' * 32)))
        $state.ClientTicket.Index = [ulong]$epoch
        $state.ClientTicket.Transfer = $epoch
        [NetNode].GetField('_clientBaselineReceived',$inst).SetValue($seat.Net,1)
        $context = [CoopSyncFixes].GetField('ClientConnections',$static).GetValue($null).GetOrCreateValue($seat.Net)
        $context.Nonce = $state.ClientTicket.ConnectionNonce
        $state.ClientOpen = $true
    }
}
function Start-World {
    $script:w = $peer.GetMethod('NewWorld',$static).Invoke($null,@($null,$null))
    $script:id = $w.NetId
    $script:gen = $sync.GetField('s_levelIdentityToken',$static).GetValue($null)
    $script:net = $w.Client.Net
    Set-Ticket $w.Client
    Set-Ticket $w.Host
}
function Send-Damage($seat,$mob,[double]$amount) {
    $attack = $peer.GetMethod('CreateFromHero',$static).Invoke($null,@($seat.Hero,$amount))
    $peer.GetMethod('Hit',$static).Invoke($null,@($attack,$mob))
}
function Read-Combat([string]$role) {
    $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
    $lines = [Collections.Generic.List[string]]::new()
    $sink = [Action[string]]{param($line) $lines.Add($line)}
    $now = [Math]::Max([Diagnostics.Stopwatch]::GetTimestamp(),$perf.GetField('_lastFlush',$static).GetValue($null)) + 6L * [Diagnostics.Stopwatch]::Frequency
    $null = $perf.GetMethod('TryFlush',$static).Invoke($null,@($sink,$role,$now))
    $line = ($lines | Where-Object { $_ -match ' g=COMBAT ' }) -join ' '
    Write-Host $line
    return $line
}
$costs = $checks.GetType('HitCosts',$true)
function Read-Records($lines) { ,@($peer.GetMethod('Plain',$static,$null,[type[]]@([Collections.Generic.IEnumerable[string]]),$null).Invoke($null,(,[string[]]@($lines)))) }
$peer.GetMethod('Install',$static).Invoke($null,$null)
$sync.GetField('ClientWireIndex',$static).SetValue($null,[CoopSyncFixes].GetMethod('ClientWireIndex',$static).CreateDelegate([Func[NetNode,ulong]]))
Start-World
if ($Limit -eq 'off') {
    $cost = $costs::Measure($sync,$net,$w.Host.Net,$gen)
    Assert-Hit ($cost -eq 0) "8192 buffered rows plus idle flushes, producer bytes=$cost"
    Invoke-Mob QueueInitialMobSync @($w.Replica)
    Invoke-Mob TryMarkMobAffectDirty @($w.Replica)
    $flags = $sync.GetField('clientDirtyFlagsBySyncId',$static).GetValue($null)
    Assert-Hit ($flags[$id] -notmatch 'Affect') 'initial binding and guest affect hook queue visibility only'
    Send-Damage $w.Client $w.Replica 7
    Send-Damage $w.Client $w.Replica 9
    Assert-Hit (!($w.Client.Sent -match 'hit2\|')) 'no eager single-hit writes'
    Invoke-Mob FlushClientDirtyMobQueue @($net)
    $hits = @($w.Client.Sent -match '^MOBEVENT\|')
    Assert-Hit ($hits.Count -eq 1 -and $hits[0] -cmatch "^MOBEVENT\|$id,([^;]+)§hit2\|1\|7\|0\|0\|0\|-\|0\|0\|0\|0\|0\|0;$id,\1§hit2\|2\|9\|0\|0\|0\|-\|0\|0\|0\|0\|0\|0`n\z") "one guest write, both rows in order $hits"
    Assert-Hit (!($w.Client.Sent -match '^MOBSTATE') -and ($w.Client.Sent -match '^MOBDRAW')) 'no guest affect states, DRAW retained'
    $null = $peer.GetMethod('Deliver',$static).Invoke($null,@($w.Client,$w.Host))
    $server = $w.Host.Net
    # Consume first-visibility DRAW before the initial keyframe. Reinterest independently forces full metadata.
    Invoke-Mob ConsumeIncomingMobDraws @($server)
    Invoke-Mob QueueInitialMobSync @($w.HostEnemy)
    Invoke-Mob FlushHostDirtyMobQueue @($server)
    $cache = $sync.GetField('hostLastSentMobStatesBySyncId',$static).GetValue($null)
    Assert-Hit ($cache[$id].Type -eq 'Zombie|Zombie') "typed baseline before delta $($w.Host.Sent)"
    $w.Host.Sent.Clear()
    # Read a protocol 112 guest state from an old peer. It must not install a host affect.
    $receive = [NetNode].GetMethod('ApplyMobTraffic',$inst)
    $accepted = $receive.Invoke($server,@("MOBSTATE|$id,252,168,1,100,100,$gen,,,7,10,0,0",2,$true,$null,$null))
    Invoke-Mob RunHostIncomingFrameConsume @($server)
    $last = $sync.GetField('hostLastAppliedClientAffectPayloadBySyncId',$static).GetValue($null)
    $owned = $sync.GetField('hostClientOwnedAffectIdsByMob',$static).GetValue($null)
    Assert-Hit ($accepted -and $last[$id] -eq '7' -and !$owned.Count) 'old affect line consumed without changing ownership'
    Assert-Hit ($w.HostEnemy.life -eq 84) 'both guest strikes applied exactly once'
    $dirty = $sync.GetField('hostDirtyFlagsBySyncId',$static).GetValue($null)
    Assert-Hit ($dirty[$id].ToString() -eq 'State') 'ordinary hits request a delta'
    Invoke-Mob FlushHostDirtyMobQueue @($server)
    $answers = @($w.Host.Sent -match '^MOBEVENT\|')
    Assert-Hit ($answers.Count -eq 1 -and $answers[0] -cmatch "^MOBEVENT\|$id,([^;]+)§hitres\|2\|1\|hit\|7\|0\|93\|\d+;$id,\1§hitres\|2\|2\|hit\|9\|0\|84\|\d+`n\z") "one host line, one verdict per strike $answers"
    function Read-V4([string]$line) {
        $items = [Collections.Generic.List[NetNode+MobStateSnapshot]]::new()
        $parser = $product.GetType('DeadCellsMultiplayerMod.MobWireBinary',$true).GetMethod('TryParseMobStatesBase64',$static)
        if (!$parser.Invoke($null,@($line.TrimEnd().Substring(10),$items)) -or $items.Count -ne 1) { throw 'expected single v4 state' }
        $items[0]
    }
    $states = @($w.Host.Sent -match '^MOBSTATE2\|')
    $delta = Read-V4 $states[0]
    Assert-Hit ($states.Count -eq 1 -and $delta.Life -eq 84 -and $delta.MaxLife -eq 100 -and $delta.Generation -eq $gen -and
        !$delta.AnimPayload -and !$delta.Type -and !$delta.StatePayload -and $w.Host.Sent[0] -eq $answers[0]) "HP delta after answers, unchanged metadata omitted $states"
    $strike = '|0|0|0|-|0|0|0|0|0|0'
    $null = $costs::Admit($server,"MOBEVENT|$id,252,168,0,$gen,Other|Other§hit2|3|4$strike",2,0)
    Invoke-Mob RunHostIncomingFrameConsume @($server)
    Invoke-Mob FlushHostDirtyMobQueue @($server)
    $repair = Read-V4 (@($w.Host.Sent -match '^MOBSTATE2\|')[-1])
    Assert-Hit ($repair.Life -eq 80 -and $repair.MaxLife -eq 100 -and $repair.Type -match 'Zombie') "stale binding still forces typed repair $repair"
    $w.Host.Sent.Clear()
    $null = $costs::Admit($server,"MOBEVENT|99999,90000,90000,0,$gen,Other§hit2|4|1$strike",2,0)
    Invoke-Mob RunHostIncomingFrameConsume @($server)
    Invoke-Mob FlushHostDirtyMobQueue @($server)
    Assert-Hit ((Read-Combat Host) -match '\bunresolved=1\b' -and ($w.Host.Sent -match "§hitres\|2\|4\|gone\|0\|0\|-\|")) 'only unresolved host hit counted, and answered'
    $w.Host.Sent.Clear()
    Send-Damage $w.Host $w.HostEnemy 2
    Send-Damage $w.Host $w.HostEnemy 3
    $server.SendMobDie($id,252,168,$gen,'Zombie')
    Assert-Hit ($w.Host.Sent.Count -eq 2 -and $w.Host.Sent[0] -match '§hitres\|1\|0\|hit\|2\|0\|78\|\d+;.+§hitres\|1\|0\|hit\|3\|0\|75\|' -and $w.Host.Sent[1] -match '^MOBDIE') 'native host hits before death'
    # The verdict of a killing blow and the death share one frame. LOOT and everything else comes later.
    $w.Host.Sent.Clear()
    $null = $costs::Admit($server,"MOBEVENT|$id,252,168,0,$gen,Zombie|Zombie§hit2|5|500$strike",2,0)
    Invoke-Mob RunHostIncomingFrameConsume @($server)
    Assert-Hit ($w.Host.Sent.Count -ge 2 -and $w.Host.Sent[0] -match '§hitres\|2\|5\|hit\|75\|0\|0\|' -and $w.Host.Sent[1] -match '^MOBDIE') "verdict, then MOBDIE $($w.Host.Sent)"
    Start-World
    foreach ($n in 1,2) { $costs::Record($w.Replica,$n,$gen,1.25,-2.5,'Z|Z',5,"T$n") }
    $net.SendMobEvents([NetNode+MobEventUpdate[]]@([NetNode+MobEventUpdate]::new(1,1,2,1,[string[]]@('attack|x'),'Z',$gen)))
    Assert-Hit ($w.Client.Sent.Count -eq 1 -and $w.Client.Sent[0] -match '§attack') 'strikes without an admitted ring wait'
    Start-World
    Send-Damage $w.Client $w.Replica 1 # opens the ring of this ticket
    foreach ($n in 1,2) { $costs::Record($w.Replica,$n,$gen,1.25,-2.5,'Z|Z',5,"T$n") }
    $net.SendMobEvents([NetNode+MobEventUpdate[]]@([NetNode+MobEventUpdate]::new(1,1,2,1,[string[]]@('attack|x'),'Z',$gen)))
    Assert-Hit ($w.Client.Sent.Count -eq 2 -and $w.Client.Sent[0].EndsWith(";1,1.25,-2.5,1,$gen,Z|Z§hit2|2|5|0|0|0|T1|0|0|0|0|0|0;2,1.25,-2.5,1,$gen,Z|Z§hit2|3|5|0|0|0|T2|0|0|0|0|0|0`n") -and $w.Client.Sent[1] -match '§attack') 'typed sources, terms and coordinates before attack'
    $w.Client.Sent.Clear()
    Send-Damage $w.Client $w.Replica 1
    Set-Ticket $w.Client 2
    Invoke-Mob FlushClientDirtyMobQueue @($net)
    Assert-Hit (!($w.Client.Sent -match 'hit2\|')) 'no retransmission on another epoch'
    $w.Client.Sent.Clear()
    Send-Damage $w.Client $w.Replica 1
    Send-Damage $w.Client $w.Replica 2
    $net.SendLevelId(2,'Ramparts')
    Assert-Hit ($w.Client.Sent.Count -eq 2 -and $w.Client.Sent[0] -match '§hit2\|1\|1\|.*§hit2\|2\|2\|' -and $w.Client.Sent[1] -match '^LEVEL') 'flush before level change, numbers restart with the ticket'
    $w.Client.Sent.Clear()
    Send-Damage $w.Client $w.Replica 1
    Invoke-Mob ResetClientBirthsLocked @()
    Invoke-Mob FlushClientDirtyMobQueue @($net)
    Assert-Hit (!($w.Client.Sent -match 'hit2\|')) 'no replay after registry reset'
    # Each barrier starts with its own single buffered row. In particular, keep the host
    # queue empty so that SendMobStates cannot hide a missing frame flush (or vice versa).
    Start-World
    $server = $w.Host.Net
    $peer.GetMethod('Use',$static).Invoke($null,@($w.Host))
    Invoke-Mob FlushHostDirtyMobQueue @($server)
    function Test-Barrier($seat,[string]$name,[string]$next,[scriptblock]$send) {
        $seat.Sent.Clear()
        if ($seat.Host) { Send-Damage $w.Host $w.HostEnemy 5; $row = '§hitres\|1\|0\|hit\|5\|' }
        else { Send-Damage $w.Client $w.Replica 5; $row = '§hit2\|\d+\|5\|' }
        $buffered = $seat.Sent.Count -eq 0
        & $send
        Assert-Hit ($buffered -and $seat.Sent.Count -eq (1+[int]!!$next) -and
            $seat.Sent[0] -match "^MOBEVENT\|.*$row" -and (!$next -or $seat.Sent[1].StartsWith("$next|"))) "independent flush in $name"
        [NetNode].GetMethod('DiscardMobHits',$inst).Invoke($seat.Net,$null)
    }
    Test-Barrier $w.Host FlushHostDirtyMobQueue '' {
        # Its own state follows the answer. Only the answer has to be written first.
        Invoke-Mob FlushHostDirtyMobQueue @($server)
        if ($w.Host.Sent.Count -eq 2 -and $w.Host.Sent[1].StartsWith('MOBSTATE2|')) { $w.Host.Sent.RemoveAt(1) }
    }
    Test-Barrier $w.Host SendMobStates MOBSTATE2 {
        $server.SendMobStates([NetNode+MobStateSnapshot[]]@([NetNode+MobStateSnapshot]::new($id,252,168,1,95,100,'','Zombie','',$gen)))
    }
    Test-Barrier $w.Host SendMobAttack MOBATTACK { $server.SendMobAttack($id,'strike',$false,$null,252,168,2,1,$gen) }
    Test-Barrier $w.Host SendMobRegistry MOBREG {
        $server.SendMobRegistry($gen,[NetNode+MobRegistryEntry[]]@([NetNode+MobRegistryEntry]::new($id,$gen,'Zombie',252,168)))
    }
    Test-Barrier $w.Host SendExitCommitForRoom EXITCOMMIT {
        [NetNode].GetMethod('SendExitCommitForRoom',$inst).Invoke($server,@(1L,4,5,'PrisonCourtyard','Ramparts',$null))
    }
    $peer.GetMethod('Use',$static).Invoke($null,@($w.Client))
    Test-Barrier $w.Client SendAttack ATK { $net.SendAttack('Sword',0,1) }
    # A line holds 8,192 framed bytes at most. Two-byte signatures reach that long before their character count does.
    Start-World
    $large = 'Ж' * 100
    foreach ($n in 1..60) { if (!$costs::Strike($net,$n,$gen,$large,$n)) { throw "row $n refused" } }
    Invoke-Mob FlushClientDirtyMobQueue @($net)
    $burst = @($w.Client.Sent -match '^MOBEVENT\|')
    $sizes = @($burst | ForEach-Object { [Text.Encoding]::UTF8.GetByteCount($_) + 26 })
    $rows = @($burst | ForEach-Object { $_.Substring(9).TrimEnd() -split ';' } | ForEach-Object { [int]($_ -split ',')[0] })
    $next = [Text.Encoding]::UTF8.GetByteCount(($burst[1].Substring(9) -split ';')[0]) + 1
    Assert-Hit ($burst.Count -eq 2 -and !($sizes -gt 8192) -and $sizes[0] + $next -gt 8192 -and ($rows -join ',') -ceq ((1..60) -join ',')) "60 rows split at row boundaries, framed bytes $sizes"
    foreach ($bad in @(@(0,$gen,'Z'),@(1,0,'Z'),@(1,$gen,''),@(1,$gen,"Z;Z"),@(1,$gen,"Z§Z"),@(1,$gen,("Ж" * 129)))) {
        Assert-Hit (!$costs::Strike($net,$bad[0],$bad[1],$bad[2],1)) "a row that the peer would refuse stays here: id=$($bad[0]) type=$($bad[2].Length)"
    }
}
# Set the original deadline instead of sleeping. Keep the 15 s lifetime and existing constructor.
Start-World
$held = $sync.GetField('s_heldClientHits',$static).GetValue($null)
$count = $sync.GetField('s_heldClientHitCount',$static)
$ctor = $held.GetType().GetElementType().GetConstructors($inst)[0]
$terms = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.StrikeTerms',$true)
function New-Terms([int]$damage) { [Activator]::CreateInstance($terms,[object[]]@($damage,[uint]0,[byte]0,[int16]0,[sbyte]0,$null)) }
function Add-Held([int]$damage,[int]$age) {
    Invoke-Mob HoldClientHit @($net,$w.Replica,$id,(New-Terms $damage),252.0,168.0)
    $index = $count.GetValue($null) - 1
    $held[$index] = $ctor.Invoke(@($net,$w.Replica,$id,(New-Terms $damage),252.0,168.0,([Environment]::TickCount64 + 15000L - $age)))
}
$setting = $product.GetType('TwinCells.Platform.SwitchTable+Combat')
$expected = switch ($Limit) { 'off' {0} '1' {1000} default {3000} }
Assert-Hit ($setting -and $setting.GetField('HeldHitMaxMs',$static).GetValue($null) -eq $expected) "threshold $expected ms"
if ($setting) {
    $expired = $held.GetType().GetElementType().GetMethod('Expired',$inst)
    $sample = $ctor.Invoke(@($net,$w.Replica,$id,(New-Terms 91),252.0,168.0,15000L))
    $edge = if ($expected) { [long]$expected } else { 14999L }
    $boundary = !$expired.Invoke($sample,@($edge)) -and $expired.Invoke($sample,@(($edge+1L)))
}
Assert-Hit ($setting -and $boundary) 'strict cutoff and inclusive legacy deadline'
Add-Held 90 15500
Add-Held 91 10000
Add-Held 92 1500
Add-Held 93 0
Invoke-Mob FlushClientBirthWork @($net)
Invoke-Mob FlushClientDirtyMobQueue @($net)
$rows = @($w.Client.Sent -match '^MOBEVENT\|')
$life = [regex]::Matches(($rows -join ''),'§hit2\|\d+\|(\d+)') | ForEach-Object { $_.Groups[1].Value }
$want = switch ($Limit) { 'off' {'91,92,93'} '1' {'93'} default {'92,93'} }
Assert-Hit (($life -join ',') -ceq $want -and $count.GetValue($null) -eq 0) "release only eligible hits, expected $want got $life"
Assert-Hit ($rows.Count -eq 1) 'one held-hit write'
$sent = @($life).Count
$stats = Read-Combat Client
Assert-Hit ($stats -match "\bheld=4 sentAfterHold=$sent holdAgeMsP50=[0-9.]+ holdAgeMsP95=[0-9.]+ holdAgeMsMax=[0-9.]+ expired=$(4-$sent) dead=0 session=0 unresolved=0\b") 'sent, age and expiry counters'
if ($Limit -eq 'off') {
    Assert-Hit ($stats -match 'holdAgeMsP95=2000 holdAgeMsMax=1[0-4]\d{3}') 'overflow bucket retains actual max'
    Assert-Hit ($stats -match 'sentAfterHoldOver1s=2 sentAfterHoldOver2s=1 sentAfterHoldOver4s=1 sentAfterHoldOver8s=1\b') 'age bands count only submitted hits'
    $combat = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.CombatCounters',$true)
    $age = $combat.GetField('Age',$static).GetValue($null)
    $age.GetType().GetMethod('Observe',$inst).Invoke($age,@(1500.0))
    Assert-Hit ((Read-Combat Client) -match 'holdAgeMsP50=1500 holdAgeMsP95=1500 holdAgeMsMax=1500\b') 'both overflow percentiles clamped to maximum'
    $bytes = $checks.GetType('HitCosts',$true)::MeasureAges($combat)
    $edges = Read-Combat Client
    Assert-Hit ($bytes -eq 0) "2048 held-hit observations after warmup, bytes=$bytes"
    # Both passes submit 256 samples on each cutoff and another 256 one ms above it.
    Assert-Hit ($edges -match 'sentAfterHold=4096 .*sentAfterHoldOver1s=3584 sentAfterHoldOver2s=2560 sentAfterHoldOver4s=1536 sentAfterHoldOver8s=512\b') 'strict cumulative age bands reset every window'
}
Add-Held 94 7000
$sync.GetField('s_retryClientHits',$static).SetValue($null,$false)
Invoke-Mob FlushClientBirthWork @($net)
Assert-Hit ($count.GetValue($null) -eq [int](!$expected)) 'blocked input wakes for expiry without a bind retry'
Invoke-Mob AcceptClientDeathLocked @($id)
Start-World
Add-Held 95 0
Invoke-Mob AcceptClientDeathLocked @($id)
Start-World
Add-Held 96 0
Invoke-Mob ResetClientBirthsLocked @()
$stats = Read-Combat Client
Assert-Hit ($stats -match "\bheld=3\b.* expired=$([int]($expected -ne 0)) dead=$(1+[int](!$expected)) session=1\b") 'death and reset accounted once'
Assert-Hit (!(Read-Combat Client)) 'idle window is silent'
if ($Limit -eq 'off') {
    # Install the production reset/rebuild hooks and observe the actual registry lock
    # at SendLineSafe. PetDamageChecks supplies the transport and both mob registries.
    $probeType = $checks.GetType('HitCosts',$true)
    $probeType::Registry = $sync.GetField('Sync',$static).GetValue($null)
    $hooks = [HarmonyLib.Harmony]::new('TwinCells.Offline.HitBatching')
    $csf = [CoopSyncFixes]
    $sendLine = [NetNode].GetMethod('SendLineSafe',$inst)
    $watch = [HarmonyLib.HarmonyMethod]::new($probeType,'WatchSend')
    $watch.priority = [HarmonyLib.Priority]::First
    $null = $hooks.Patch($sendLine,$watch)
    $null = $hooks.Patch($sync.GetMethod('ResetMobTrackingLocked',$static),[HarmonyLib.HarmonyMethod]::new($csf,'CloseClientWireForReset'))
    $null = $hooks.Patch($sync.GetMethod('RebuildMobArray',$static),[HarmonyLib.HarmonyMethod]::new($csf,'BeginWireRebuild'),
        $null,$null,[HarmonyLib.HarmonyMethod]::new($csf,'EndWireRebuild'))
    $null = $hooks.Patch($csf.GetMethod('ActiveBranch',$static),[HarmonyLib.HarmonyMethod]::new($probeType,'Active'))
    $null = $hooks.Patch([dc.pr.Game].GetMethod('get_Class',$static),[HarmonyLib.HarmonyMethod]::new($probeType,'GameClass'))
    $null = $hooks.Patch([dc.pr._Game].GetMethod('get_ME',$inst),[HarmonyLib.HarmonyMethod]::new($probeType,'NoGame'))
    foreach ($path in 'route','cached','fresh','epoch','admission') {
        Start-World
        $probeType::Branch = $w.Client.Level
        $state = $csf.GetField('WireStates',$static).GetValue($null).GetOrCreateValue($net)
        $admitted = $state.ClientTicket
        Send-Damage $w.Client $w.Replica 7
        $csf.GetMethod('ReconcileActiveBranch',$static).Invoke($null,$null)
        $pending = $w.Client.Sent.Count -eq 0 -and $state.ClientOpen
        if ($path -eq 'epoch') { Set-Ticket $w.Client 2 }
        if ($path -eq 'admission') { [NetNode].GetField('_pairAdmissionGeneration',$inst).SetValue($net,1L) }
        $probeType::Nested = $false
        # Stamp before the fixture intercepts SendLineSafe, only on the admitted guest.
        $stamp = [HarmonyLib.HarmonyMethod]::new($csf,'StampProducedMobLine')
        $stamp.priority = [HarmonyLib.Priority]::VeryHigh
        $null = $hooks.Patch($sendLine,$stamp)
        try {
            switch ($path) {
                'cached' {
                    $sync.GetField('currentLevel',$static).SetValue($null,$w.Host.Level)
                    $csf.GetMethod('ReconcileActiveBranch',$static).Invoke($null,$null)
                }
                'fresh' { $null = Invoke-Mob RebuildMobArray @($w.Client.Level) }
                default {
                    $csf.GetMethod('BeforeRouteSub',$static).Invoke($null,@($w.Host.Level.map,1))
                    Invoke-Mob ClearTrackingForLevelChange @()
                }
            }
            Invoke-Mob FlushClientDirtyMobQueue @($net)
        } finally { $hooks.Unpatch($sendLine,$stamp.method) }
        $closed = !$state.ClientOpen -and !$state.ClientTicket
        $hits = @($w.Client.Sent -match '§hit2\|')
        if ($path -in 'epoch','admission') {
            Assert-Hit ($pending -and $closed -and !$hits.Count) "reset drops changed $path"
            continue
        }
        $argsWire = @($hits[0],$null,$null)
        $stamped = $hits.Count -eq 1 -and $csf.GetMethod('DecodeWire',$static).Invoke($null,$argsWire) -and
            $argsWire[1].Index -eq $admitted.Index -and $admitted.Index -eq 1UL -and
            $admitted.Epoch -eq 1 -and $admitted.Generation -eq $gen -and $admitted.ConnectionNonce -eq ('b'*32)
        $w.Client.Sent.Clear()
        if ($stamped) { $w.Client.Sent.Add($argsWire[2]) }
        $null = $peer.GetMethod('Deliver',$static).Invoke($null,@($w.Client,$w.Host))
        Invoke-Mob RunHostIncomingFrameConsume @($w.Host.Net)
        Assert-Hit ($pending -and $closed -and $stamped -and !$probeType::Nested -and $w.HostEnemy.life -eq 93) "reset $path sends once before close, outside registry lock, host HP=$($w.HostEnemy.life)"
    }
}
Write-Host "cases=$cases failures=$failures"
exit [int]($failures -ne 0)
