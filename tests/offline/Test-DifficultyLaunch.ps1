[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$RefDir,
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "tc-difficulty-launch-$PID")
)

$ErrorActionPreference = 'Stop'
$Build = [IO.Path]::GetFullPath($Build)
$null = New-Item -ItemType Directory -Path "$WorkDir/MSave" -Force
$env:DCCM_OverridePath_CORE_ROOT = "$WorkDir/dccm/coremod"
[IO.File]::WriteAllText("$WorkDir/MSave/user_0.coop.json", '{"CoopId":"fixture-world","LastSeed":42,"CoopDifficulty":3,"CoopMode":0}')
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
$null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Newtonsoft.Json.dll'))
$probeAsm = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/DifficultyLaunchProbe.cs" -References (Join-Path $RefDir '0Harmony.dll')
$probe = $probeAsm.GetType('DifficultyLaunchProbe', $true)
$user = $assembly.GetType('DeadCellsMultiplayerMod.MUser', $true)
$hooks = $assembly.GetType('TwinCells.Difficulty.CoopDifficultyHooks', $true)
$language = $assembly.GetType('TwinCells.UI.GameLanguage', $true)
$probe::Isolate($sessionType, $user, $hooks, $language, $WorkDir)

$profile = $hooks.GetField('Session', $static).GetValue($null)
$profileType = $profile.GetType()
$revision = $profileType.GetProperty('Revision', $instance)
$select = $profileType.GetMethod('TrySelect', $instance)
$easy = [Enum]::Parse($select.GetParameters()[0].ParameterType, 'Easy')
Assert-Value ($select.Invoke($profile, @($easy, 0))) 'could not select Easy for new game'
$sessionType.GetField('_hostDifficultyLoaded', $static).SetValue($null, $true)
$coordinator = $assembly.GetType('DeadCellsMultiplayerMod.RunLaunchCoordinator', $true)
$intent = $coordinator.GetField('_pendingLaunchIntent', $static)
$initialIntent = $intent.GetValue($null)
$active = $sessionType.GetField('<NetRef>k__BackingField', $static)
$role = $sessionType.GetField('_role', $static)
$localReady = $sessionType.GetField('_localReady', $static)
$hostRole = [Enum]::Parse($role.FieldType, 'Host')
$clientRole = [Enum]::Parse($role.FieldType, 'Client')
$noneRole = [Enum]::Parse($role.FieldType, 'None')
$onRoleChanged = $coordinator.GetMethod('OnRoleChanged', $static)
$canLaunch = $nodeType.GetMethod('HasDifficultyConsent', $instance)
$bridgeField = $nodeType.GetField('_steamBridge', $instance)
$draw = $sessionType.GetMethod('DrawClientDifficulty', $static)
$ack = $nodeType.GetMethod('AcknowledgeDifficultyOptions', $instance)
$setReady = $sessionType.GetMethod('SetLocalReady', $static)
$handle = $nodeType.GetMethod('RunOneReceive', $instance)
$ui = $assembly.GetType('DeadCellsMultiplayerMod.MultiplayerModUI.Connection.ConnectionUI', $true)
$infoField = $ui.GetField('PendingInfos', $static)
$infos = $infoField.GetValue($null)
$overlay = $assembly.GetType('LobbyUi', $true)
$native = $assembly.GetType('LobbyUiNative', $true)
foreach ($name in 'PendingButtons', 'PendingInfos') { $native.GetField($name, $static).SetValue($null, $ui.GetField($name, $static)) }
$buttonType = $ui.GetNestedType('PendingButton', $instance)
foreach ($name in 'Label', 'Help', 'Enabled', 'Color', 'OnClick') {
    $native.GetField("B$name", $static).SetValue($null, $buttonType.GetField($name, $instance))
}
$native.GetField('IText', $static).SetValue($null, $ui.GetNestedType('PendingInfo', $instance).GetField('Text', $instance))
$inHostMenu = $sessionType.GetField('_inHostStatusMenu', $static)
$native.GetField('InHost', $static).SetValue($null, $inHostMenu)
$capture = $overlay.GetMethod('Capture', $static)
$overlayReady = $overlay.GetField('_allReady', $static)

