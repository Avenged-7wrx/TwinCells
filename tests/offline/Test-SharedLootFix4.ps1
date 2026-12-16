[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
      [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-fix4-$PID"),
      [ValidateSet('All','Money','EarlyCell','ClosedCell','Divergent','Retired','Drift','Late','Boss','BossAnimation','BossReward','GemOff','GemExit','HostPending','HostFinal','Cold','Restart','Publication','SameFrameDoor','BossExpiry','BossMixed','BossClaim','BossHits')][string]$Case='All',
      [int]$Generation=0)
$ErrorActionPreference='Stop'
$exe=Join-Path $PSHOME 'pwsh.exe'
if ($Case -eq 'All') {
    $failures=0
    foreach($row in 'Money','EarlyCell','ClosedCell','Divergent','Retired','Drift','Late','Boss','BossAnimation','BossReward','GemOff','GemExit','HostPending','HostFinal','Cold','Restart','Publication') {
        & $exe -NoProfile -File $PSCommandPath -Build $Build -WorkDir (Join-Path $WorkDir $row) -Case $row
        if($LASTEXITCODE){$failures++}
    }
    Write-Output "fix4 cases=17 failures=$failures"
    exit [int]($failures -ne 0)
}
if ($Case -eq 'Cold' -and !$Generation) {
    foreach ($g in 1..3) {
        & $exe -NoProfile -File $PSCommandPath -Build $Build -WorkDir $WorkDir -Case Cold -Generation $g
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
    }
    exit 0
}
$caseName=$Case
$fixtureRoot=$WorkDir
$env:TEMP=Join-Path $fixtureRoot "tmp-$Generation"
$env:TMP=$env:TEMP
$null=New-Item $env:TEMP -ItemType Directory -Force
$fixture=@(& "$PSScriptRoot/Test-SharedLootFix1.ps1" -Build $Build -WorkDir $fixtureRoot -RefDir $RefDir -Fix4Library)[-1]
. "$PSScriptRoot/Test-LobbySequences.ps1" -Build $Build -RefDir $RefDir -WorkDir $fixtureRoot -FixtureOnly -SeparateProfiles
try {
    $probe::IsolateClientLaunch($sessionType,$hooks)
    $fixture::GameBoot()
    $resume=$Generation -gt 1
    $steam=$false
    Setup-Lobby Normal 1
    $seat=$seats[0]
    $controls=[Collections.Generic.Queue[object]]::new()
    $launches=[Collections.Generic.List[bool]]::new()
    $pairTrace=[Collections.Generic.List[string]]::new()
    $hostPath=Join-Path $fixtureRoot $(if($resume){'B'}else{'A'})
    $clientPath=Join-Path $fixtureRoot $(if($resume){'A'}else{'B'})
    $left=New-PairEndpoint $hostSide $seat $true $hostPath $false $controls $pairTrace $launches -SwapPlayers:$resume -OnLaunch ([Action[string,bool]]$fixture::QueuePairLaunch)
    $right=New-PairEndpoint $seat.Client $seat $false $clientPath $false $controls $pairTrace $launches -SwapPlayers:$resume
    $fixture::ArmHost($hostSide.Node,$left.Session)
    Feed $seat.Client @($welcome,'RESTART|baseline|0|0|0')
    $baseline=@(Read-Writes $seat.Client | Where-Object {$_ -ceq 'RESTART|ack|0'})
    Assert-Value ($baseline.Count -eq 1) 'framed restart baseline was not acknowledged'
    Feed $hostSide $baseline $seat
    $fixture::WireIdentity($hostSide.Node,$seat.Client.Node,$seat.Physical.PSObject.BaseObject)
    $start=$exchangeType.GetMethod('Start',$instance)
    foreach($endpoint in $left,$right){$start.Invoke($endpoint.Exchange,$null)}
    Relay-PairExchange
    $buttons=$ui.GetField('PendingButtons',$static).GetValue($null)
    $drawPair=$sessionType.GetMethod('DrawPairPanel',$static)
    $probe::IsolatePairPanel($sessionType)
    function Click-Panel($side,[bool]$server,[string]$label) {
        Use-Side $side
        $buttons.Clear()
        $infos.Clear()
        Assert-Value ($drawPair.Invoke($null,@($null,$server))) 'PAIR panel unavailable'
        $button=@($buttons | Where-Object Label -ceq $label)
        Assert-Value ($button.Count -eq 1 -and $button[0].Enabled) "menu action '$label' unavailable (visible $($buttons.Label -join ', '))"
        $button[0].OnClick.Invoke()
    }
    if(!$resume){Click-Panel $hostSide $true 'Mode (new run): Ordinary'}
    Host-Offer $true
    Feed $seat.Client (@(Read-Offer $seat)[-1])
    $null=Relay-Ready $seat
    Click-Panel $seat.Client $false 'Ready: Off'
    $null=Relay-Ready $seat
    Check-Consent $true 'Shared Loot menu consent'
    $playLabel=if($resume){'Continue'}else{'New run for this pair'}
    Click-Panel $hostSide $true $playLabel
    Drain-Exchange $left
    Relay-PairExchange
    $hostLoot=Read-Property $left.Exchange 'PlaysSharedLoot'
    $peerLoot=Read-Property $right.Exchange 'PlaysSharedLoot'
    Assert-Value ($launches.Count -eq 1 -and $launches[0] -eq $resume -and $hostLoot -and $peerLoot) "PAIR PLAY/ACK launches=$($launches.Count) host=$hostLoot peer=$peerLoot tags=$((@($pairTrace | ForEach-Object {$_.Split('|')[0]}) -join ','))"
    Use-Side $hostSide
    Assert-Value ($mainActions.ContainsKey('pair:action')) 'no queued PAIR launch'
    $mainActions['pair:action'].Invoke()
    if ($resume){$fixture::LoadConfirmedFloor()}
    if ($resume){
        Assert-Value ($continueCommit.Invoke($null,@($hostSide.Node,123,'fixture',0,$hostSide.Slot))) 'decoded Continue commit refused'
        $wire=@(Read-Writes $hostSide $seat | Where-Object { $_ -cmatch '^RUN(COMMIT|EXEC)\|' })
        Assert-Value ($wire.Count -eq 2) 'Continue launch record count'
    }else{$wire=@(New-PairCommit $false)}
    $fixture::HostCommitted($hostSide.Node,$seat.Physical.PSObject.BaseObject,($caseName -eq 'Cold' -and $resume))
    $hostCoordinator=Save-Coordinator
    Use-Side $seat.Client
    $onRoleChanged.Invoke($null,@($localRole.None,$localRole.Client))
    $ack=Receive-PairCommit $wire
    $ackLine=$ack.WireLine
    Assert-Value ($ack.Accepted) 'real RUNCOMMIT refused'
    $fixture::ArmClient($seat.Client.Node,$right.Session)
    $mainActions['game:difficulty-client-run'].Invoke()
    $fixture::ClientCommitted()
    $clientCoordinator=Save-Coordinator
    Restore-Coordinator $hostCoordinator
    Feed $hostSide @($ackLine) $seat
    Assert-Value ($coord.GetField('_ackAccepted',$static).GetValue($null) -and
        $coord.GetField('_ackSequence',$static).GetValue($null) -eq $ack.Sequence) 'host did not receive the client RUNACK'
    Restore-Coordinator $clientCoordinator
    Use-Side $seat.Client
    $fixture::WireReader([Func[bool,string[]]]{param($fromHost)
        if($fromHost){return ,([string[]]@(Read-Writes $hostSide $seat))}
        return ,([string[]]@(Read-Writes $seat.Client))
    })
    Write-Output "VERIFIED menu Ready -> $playLabel -> PAIR_PLAY/ACK -> RUNCOMMIT/EXEC/ACK; both actual run receivers case=$caseName generation=$Generation"
    if ($caseName -in 'BossExpiry','BossMixed','BossClaim','BossHits') { $fixture::WorldBossCase($caseName) }
    else { $fixture::PlayCase($caseName,$Generation,$fixtureRoot) }
    Write-Output "PASS $caseName generation=$Generation"
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    Write-Output $_.ScriptStackTrace
    exit 1
} finally {
    if($left){$left.Session.Dispose()}
    if($right){$right.Session.Dispose()}
    $tcpClient.Dispose()
    $tcpOther.Dispose()
    $listener.Stop()
}
