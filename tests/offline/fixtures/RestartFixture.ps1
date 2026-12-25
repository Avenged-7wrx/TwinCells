# Exercise the built mod's real stream and Steam payload readers in a fresh pwsh process.
# Production transport constructors open a socket or initialize Steam. Allocate only the managed
# fields needed by ingress instead, supply a memory stream/payload, and never run a native hook.
$ErrorActionPreference = 'Stop'
if (!$env:DCCM_OverridePath_CORE_ROOT) {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetTempPath()) "tc-restart-$PID/dccm/coremod"
}
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir "$name.dll"))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $Build 'mod/TwinCells/TwinCells.dll'))
$nodeType = $assembly.GetType('NetNode', $true)
$sessionType = $assembly.GetType('DeadCellsMultiplayerMod.LobbySession', $true)
$syncType = $assembly.GetType('DeadCellsMultiplayerMod.GameDataSync', $true)
$instance = [Reflection.BindingFlags]'NonPublic,Public,Instance'
$static = [Reflection.BindingFlags]'NonPublic,Public,Static'
$current = $sessionType.GetProperty('NetRef', $static)
$tcpReader = $nodeType.GetMethod('ReadIncomingLinesLoop', $instance)
$steamReader = $nodeType.GetMethod('ProcessIncomingSteamPayloadAsync', $instance)
$claim = $syncType.GetMethod('TryClaimRestart', $static)
$restartField = $nodeType.GetField('Restart', $instance)

