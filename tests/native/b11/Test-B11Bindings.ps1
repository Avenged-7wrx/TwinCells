# Fresh pwsh 7. Load managed assemblies only. No live reader, SDK, socket
# constructor, executable, QA mailbox, game, profile, or controller output.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
      [Parameter(Mandatory)][string]$Extras)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../../offline/fixtures/RestartFixture.ps1"
$probe = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Extras).ProviderPath)
$main = $probe.GetType('CoreQaExtras',$true)
$mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
$nodeField = $mod.GetField('_net',$static)
function New-Blank([type]$t) { [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($t) }
$extrasInstance = New-Blank $main
$oldProbe = $env:COOP_PROBE
$oldLoot = $env:TC_QA_SHARED_LOOT
try {
    foreach ($value in $null,'0','true','01') {
        $env:COOP_PROBE = $value
        $extrasInstance.Initialize()
        $extrasInstance.OnFrameUpdate(0.01)
        Assert-Value ($null -eq $main.GetField('root',$instance).GetValue($extrasInstance)) 'disabled mailbox'
    }
    'PASS disabled Initialize + frame: absent, 0, true, 01'
    Assert-Value ($main.GetMethod('RequestB11',$instance) -and $main.GetMethod('TickB11',$instance)) 'missing B11 mailbox integration'
    Assert-Value (!$assembly.GetType('CoreQaExtras') -and !$assembly.GetType('DoorTrial') -and !$assembly.GetType('B11')) 'probe leaked into player'
    $env:COOP_PROBE='0'
    foreach ($action in 'b11-door','b11-drop','b11-wallet','b11-boss','b11-stop') {
        $request = [Newtonsoft.Json.Linq.JObject]::Parse(('{"role":"client","action":"' + $action + '"}'))
        $reply = [Newtonsoft.Json.Linq.JObject]::new()
        $refused = $false
        try { $main.GetMethod('RequestB11',$instance).Invoke($extrasInstance,@($request,$reply)) }
        catch { $refused = $_.Exception.GetBaseException().Message -eq 'CoreQaExtras is isolated QA only' }
        Assert-Value ($refused -and !$reply.HasValues -and !$main.GetField('active',$static).GetValue($null)) "disabled $action"
    }
    'PASS 5 disabled mailbox calls rejected before action, no QA types in player'
    $door = $probe.GetType('CoreQaExtras+DoorSession',$true)
    $boss = $probe.GetType('CoreQaExtras+FightSession',$true)
    $drop = $probe.GetType('CoreQaExtras+DropSession',$true)
    $tx = $assembly.GetType('TwinCells.Modes.SharedLoot.LootChannel+Transactions',$true)
    $loot = $assembly.GetType('TwinCells.Modes.SharedLoot.SharedLootRun',$true)
    $lobby = $assembly.GetType('DeadCellsMultiplayerMod.LobbySession',$true)
    $sync = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $state = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.Bosses.BossStateSync',$true)
    $native = $assembly.GetType('TwinCells.Modes.SharedLoot.NativeLoot',$true)
    $economy = $assembly.GetType('TwinCells.Modes.SharedLoot.LootChannel+Economy',$true)
    foreach ($spec in @(
        @($loot,$static,'ProbeRun','TryOccurrence','DoorCanCommit','current'),
        @($loot,$instance,'channel','FlushPacket','candidate','connection','native'),
        @($tx.DeclaringType,$instance,'Flush','Ledger','Scope','IdleSender','economy','Faulted'),
        @($tx,$instance,'Receive','Request','local','intakeClosed','doorKey','pendingAck','cut'),
        @($native,$instance,'ActorFor'), @($lobby,$static,'GetTitleScreen','HandleSteamOverlayJoinRequest','_steamLobbyId'),
        @($nodeType,$instance,'SendLineSafe','CleanupClient','_destEp','_useSteamTransport','_client','_steamHostId','_steamBridge','LootLink','CurrentPairLink','RunOneReceive'),
        @($mod,$static,'IsLocalPlayerDowned'), @($state,$static,'TryGetLastAppliedBossPhase','GetBossPhase'),
        @($economy,$instance,'last','NeedsFrame','Applied'), @($sync,$static,'RunStoryDeath')
    )) {
        foreach ($name in $spec[2..($spec.Length-1)]) {
            Assert-Value ($spec[0].GetMember($name,$spec[1]).Length -eq 1) "member $($spec[0].Name).$name"
        }
    }
    $env:COOP_PROBE = $env:TC_QA_SHARED_LOOT = '1'
    $logger = [Action[string]]{param($line) Write-Host $line}
    foreach ($role in 'client','host') {
        foreach ($mode in 'p1','window') {
            $s = [Activator]::CreateInstance($door,$instance,$null,@($role,$logger),$null)
            $door.GetField('mode',$instance).SetValue($s,$mode)
            try {
                $door.GetMethod('Bind',$instance).Invoke($s,@($tx))
                $h = $door.GetField('hooks',$instance).GetValue($s)
                $expected = if ($role -eq 'host' -and $mode -eq 'window') {3} else {2}
                Assert-Value (@($h.GetPatchedMethods()).Count -eq $expected) 'patch count'
            } finally { $door.GetMethod('Close',$instance).Invoke($s,$null) }
            Assert-Value (@($h.GetPatchedMethods()).Count -eq 0) 'leaked door patches'
        }
    }
    'PASS real Harmony targets: four door configurations attached and removed'
    $b = [Activator]::CreateInstance($boss,$instance,$null,@('host',$logger),$null)
    $h = $boss.GetField('hooks',$instance).GetValue($b)
    try {
        $null = $h.Patch($sync.GetMethod('RunStoryDeath',$static),$null,[HarmonyLib.HarmonyMethod]::new($boss.GetMethod('Died',$static)))
        Assert-Value (@($h.GetPatchedMethods()).Count -eq 1) 'boss observer'
    } finally { $boss.GetMethod('Close',$instance).Invoke($b,$null) }
    Assert-Value (@($h.GetPatchedMethods()).Count -eq 0) 'leaked boss observer'
    'PASS real boss phase readers and death observer'
    Add-Type -TypeDefinition @'
using System.Net.Sockets;
public sealed class B11RecordingClient : TcpClient {
    public int Closed;
    protected override void Dispose(bool disposing) { if (disposing) Closed++; }
}
'@
    $close = $drop.GetMethod('DropNative',$static)
    $join = [Action]{throw 'A join must not start synchronously'}
    foreach ($steam in $false,$true) {
        $node = New-Client $steam
        $nodeField.SetValue($null,$node)
        $trial = [Activator]::CreateInstance($probe.GetType('LinkTrial',$true),$instance,$null,@(
            [Activator]::CreateInstance($probe.GetType('Wallet',$true),@([object]::new(),'floor',[long]4,22,22)), $steam,$logger),$null)
        # Skip TcpClient's constructor. No real network resources are allocated.
        $tcp = New-Blank ([B11RecordingClient])
        $nodeType.GetField('_client',$instance).SetValue($node,$tcp)
        $bridgeField = $nodeType.GetField('_steamBridge',$instance)
        $bridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType,$recordingBridgeType)
        $bridgeField.SetValue($node,$bridge)
        $nodeType.GetField('_steamHostId',$instance).SetValue($node,[Steamworks.CSteamID]::new([uint64]99))
        $env:COOP_PROBE = '0'
        $refused = $false
        try { $close.Invoke($null,@($node,$trial,$join)) }
        catch { $refused = $_.Exception.GetBaseException().Message -eq 'Guest transport changed' }
        Assert-Value ($refused -and !$tcp.Closed -and !$bridge.Closed.Count) 'disabled transport side effect'
        $env:COOP_PROBE = '1'
        $other = New-Client $steam
        $refused = $false
        try { $close.Invoke($null,@($other,$trial,$join)) }
        catch { $refused = $_.Exception.GetBaseException().Message -eq 'Guest transport changed' }
        Assert-Value $refused 'stale client accepted'
        $close.Invoke($null,@($node,$trial,$join))
        Assert-Value ($tcp.Closed -eq [int](!$steam) -and $bridge.Closed.Count -eq [int]$steam) 'wrong close count'
        if ($steam) { Assert-Value ($bridge.Closed[0] -eq 99) 'wrong Steam destination' }
        "PASS transport steam=$steam tcpClose=$($tcp.Closed) fakeBridgeClose=$($bridge.Closed.Count)"
    }
    'PASS B11 native bindings'
} finally {
    $env:COOP_PROBE = $oldProbe
    $env:TC_QA_SHARED_LOOT = $oldLoot
    $nodeField.SetValue($null,$null)
    $current.SetValue($null,$null)
}