function Set-TestField($target, [string]$name, $value) {
    $target.GetType().GetField($name, $instance).SetValue($target, $value)
}
function Use-Endpoint($node, $netRole, $pending, [bool]$ready) {
    $active.SetValue($null, $node)
    $role.SetValue($null, $netRole)
    $intent.SetValue($null, $pending)
    $localReady.SetValue($null, $ready)
}
function Feed($node, [string]$payload, $peer = $null) {
    $sender = if ($peer) { $peer.AssignedId } else { 1 }
    $data = $steamReader.Invoke($node, @($payload, $sender, $peer, [Threading.CancellationToken]::None))
    $data.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult() | Out-Null
    foreach ($line in $payload.Split([char]10)) {
        Assert-Value ($handle.Invoke($node, @($false)) -ceq $line) "did not apply $line"
    }
}
function Wire([string]$record) { $record.Substring($record.IndexOf(' ') + 1) }
function Show-Difficulty([bool]$ru) {
    $probe::Russian = $ru
    $infos.Clear()
    $script:displayed = $draw.Invoke($null, @($false))
    return ($infos | ForEach-Object Text) -join ' / '
}
function Run-Tags($bridge) {
    @($bridge.Delivered | ForEach-Object { if ($_ -match ' (RUNCOMMIT|RUNEXEC)\|') { $Matches[1] } }) -join ','
}

$server = New-TestServer
$client = New-Client $true
foreach ($node in $server, $client) { Set-TestField $node '_cts' ([Threading.CancellationTokenSource]::new()) }
Set-TestField $server 'ID' 1
Set-TestField $client 'ID' 2
Set-TestField $client '_hasRemote' $true
Set-TestField $client '_steamHostId' ([Steamworks.CSteamID]::new(101))
$clientBridge = [Reflection.DispatchProxy]::Create($bridgeField.FieldType, $recordingBridgeType)
$bridgeField.SetValue($client, $clientBridge)
$serverBridge = $bridgeField.GetValue($server)
$table = $nodeType.GetField('_steamClients', $instance).GetValue($server)
$world = $nodeType.GetField('_worldReplayed', $instance).GetValue($server)
$peer = New-TestPeer 101 2
$table.Add(2, $peer)
$null = $world.Add($peer)
Use-Endpoint $server $hostRole $initialIntent $true
$onRoleChanged.Invoke($null, @($noneRole, $hostRole))
$sessionType.GetMethod('PublishLobbyDifficulty', $static).Invoke($null, @($true))
$easyRev = $revision.GetValue($profile)
$firstOffer = Wire $serverBridge.Delivered[-1]
Assert-Value ($firstOffer -like "LAUNCHMODE|*`nCOPTS|$easyRev|0|1|0|3") 'host did not publish Easy new and Hard saved in one offer'

Use-Endpoint $client $clientRole $initialIntent $false
Feed $client $nodeType.GetMethod('BuildWelcomeLine', $static).Invoke($null, $null).Trim()
Feed $client $firstOffer
$firstEn = Show-Difficulty $false
$firstRu = Show-Difficulty $true
Assert-Value ($firstEn -ceq 'Difficulty: Easy' -and $firstRu -ceq 'Сложность: Лёгкая') "unexpected first offer EN=[$firstEn] RU=[$firstRu]"
Assert-Value ($ack.Invoke($client, @($displayed))) 'client did not accept displayed Easy'
$setReady.Invoke($null, @($true, $true, $false))

Use-Endpoint $server $hostRole $initialIntent $true
Feed $server (Wire $clientBridge.Delivered[-1]) $peer
$sessionType.GetMethod('ReceiveRemoteCoopState', $static).Invoke($null, @(2, 'fixture-world', $true))
Assert-Value ($canLaunch.Invoke($server, @($easyRev))) 'Easy approval did not reach host'
$continue = $sessionType.GetMethod('ContinueHostRun', $static)
$continue.Invoke($null, @($null))
$hardRev = $revision.GetValue($profile)
$hostIntent = $intent.GetValue($null)
Assert-Value ($hardRev -gt $easyRev -and $probe::NativeCalls -eq 0 -and !(Run-Tags $serverBridge) -and
    !$canLaunch.Invoke($server, @($hardRev))) 'Easy receipt authorized the host to continue Hard'