function Assert-Value($ok, [string]$description) {
    if (!$ok) { throw "restart ingress: $description" }
}
function New-Client([bool]$steam) {
    $node = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($nodeType)
    if ($producer = $nodeType.GetField('_positionProducer', $instance)) {
        $producer.SetValue($node, [Activator]::CreateInstance($producer.FieldType, $true))
    }
    $nodeType.GetField('_log', $instance).SetValue($node, [Serilog.Log]::Logger)
    $nodeType.GetField('_role', $instance).SetValue($node, [Enum]::Parse($assembly.GetType('NetRole'), 'Client'))
    if ($difficulty = $nodeType.GetField('_remoteDifficulty', $instance)) {
        $difficulty.SetValue($node, [Activator]::CreateInstance($difficulty.FieldType, $true))
        $nodeType.GetField('_remoteDifficultyMobSync', $instance).SetValue($node, $true)
    }
    $nodeType.GetField('_useSteamTransport', $instance).SetValue($node, $steam)
    $nodeType.GetField('RestartSync', $instance).SetValue($node, [object]::new())
    $nodeType.GetField('_clientsLock', $instance).SetValue($node, [object]::new()) # a guest's goodbye is ordered under it
    $nodeType.GetField('_sync', $instance).SetValue($node, [object]::new())
    foreach ($f in $nodeType.GetFields($instance)) {
        if ($f.Name -eq '_remotes') { $f.SetValue($node, [Activator]::CreateInstance($f.FieldType)) }
        if ($f.FieldType.Name -like 'PendingQueue*' -or $f.FieldType.Name -like 'LatestValueQueue*') {
            $f.SetValue($node, $f.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null).Invoke(@(128)))
        }
    }
    if ($tcpWrites = $nodeType.GetField('_tcpClientWrites', $instance)) {
        $tcpWrites.SetValue($node, [Activator]::CreateInstance($tcpWrites.FieldType, $true))
    }
    $restartField.SetValue($node, [Activator]::CreateInstance($restartField.FieldType, $true))
    $welcome = $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null)
    $null = $nodeType.GetMethod('NoteIncomingHandshakeLine', $instance).Invoke($node, @($welcome.Trim()))
    $current.SetValue($null, $node)
    return $node
}
function Receive-Wire($node, [bool]$steam, [string]$line) {
    # A non-fast-path regression cannot hang the suite on the main-thread queue.
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(2))
    try {
        if ($steam) {
            $task = $steamReader.Invoke($node, @($line, 1, $null, $cancel.Token))
        } else {
            $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($line + [char]10))
            $task = $tcpReader.Invoke($node, @($stream, 1, $null, $cancel.Token))
        }
        $task.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
        $inbox = $nodeType.GetProperty('ClientReceive', $instance).GetValue($node)
        Assert-Value ((Read-Property $inbox 'Count') -eq 0) 'authority line reached the game queue'
        Assert-Value (!$cancel.IsCancellationRequested) 'receive adapter timed out'
    } finally {
        if ($stream) { $stream.Dispose() }
        $cancel.Dispose()
    }
}
function Read-Property($machine, [string]$name) {
    return $machine.GetType().GetProperty($name, $instance).GetValue($machine)
}
function Try-Claim($node) {
    return $claim.Invoke($null, @($node, [Environment]::TickCount64, $true))
}
# A managed bridge records writes so targeted send/retry behaviour is observable without Steam.
$bridgeAssembly = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'RestartRecordingBridge.cs')
$recordingBridgeType = $bridgeAssembly.GetType('RestartRecordingBridge', $true)
function New-TestPeer([uint64]$account, [int]$id) {
    $peerType = $nodeType.GetNestedType('SteamClientConnection', [Reflection.BindingFlags]'NonPublic')
    $peer = [Activator]::CreateInstance($peerType, @([Steamworks.CSteamID]::new($account), $id))
    $null = $peer.TryCompleteHandshake()
    return $peer
}
function Initialize-TestTcpReceive($peer) {
    $receive = $peer.GetType().GetField('Receive', $instance)
    if ($receive) {
        $ctor = $receive.FieldType.GetConstructor($instance, $null, [type[]]@([int],[int]), $null)
        $receive.SetValue($peer, $ctor.Invoke(@(16384,16777216)))
    }
}
function New-TestServer {
    $server = New-Client $true
    $nodeType.GetField('_role', $instance).SetValue($server, [Enum]::Parse($assembly.GetType('NetRole'), 'Host'))
    foreach ($name in '_hostCacheSync','_clientsLock','_clients','_steamClients','_replayingWorld',
            '_cachedHostLevelSeedsByLevelId','_cachedHostLevelGraphsByLevelId','_worldReplayed',
            '_usedClientIds','_steamClientIdsBySteam','_remotes') {
        $field = $nodeType.GetField($name, $instance)
        $field.SetValue($server, [Activator]::CreateInstance($field.FieldType, $true))
    }
    foreach ($name in '_pendingAttacks','_pendingMobHits','_pendingMobDies','_pendingExitReadyStates','_pendingPlayerDownStates','_pendingPlayerReviveRequests') {
        $field = $nodeType.GetField($name, $instance)
        $constructor = $field.FieldType.GetConstructor($instance, $null, [type[]]@([int]), $null)
        $field.SetValue($server, $constructor.Invoke(@(16)))
    }
    $bridgeField = $nodeType.GetField('_steamBridge', $instance)
    $bridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
    $bridgeField.SetValue($server, $bridge)
    return $server
}
function Wait-PeerWrites($peer) {
    $field = $peer.GetType().GetField('WorldWrites', $instance)
    if ($field) {
        $queue = $field.GetValue($peer)
        $tail = $queue.GetType().GetField('Tail', $instance).GetValue($queue)
        $tail.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
    }
}

# Existing restart/beacon replays start after a host has selected Continue.
function Accept-TestContinue($server, $peers = @()) {
    $gate = $nodeType.GetMethod('HasDifficultyConsent', $instance)
    if (!$gate) { return }
    $hooks = $assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks', $true)
    $profile = $hooks.GetField('Session', $static).GetValue($null)
    $profileType = $profile.GetType()
    $begin = $profileType.GetMethod('BeginRun', $instance)
    $normal = [Enum]::Parse($begin.GetParameters()[0].ParameterType, 'Normal')
    $null = $profileType.GetMethod('TrySetContinue', $instance).Invoke($profile, @($normal, 0))
    Assert-Value ($begin.Invoke($profile, @($normal, 0, 'test-continue'))) 'fixture could not bind the Continue difficulty'
    $revision = $profileType.GetProperty('Revision', $instance).GetValue($profile)
    $handle = $nodeType.GetMethod('HandleLine', $instance)
    foreach ($peer in $peers) {
        $id = $peer.AssignedId
        $null = $handle.Invoke($server, @("COPTACK|$revision", $id, $null))
        $null = $handle.Invoke($server, @("READY|$id|1", $id, $null))
    }
    Assert-Value ($gate.Invoke($server, @($revision))) 'fixture Continue seats did not accept the saved difficulty'
}
