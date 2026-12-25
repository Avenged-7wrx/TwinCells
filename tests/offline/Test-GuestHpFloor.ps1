[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Reuse the two isolated peers, native field doubles and actual MOBREG binding from PetDamage.
# Exercise the compiled hook and receiver. Never call into the game's renderer.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-guest-hp-').FullName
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
    # Intercept the two native endpoints, including conversion of the actual number.
    $probe = Join-Path $private 'GuestHitProbe.cs'
    @'
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using dc.en;

public static class GuestHitProbe
{
    static readonly Harmony Hooks = new("TwinCells.Offline.GuestHpFloor");
    public static int Blinks, Numbers, Color, Raises;
    public static Mob? Watched;
    public static bool FailFlash;
    public static NetNode.MobRegistryEntry EyeRow(int generation, int owner) =>
        new(56, generation, "Eye|Eye", 252, 168) { BossOwner = owner };
    static void WatchLife(dc.Entity __instance, int __0)
    {
        if (ReferenceEquals(Watched, __instance) && __0 > __instance.life) Raises++;
    }
    public static string Text = "";
    static readonly dc.String Token = (dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
    static bool MakeText(string __0, ref dc.String __result) { Text = __0; __result = Token; return false; }
    static bool Flash(int __0, double? __1, double? __2)
    {
        if (FailFlash) throw new InvalidOperationException("sprite retired");
        if (__1 == .5 && __2 == .15) Blinks++;
        return false;
    }
    static bool Number(dc.String __0, int __1)
    {
        if (ReferenceEquals(__0, Token)) Numbers++;
        Color = __1;
        return false;
    }
    static bool Boss(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.boss.Behemoth; return false; }
    public static bool InBossRoom = true;
    static bool Arena(ref bool __result) { __result = InBossRoom; return false; }
    public static void Install(Type bossHelper)
    {
        void Stub(MethodInfo method, string prefix) => Hooks.Patch(method, new HarmonyMethod(typeof(GuestHitProbe), prefix));
        Stub(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", new[]{typeof(string)})!, nameof(MakeText));
        Stub(typeof(dc.Entity).GetMethod("colorBlink")!, nameof(Flash));
        Stub(typeof(dc.Entity).GetMethod("popText")!, nameof(Number));
        Stub(typeof(dc.Entity).GetProperty("life")!.SetMethod!, nameof(WatchLife));
        // PetDamage treats all actors as ordinary. Separate the boss and story predicates here.
        var boss = bossHelper.GetMethod("IsBossMob", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        Hooks.Unpatch(boss, HarmonyPatchType.Prefix, "TwinCells.Offline.PetDamage");
        Stub(boss, nameof(Boss));
        Stub(typeof(dc.en.mob.AmazonBase).GetMethod("inBossRoom")!, nameof(Arena));
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
    $effects = $checks.GetType('GuestHitProbe',$true)
    $peer = $checks.GetType('PetDamageChecks', $true)
    $sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization', $true)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $script:passed = 0
    $script:failed = 0
    function Assert-GuestHp([bool]$ok, [string]$name) {
        if (!$ok) { $script:failed++; Write-Host "FAIL $name"; return }
        $script:passed++
        Write-Host "PASS $name"
    }
    # B56 replaced the timed floor by a ledger: the bar shows the last host HP without the guest's strikes that the host has
    # not answered yet. A real answer closes a strike, so nothing here waits for a clock.
    $open = $sync.GetField('clientOpenDamage',$flags).GetValue($null)
    $wire = $sync.GetField('ClientHitWireAdmission',$flags)
    $feet = [Collections.Generic.Queue[string[]]]::new()
    function Use-Peer($seat) { $peer.GetMethod('Use',$flags).Invoke($null,@($seat)) }
    function Get-Open($actor = $mob) { if ($open.ContainsKey($actor)) { $row = $open[$actor]; "$($row.Item1)/$($row.Item2)" } else { '0/0' } }
    function Invoke-GuestHit([int]$amount) {
        Use-Peer $world.Client
        $attack = $peer.GetMethod('CreateFromHero',$flags).Invoke($null,@($world.Client.Hero, [double]$amount))
        $peer.GetMethod('Hit',$flags).Invoke($null,@($attack,$mob))
    }
    function Invoke-HostHit([double]$amount) {
        Use-Peer $world.Host
        $attack = $peer.GetMethod('CreateFromHero',$flags).Invoke($null,@($world.Host.Hero,$amount))
        $peer.GetMethod('Hit',$flags).Invoke($null,@($attack,$world.HostEnemy))
        Send-HostState $world.HostEnemy.life
    }
    function Set-HostHp([int]$hp) {
        Use-Peer $world.Client
        $sync.GetMethod('ApplyAuthoritativeLifeState',$flags).Invoke($null,@($mob,$hp,100))
    }
    function Start-GuestWorld([type]$actorType = [dc.en.mob.Zombie], [bool]$elite = $false) {
        $script:world = $peer.GetMethod('NewWorld',$flags).Invoke($null,@($null,$null))
        $script:mob = $world.Replica
        if ($actorType -ne [dc.en.mob.Zombie]) {
            # Bind a native replacement to the fixture's published ID without constructing a boss arena.
            $script:mob = $peer.GetMethod('NewMob',$flags).Invoke($null,@($actorType,$world.Client,$world.Client.TeamMob,10,6))
            $sync.GetMethod('TryRebindTrackedMobSyncIdLocked',$flags).Invoke($null,@($mob,$world.NetId))
        }
        $mob.elite = $world.HostEnemy.elite = $elite
        $mob.spr = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.heaps.slib.HSprite])
        $script:generation = $sync.GetField('s_levelIdentityToken',$flags).GetValue($null)
        $effects::Blinks = $effects::Numbers = $effects::Raises = 0
        $effects::Text = ''
        $feet.Clear()
        Send-HostState 100
        $null = Receive-HostFrame
        $effects::Raises = 0
    }
    function Send-HostState([int]$hp) {
        Use-Peer $world.Host
        $state = [NetNode+MobStateSnapshot]::new($world.NetId,252.0,168.0,1,$hp,100,'','','',$generation,0.0,0.0,0.0)
        $world.Host.Net.SendMobStates([NetNode+MobStateSnapshot[]]@($state))
    }
    # The guest's strikes reach the host, which answers them in its frame and sends its state behind the answers.
    function Publish-GuestAck {
        $peer.GetMethod('FlushStrikes',$flags).Invoke($null,@($world.Client))
        $null = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Client,$world.Host))
        $peer.GetMethod('Frame',$flags).Invoke($null,@($world.Host))
        Send-HostState $world.HostEnemy.life
    }
    function Receive-HostFrame {
        $lines = $peer.GetMethod('Deliver',$flags).Invoke($null,@($world.Host,$world.Client))
        $effects::Watched = $mob
        try { $peer.GetMethod('Frame',$flags).Invoke($null,@($world.Client)) }
        finally { $effects::Watched = $null }
        return $lines
    }
    function Invoke-GuestStep {
        # The fixed step writes HP before the visibility gate. Skip only movement/rendering.
        Use-Peer $world.Client
        $mob.isOnScreen = $false
        $mob.isOutOfGame = $true
        $effects::Watched = $mob
        try { $sync.GetMethod('ApplyInterpolatedState',$flags).Invoke($null,@($mob)) }
        finally { $effects::Watched = $null; $mob.isOnScreen = $true; $mob.isOutOfGame = $false }
    }
    # Hold back everything the host has just written, or let the oldest frame through.
    function Hold-HostFrame { $sent = $world.Host.Sent; $from = $world.Host.Delivered; $feet.Enqueue($sent.GetRange($from,$sent.Count-$from).ToArray()); $sent.RemoveRange($from,$sent.Count-$from) }
    function Release-HostFrame { $world.Host.Sent.AddRange($feet.Dequeue()); Receive-HostFrame }
    function Test-Silent { return !$effects::Blinks -and !$effects::Numbers }

    $peer.GetMethod('Install',$flags).Invoke($null,$null)
    $effects::Install($product.GetType('DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers',$true))
    Start-GuestWorld
    $count = $world.Client.Sent.Count
    Invoke-GuestHit 20
    Assert-GuestHp ($mob.life -eq 80 -and (Get-Open) -eq '20/1' -and $world.Client.Sent.Count -eq $count) 'the strike waits for the flush, its HP is gone at once'
    Set-HostHp 100
    Invoke-GuestStep
    Assert-GuestHp ($mob.life -eq 80) "a host 100 from before the strike keeps 80, actual $($mob.life)"
    Publish-GuestAck
    Invoke-GuestHit 15
    Assert-GuestHp ($mob.life -eq 65 -and (Get-Open) -eq '35/2') 'second strike under way'
    $lines = Receive-HostFrame
    Invoke-GuestStep
    Assert-GuestHp ($mob.life -eq 65 -and (Get-Open) -eq '15/1' -and !$effects::Raises -and (Test-Silent)) "the first answer keeps the second strike, actual $($mob.life)"
    Invoke-HostHit 13
    $lines = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 52 -and !$effects::Raises -and $effects::Numbers -eq 1 -and $effects::Text -ceq '13' -and $effects::Color -eq 0xFFAD6B) "the partner's 13 on top of the own 15, actual $($mob.life)"
    Publish-GuestAck
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 52 -and $world.HostEnemy.life -eq 52 -and (Get-Open) -eq '0/0' -and $effects::Numbers -eq 1) 'both seats agree, the own answer is silent'
    $world.HostEnemy.life = 90
    Send-HostState 90
    Invoke-GuestHit 5
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 85) 'a heal on the host shows without the strike that is under way'

    # Any number of strikes stays predicted for as long as the answers take.
    Start-GuestWorld
    foreach ($hit in 1..30) {
        Invoke-GuestHit 1
        Set-HostHp 100
        Invoke-GuestStep
        if ($mob.life -ne 100 - $hit) { throw "stale snapshot raised HP at $hit to $($mob.life)" }
    }
    Assert-GuestHp ((Get-Open) -eq '30/30' -and !$effects::Raises -and (Test-Silent)) '30 strikes and 30 stale snapshots'
    foreach ($lag in 1,2,4) {
        Start-GuestWorld
        foreach ($hit in 1..18) {
            Invoke-GuestHit 2
            Publish-GuestAck
            Hold-HostFrame
            if ($feet.Count -gt $lag) { $null = Release-HostFrame }
            Invoke-GuestStep
            if ($mob.life -ne 100 - 2*$hit) { throw "lag=$lag hit=$hit guest=$($mob.life)" }
        }
        while ($feet.Count) { $null = Release-HostFrame; Invoke-GuestStep }
        Assert-GuestHp ($mob.life -eq 64 -and $world.HostEnemy.life -eq 64 -and (Get-Open) -eq '0/0' -and !$effects::Raises -and (Test-Silent)) "combo with answers $lag frames late, raises=$($effects::Raises)"
        Invoke-HostHit 3
        $null = Receive-HostFrame
        Assert-GuestHp ($effects::Blinks -eq 1 -and $effects::Numbers -eq 1 -and $effects::Text -ceq '3' -and $mob.life -eq 61) "lag=$lag, the host's next hit is visible at once"
    }

    # Host damage between two own answers. The old attribution hid the partner's 3 and showed an own 2 instead.
    Start-GuestWorld
    Invoke-GuestHit 2; Publish-GuestAck; Hold-HostFrame
    Invoke-GuestHit 2
    Invoke-HostHit 3; Hold-HostFrame
    Publish-GuestAck; Hold-HostFrame
    Invoke-GuestHit 2
    $bar = @($mob.life)
    while ($feet.Count) { $null = Release-HostFrame; Invoke-GuestStep; $bar += $mob.life }
    Assert-GuestHp (($bar -join ',') -ceq '94,94,91,91' -and $effects::Numbers -eq 1 -and $effects::Text -ceq '3' -and !$effects::Raises) "lag by one shows exactly the partner's 3, bar $($bar -join ',')"

    # A lost first strike. The answer to the second one proves it.
    Start-GuestWorld
    Invoke-GuestHit 5
    $peer.GetMethod('FlushStrikes',$flags).Invoke($null,@($world.Client))
    $world.Client.Delivered = $world.Client.Sent.Count
    Invoke-GuestHit 5
    Assert-GuestHp ($mob.life -eq 90) 'both strikes predicted'
    Publish-GuestAck
    $null = Receive-HostFrame
    Invoke-GuestStep
    Assert-GuestHp ($mob.life -eq 95 -and $world.HostEnemy.life -eq 95 -and (Get-Open) -eq '0/0' -and $effects::Raises -eq 1) "the bar corrects once, raises=$($effects::Raises)"

    # Elites now predict like every other enemy. Bosses and encounter parts still show the host's HP only.
    Start-GuestWorld -elite $true
    Invoke-GuestHit 20
    Invoke-GuestHit 10
    Set-HostHp 100
    Assert-GuestHp ($mob.life -eq 70 -and (Get-Open) -eq '30/2') 'elite predicts both strikes'
    Publish-GuestAck
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 70 -and (Get-Open) -eq '0/0' -and !$effects::Raises -and (Test-Silent)) 'elite bar only falls'
    foreach ($case in @(
        @('boss', [dc.en.mob.boss.Behemoth]), @('Giant Eye', [dc.en.mob.boss.giant.Eye]),
        @('Giant hand', [dc.en.mob.boss.giant.Hand]), @('Beholder tentacle', [dc.en.mob.boss.BeholderTtcl]),
        @('chase Servant', [dc.en.mob.AmazonBrutal]), @('Servant in the arena', [dc.en.mob.AmazonBrutal])
    )) {
        $effects::InBossRoom = $case[0] -ne 'chase Servant'
        Start-GuestWorld $case[1]
        Invoke-GuestHit 20
        Set-HostHp 100
        Assert-GuestHp ($mob.life -eq 100 -and (Get-Open) -eq '0/0') "$($case[0]) sends without a prediction"
        Publish-GuestAck
        $null = Receive-HostFrame
        Assert-GuestHp ($mob.life -eq 80 -and (Test-Silent)) "$($case[0]) own answer silent, life=$($mob.life)"
    }
    $effects::InBossRoom = $true

    # A held strike gives the HP back. Once it is sent it predicts nothing.
    Start-GuestWorld
    Invoke-GuestHit 10
    $wire.SetValue($null,[Func[NetNode,bool]]{param($net) $false})
    try { Invoke-GuestHit 20 } finally { $wire.SetValue($null,$null) }
    $heldCount = $sync.GetField('s_heldClientHitCount',$flags).GetValue($null)
    Assert-GuestHp ($mob.life -eq 90 -and (Get-Open) -eq '10/1' -and $heldCount -eq 1) 'held strike'
    $sync.GetMethod('FlushClientBirthWork',$flags).Invoke($null,@($world.Client.Net))
    Assert-GuestHp ((Get-Open) -eq '10/1' -and $sync.GetField('s_heldClientHitCount',$flags).GetValue($null) -eq 0) 'released strike predicts nothing'
    Publish-GuestAck
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 70 -and $world.HostEnemy.life -eq 70 -and (Test-Silent)) 'and counts on the host'

    # Partner feedback: native text only, every hit has its own, HP on every row.
    Start-GuestWorld
    $nativeHits = $peer.GetField('nativeHits',$flags).GetValue($null)
    Invoke-HostHit 7
    Invoke-HostHit 9
    $before = $nativeHits.Count
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 84 -and $effects::Blinks -eq 2 -and $effects::Numbers -eq 2 -and $effects::Text -ceq '9' -and
        $nativeHits.Count -eq $before) 'two hits in one frame, two flashes and numbers, no native damage'
    # The screen takes 30 at once and 60 a second. Ticks of fire or poison leave room for 15 strikes.
    $reserve = $sync.GetMethod('ReserveClientHitFeedback',$flags)
    $left = $sync.GetField('s_feedbackLeft',$flags)
    function Get-Shown([bool]$tick, [int]$rows, [long]$at) { @(for ($i = 0; $i -lt $rows; $i++) { $reserve.Invoke($null,@($tick,$at)) }).Where({ $_ }).Count }
    [long]$now = [Environment]::TickCount64 + 60000
    $shown = @((Get-Shown $true 100 $now), (Get-Shown $false 100 $now), (Get-Shown $false 10 ($now+50)), (Get-Shown $false 10 ($now+40)), (Get-Shown $true 10 ($now+290)),
        (Get-Shown $true 10 ($now+350)))
    Assert-GuestHp ("$shown" -ceq '15 15 3 0 0 3') "the budget of the screen: $shown"
    $left.SetValue($null,30.0)
    $sync.GetField('s_feedbackAt',$flags).SetValue($null,[Environment]::TickCount64)
    $mob.isOnScreen = $false
    Invoke-HostHit 3
    $null = Receive-HostFrame
    $mob.isOutOfGame = $true
    Invoke-HostHit 4
    $null = Receive-HostFrame
    Assert-GuestHp ($mob.life -eq 77 -and $effects::Blinks -eq 2 -and $effects::Numbers -eq 2 -and $left.GetValue($null) -eq 30) 'off-screen and culled actors still receive HP without effects'
    $mob.isOnScreen = $true
    $mob.isOutOfGame = $false
    $effects::FailFlash = $true
    Invoke-HostHit 2
    try { $null = Receive-HostFrame } finally { $effects::FailFlash = $false }
    Assert-GuestHp ($mob.life -eq 75 -and $effects::Numbers -eq 2) 'a throwing visual binding cannot interrupt HP delivery'

    # Everything that ends a binding ends its prediction. The strikes keep their place, so a late answer changes nothing.
    function Set-PendingHit { Invoke-GuestHit 3 }
    $cases = [ordered]@{
        'transfer clears the retired actor' = { $sync.GetMethod('MoveHeldBirthHits',$flags).Invoke($null,@($mob,$world.HostEnemy,$world.NetId)) }
        'native bind clears the prediction' = { $sync.GetMethod('TryRebindTrackedMobSyncIdLocked',$flags).Invoke($null,@($mob,$world.NetId)) }
        'MOBDIE clears immediately before deferred death' = { $sync.GetMethod('AcceptClientDeathLocked',$flags).Invoke($null,@($world.NetId)) }
        'untrack clears the prediction' = { $sync.GetMethod('RemoveTrackedMobLocked',$flags).Invoke($null,@($mob,'offline')) }
        'generation reset clears the prediction' = { $sync.GetMethod('ResetMobTrackingLocked',$flags).Invoke($null,@('rebuild_prepare')) }
    }
    foreach ($name in $cases.Keys) {
        Start-GuestWorld
        Set-PendingHit
        $before = Get-Open
        $null = & $cases[$name]
        Assert-GuestHp ($before -eq '3/1' -and !$open.Count) $name
        if ($name -notlike 'native bind*') { continue }
        Publish-GuestAck
        $null = Receive-HostFrame
        Assert-GuestHp ($mob.life -eq 97 -and !$open.Count) "a late answer to a strike of the old binding, life=$($mob.life)"
    }
    Start-GuestWorld
    Set-PendingHit
    $mob.isOnScreen = $false
    $mob.isOutOfGame = $true
    $dies = [NetNode+MobDie[]]@([NetNode+MobDie]::new(1,$world.NetId,0,0,$generation,''))
    $null = $sync.GetMethod('ApplyIncomingMobDies',$flags).Invoke($null,(,$dies))
    Assert-GuestHp ($mob.life -eq 0 -and !$open.Count) 'host MOBDIE beats unconfirmed local damage, also when culled'

    # Real host -> guest delivery: one frame with the answer in front of the state that contains it.
    Start-GuestWorld
    Invoke-GuestHit 20
    Invoke-GuestHit 20
    Publish-GuestAck
    [string[]]$lines = Receive-HostFrame
    $verdicts = @($peer.GetMethod('Plain',$flags,$null,[type[]]@([Collections.Generic.IEnumerable[string]]),$null).Invoke($null,(,$lines)))
    $answer = [Array]::FindIndex($lines,[Predicate[string]]{ param($l) $l.StartsWith('MOBEVENT|') })
    $state = [Array]::FindIndex($lines,[Predicate[string]]{ param($l) $l.StartsWith('MOBSTATE') })
    Assert-GuestHp (($verdicts -join ' ') -ceq '2:20>80 2:20>60' -and $answer -ge 0 -and $state -gt $answer) "two answers in front of the state: $verdicts"
    Assert-GuestHp ($mob.life -eq 60 -and (Get-Open) -eq '0/0' -and !$effects::Raises -and (Test-Silent)) 'own batch ends at 60'
    # A strike that the guest's enemy absorbs is sent in full and predicts only the real loss.
    Start-GuestWorld
    $shield = $peer.GetField('shield',$flags)
    $shield.SetValue($null,30)
    Invoke-GuestHit 20
    $absorbed = $mob.life -eq 100 -and (Get-Open) -eq '0/0'
    Invoke-GuestHit 25
    Assert-GuestHp ($absorbed -and $mob.life -eq 85 -and (Get-Open) -eq '15/1' -and $shield.GetValue($null) -eq 0) "absorbed and half absorbed strikes, life=$($mob.life)"
    Publish-GuestAck
    $null = Receive-HostFrame
    Assert-GuestHp ($world.HostEnemy.life -eq 55 -and $mob.life -eq 55) 'the host has its own shield'

    # Poison: each tick is answered two ticks later, with the partner hitting in between.
    Start-GuestWorld
    foreach ($tick in 1..12) {
        Invoke-GuestHit 3
        Publish-GuestAck
        if ($tick % 4 -eq 0) { Invoke-HostHit 5 }
        Hold-HostFrame
        if ($feet.Count -gt 2) { $null = Release-HostFrame }
        Invoke-GuestStep
    }
    while ($feet.Count) { $null = Release-HostFrame; Invoke-GuestStep }
    Assert-GuestHp (!$effects::Raises -and $mob.life -eq 49 -and $world.HostEnemy.life -eq 49) "poison and partner hits only lower the bar, raises=$($effects::Raises) guest=$($mob.life) host=$($world.HostEnemy.life)"
    if ($script:failed) { throw "GuestHpFloor failures=$script:failed passed=$script:passed" }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $dir = Get-Item -LiteralPath $private
    if ($dir.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$dir.Name.StartsWith('tc-guest-hp-') -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected fixture directory $private"
    }
    Remove-Item -LiteralPath $dir.FullName -Force -Recurse
}
Write-Host "GuestHpFloor PASS checks=$script:passed"