$displayReady = @(2, $true)
Assert-Value ($nodeType.GetMethod('TryGetRemoteReady', $instance).Invoke($server, $displayReady) -and !$displayReady[1]) 'host Ready pill kept the stale revision'
$inHostMenu.SetValue($null, $true)
$ui.GetMethod('AddPendingButton', $static).Invoke($null, @('Normal Mode', '', $true, 0xFFFFFF, [Action]{}, $false))
$capture.Invoke($null, $null)
Assert-Value (!$overlayReady.GetValue($null)) 'selectable Normal Mode button made the overlay claim all players are Ready'
$ui.GetField('PendingButtons', $static).GetValue($null).Clear()
$inHostMenu.SetValue($null, $false)
$action, $hardOffer = (Wire $serverBridge.Delivered[-1]).Split([char]10)
Use-Endpoint $client $clientRole $initialIntent $true
Feed $client $action
Assert-Value (!$localReady.GetValue($null) -and !$ack.Invoke($client, @($easyRev))) 'pending action kept Easy Ready'
Assert-Value ((Wire $clientBridge.Delivered[-1]) -ceq 'READY|2|0') 'Ready Off was not sent on the action change'
Feed $client $hardOffer
$changedEn = Show-Difficulty $false
$changedRu = Show-Difficulty $true
Assert-Value ($displayed -eq $hardRev -and $changedEn -like 'Difficulty: Hard*Press Ready again.' -and
    $changedRu -like 'Сложность: Сложная*Нажмите Готов ещё раз.') 'new revision did not show the actual Continue level'
Assert-Value ($ack.Invoke($client, @($displayed))) 'client did not accept displayed Hard'
$setReady.Invoke($null, @($true, $true, $false))
Use-Endpoint $server $hostRole $hostIntent $true
foreach ($record in ($clientBridge.Delivered | Select-Object -Skip 1)) { Feed $server (Wire $record) $peer }
$continue.Invoke($null, @($null))
Assert-Value ($canLaunch.Invoke($server, @($hardRev)) -and $probe::NativeCalls -eq 0) 'a Ready guest still let the host continue a manual slot'
# Alone, the host may. A guest that connects during the load has not accepted anything and cannot enter
# this run. The commit must not wait for it: RUNCOMMIT is what tells it to leave.
$remotes = $nodeType.GetField('_remotes', $instance).GetValue($server)
$null = $world.Remove($peer)
$peer.Retire()
$null = $table.Remove(2)
$remotes.Clear()
$continue.Invoke($null, @($null))
Assert-Value ($probe::NativeCalls -eq 1) 'the host alone could not continue its slot'
$peer = New-TestPeer 103 2
$table.Add(2, $peer)
$null = $world.Add($peer)
Assert-Value (!$canLaunch.Invoke($server, @($hardRev))) 'the late guest already consented'
$body = $sessionType.GetMethod('CommitHostContinuedRun', $static)
Assert-Value ($body.Invoke($null, @($server, 42, 'PrisonStart', 0, 0))) 'continued run did not commit'
Wait-PeerWrites $peer
$currentDescriptor = $coordinator.GetMethod('GetCurrentHostDescriptor', $static)
Assert-Value ($currentDescriptor.Invoke($null, $null).CoopDifficulty -eq 3 -and (Run-Tags $serverBridge) -ceq 'RUNCOMMIT,RUNEXEC') 'committed Continue did not retain the approved save level'
Write-Host "PASS ordinary Continue revoked Easy revision=$easyRev, refused Hard revision=$hardRev with a Ready guest, then launched it for the host alone. EN/RU first and changed notices verified."

$profileType.GetMethod('EndRun', $instance).Invoke($profile, @('fixture-reset')) | Out-Null
$onRoleChanged.Invoke($null, @($hostRole, $noneRole))
$onRoleChanged.Invoke($null, @($noneRole, $hostRole))
$probe::NativeCalls = 0
$prepare = $sessionType.GetMethod('PrepareHostDifficultyLaunch', $static)
$newGame = [Enum]::Parse($prepare.GetParameters()[0].ParameterType, 'NewGame')
$null = $prepare.Invoke($null, @($newGame, $true, $false))
$customRev = $revision.GetValue($profile)
Feed $server "COPTACK|$customRev`nREADY|2|1" $peer
Assert-Value ($canLaunch.Invoke($server, @($customRev))) 'original seat was not ready before replacement'
$null = $world.Remove($peer)
$peer.Retire()
$table.Remove(2) | Out-Null
$peer = New-TestPeer 102 2
$table.Add(2, $peer)
$null = $world.Add($peer)
$oldTags = Run-Tags $serverBridge
$confirm = 'Hook_TitleScreen_confirmNewGame'
$probe::InvokeTitleHook($sessionType, $confirm, $true)
$probe::InvokeTitleHook($sessionType, 'Hook_TitleScreen_startNewGame', $true)
Assert-Value ($probe::NativeCalls -eq 0 -and !$canLaunch.Invoke($server, @($customRev))) 'replacement reached the native Custom Mode launch'
$commit = $sessionType.GetMethod('CommitHostRunLaunchFromHook', $static)
$refused = $false
try { $null = $commit.Invoke($null, @(1234, 2, 'dc.LaunchMode+NewGame', $null)) }
catch { $refused = $_.Exception.InnerException -is [InvalidOperationException] }
Wait-PeerWrites $peer
Assert-Value ($refused -and (Run-Tags $serverBridge) -ceq $oldTags) 'unacknowledged seat got a commit or execute'
Feed $server "COPTACK|$customRev`nREADY|2|1" $peer
$probe::InvokeTitleHook($sessionType, $confirm, $true)
Assert-Value ($probe::NativeCalls -eq 1) 'replacement remained blocked after accepting'
$desc = $commit.Invoke($null, @(1234, 2, 'dc.LaunchMode+NewGame', $null))
Wait-PeerWrites $peer
Assert-Value ($desc.CoopDifficulty -eq 1 -and (Run-Tags $serverBridge) -ceq "$oldTags,RUNCOMMIT,RUNEXEC") 'Custom launch did not publish Easy after new consent'
Write-Host "PASS Custom Mode replacement revision 0 blocked both native hooks and emitted zero launch records. Revision $customRev Ready allowed Easy RUNCOMMIT and RUNEXEC."

$manifestType = $assembly.GetType('TwinCells.Pairs.PairManifest', $true)
$manifest = [Text.Json.JsonSerializer]::Deserialize(
    '{"Generation":4,"HasRun":true,"Summary":{"Level":"PrisonStart","BossCells":2,"SavedUtc":"2026-12-03T08:30:00.0000000+00:00","CoopDifficulty":3}}',
    $manifestType, [Text.Json.JsonSerializerOptions]$null)
$pairHead = $sessionType.GetMethod('PairHeadInfo', $static)
foreach ($ru in $false, $true) {
    $infos.Clear()
    $pairHead.Invoke($null, @($manifest, $ru))
    $capture.Invoke($null, $null)
    $summary = $overlay.GetField('_pairHead', $static).GetValue($null)
    $saved = if ($ru) { 'Последняя контрольная точка: Обычный - Сложная' } else { 'Last checkpoint: Ordinary - Hard' }
    Assert-Value ($summary -clike "$saved - PrisonStart*" -and $summary -ceq $infos[0].Text) 'overlay dropped or truncated PAIR HEAD before rendering'
    Write-Host "PASS overlay captured complete PAIR HEAD ru=$ru [$summary]"
}
$infos.Clear()
$capture.Invoke($null, $null)
Assert-Value ($null -eq $overlay.GetField('_pairHead', $static).GetValue($null)) 'PAIR HEAD leaked onto ordinary lobby'
