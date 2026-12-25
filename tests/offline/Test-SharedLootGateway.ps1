# SL5 batch 1 gateway regressions (project plan, SL5 batch 1, section 3): R1-R6 and R8 from the real PAIR menu on both simulated PCs.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
      [string]$HlbootDat,
      [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-gate-$PID"),
      [ValidateSet('All','GateOrder','GateDeny','GateExclusions','GateRecycle','GateEquipment','GatePointer','ImageUnknown','ImageDuplicate','ImageMissing','Costs','R6CellDivergent','R6HostLinkLoss','R6HostNotification','R6FirstScope','R6GorgerReset','R6GorgerExit','R6GorgerOff','R6GorgerLive','TxHost','TxClient','TxSave','TxDepart','TxDepartAsk','TxDepartDeadline','TxDepartCross','TxDepartEnd','TxDepartLink','TxDepartFault','TxDepartOvertake','TxDepartLegacy','TxDepartOld','TxDepartStale','TxDepartLost','TxDepartLostDisk','TxDepartLostAsk','TxAbort','TxCancel','TxAfter','TxBounds','TxRecut','TxTimeout','TxPickerMenuCancel','TxPickerMenuQuitHost','TxLocalSaleHost','TxLocalSaleClient','TxWalletHost','TxWalletClient','TxWalletReconnect','TxWalletDeathGold','TxWalletGuestGold','TxWalletGuestFault','TxWalletCosts','TxRestart','TxDoor','TxCut','TxDeferred','TxChoices','TxNoEffect','TxPickerGoldHost','TxPickerGoldClient','TxPickerGemHost','TxPickerGemClient','TxPickerCellHost','TxPickerCellClient','TxPickerCellDoor','TxPickerDoorOrder','TxPickerDoorLateDone','TxPickerDoorLinkLoss','TxPickerDoorReturn','TxPickerGemBacklog','TxPickerEquipmentHost','TxPickerEquipmentClient','TxPickerMenuHost','TxPickerMenuClient','TxPickerMenuEarly','TxPickerMenuSave','TxPickerMenuSaveLater','TxPickerFloorContinueHost','TxPickerChestContinueHost','TxCosts','TxProfile','TxGemCut','TxEquipmentHost','TxEquipmentClient','TxAloneDoor','TxAlonePortal','TxAloneRoom','TxAloneCut','TxAloneRestart','TxAloneRejoin','TxAloneRejoinNext','TxRoomHostAlone','TxRoomGuestAlone','TxRoomSameTime','TxRoomStale','TxRoomCells','TxRoomLostCells','TxRoomReturn','TxRoomFixtures','TxRoomWallet','TxRoomDoor','TxRoomSave','TxRoomWire','TxRoomIdle','TxRoomCrossing','TxRoomLateGrant','TxRoomChest','TxRoomBoth','TxRoomNextFloor','TxRoomFirstFloor','TxRoomRestart','TxRoomRift','TxRoomMenu','TxRoomKill','TxRoomFight','TxRoomBoss','TxRoomGem','TxRoomGemSave','TxRoomGemTicket','TxRoomGemApart','TxRoomNugget','TxRoomNuggetApart','TxRoomNuggetTicket','TxRoomPile','TxRoomWall','TxRoomWallApart','TxRoomWallSeen','TxRoomSecrets','TxRoomFire','TxRoomYolo','TxRoomGift','TxRoomDoorSpent','TxRoomDoorBreak','TxRoomDoorGift','TxRoomPurse','TxRoomPurseLate','TxRoomMoneyOff','TxRoomMoneyWire','TxRoomMoneyLink','TxQuitGuestApart','TxQuitHostApart','TxQuitInviteGuest','TxQuitInviteHost','TxQuitUncut','TxQuitSaved','TxQuitOff','TxQuitEnded','TxQuitAfterGuest','TxQuitOffEarly','TxQuitHostFinished','TxQuitSceneHost','TxQuitSceneShort','TxQuitSceneTwice','TxQuitSceneBegins','TxQuitSceneCheckpoint','TxQuitSceneOwnGuest','TxQuitSceneOwnHost','TxQuitSceneBoth','TxQuitSceneForced','TxQuitSceneNative','TxQuitSceneDoor','TxQuitSceneDoorTwice','TxQuitSceneGuestDoor','TxQuitSceneCrossing','TxQuitSceneCrossingAway','TxQuitSceneBack','TxQuitScenePopup','TxQuitSceneAlone')][string]$Case='All',
      [int]$Generation=0, [switch]$ReversePlayers)
$ErrorActionPreference='Stop'
# Nested transaction cases run in a fresh process. Use the same detached
# bytecode as Test-PairNative when the parent didn't pass an explicit path.
if (!$HlbootDat -and ($Case -like '*Continue*' -or $Case -eq 'R6CellDivergent')) {
    $cfg=Get-Content -Raw (Join-Path $PSScriptRoot '../../build/local.json') | ConvertFrom-Json
    $HlbootDat=Join-Path (Split-Path $cfg.SteamApi64 -Parent) 'hlboot.dat'
}
$exe=Join-Path $PSHOME 'pwsh.exe'
if ($Case -eq 'All') {
    $failures=0
    foreach($row in 'GateOrder','GateDeny','GateExclusions','GateRecycle','GateEquipment','GatePointer','ImageUnknown','ImageDuplicate','ImageMissing') {
        & $exe -NoProfile -File $PSCommandPath -Build $Build -WorkDir (Join-Path $WorkDir $row) -Case $row
        if($LASTEXITCODE){$failures++}
    }
    Write-Output "gateway cases=9 failures=$failures"
    exit [int]($failures -ne 0)
}
$caseName=$Case
$fixtureRoot=$WorkDir
$env:TEMP=Join-Path $fixtureRoot "tmp-$Generation"
$env:TMP=$env:TEMP
$null=New-Item $env:TEMP -ItemType Directory -Force
$review=$Case.StartsWith('R6')
$tx=$Case.StartsWith('Tx')
$fixture=@(& "$PSScriptRoot/Test-SharedLootFix1.ps1" -Build $Build -WorkDir $fixtureRoot -RefDir $RefDir -GatewayLibrary -PickupReview:$review -TransactionLibrary:$tx)[-1]
. "$PSScriptRoot/Test-LobbySequences.ps1" -Build $Build -RefDir $RefDir -WorkDir $fixtureRoot -FixtureOnly -SeparateProfiles
try {
    $probe::IsolateClientLaunch($sessionType,$hooks)
    if ($tx -and $caseName -notin 'TxChoices','TxGemCut') { $fixture::TransactionBoot() }
    $fixture::GameBoot()
    if(!$review){$fixture::GatewayBoot()}
    if($caseName -in 'Costs','TxAfter'){$fixture::GatewayOrdinaryCosts('fresh')}
    $resume=$Generation -gt 1
    $steam=$false
    Setup-Lobby Normal 1
    $seat=$seats[0]
    $controls=[Collections.Generic.Queue[object]]::new()
    $launches=[Collections.Generic.List[bool]]::new()
    $pairTrace=[Collections.Generic.List[string]]::new()
    $hostPath=Join-Path $fixtureRoot $(if($resume){'B'}else{'A'})
    $clientPath=Join-Path $fixtureRoot $(if($resume){'A'}else{'B'})
    $left=New-PairEndpoint $hostSide $seat $true $hostPath $false $controls $pairTrace $launches -SwapPlayers:($resume -or $ReversePlayers) -OnLaunch ([Action[string,bool]]$fixture::QueuePairLaunch)
    $right=New-PairEndpoint $seat.Client $seat $false $clientPath $false $controls $pairTrace $launches -SwapPlayers:($resume -or $ReversePlayers)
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
    $fixture::HostCommitted($hostSide.Node,$seat.Physical.PSObject.BaseObject)
    $hostCoordinator=Save-Coordinator
    Use-Side $seat.Client
    $onRoleChanged.Invoke($null,@($localRole.None,$localRole.Client))
    $ack=Receive-PairCommit $wire
    $ackLine=$ack.WireLine
    Assert-Value ($ack.Accepted) 'real RUNCOMMIT refused'
    $fixture::ArmClient($seat.Client.Node,$right.Session)
    $mainActions['game:difficulty-client-run'].Invoke()
    if($caseName -eq 'R6FirstScope'){$fixture::HoldClientEpoch()}elseif($caseName -in 'TxRoomFirstFloor','TxWalletGuestGold','TxWalletGuestFault'){$fixture::HoldGuest()}else{$fixture::ClientCommitted()}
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
    if($review){
        if($caseName -eq 'R6CellDivergent'){$fixture::ReadCellPrefix([IO.Path]::GetFullPath($HlbootDat))}
        $fixture::RunPickupReview($caseName)
    }elseif($caseName -eq 'TxCancel'){
        Restore-Coordinator $hostCoordinator
        Use-Side $hostSide
        $fixture::BeforeCancel($true)
        $sessionType.GetMethod('CancelHostStructuredLaunch',$static).Invoke($null,@([int]$ack.Sequence,'offline'))
        $cancel=@(Read-Writes $hostSide $seat | Where-Object {$_ -cmatch '^RUNCANCEL\|'})
        Assert-Value ($cancel.Count -eq 1) 'host did not send RUNCANCEL'
        $fixture::AfterCancel($true)
        Restore-Coordinator $clientCoordinator
        Use-Side $seat.Client
        $fixture::BeforeCancel($false)
        $sessionType.GetMethod('ReceiveRunLaunchCancelPayload',$static).Invoke($null,@($cancel[0].Split('|',2)[1]))
        $fixture::AfterCancel($false)
    }elseif($caseName -eq 'TxAbort'){
        foreach($fromHost in @($true,$false)){
            $ep=if($fromHost){$left}else{$right}
            $physical=if($fromHost){$seat.Physical.PSObject.BaseObject}else{$null}
            Use-Side $ep.Side
            $fixture::BeforeAbort($fromHost,[bool]$ReversePlayers)
            Retire-Endpoint $ep $physical
            $fixture::AfterAbort($fromHost,[bool]$ReversePlayers)
        }
    }elseif($tx){
        # These two end in the save and Continue of the pair, whose codec follows the pinned serializers.
        if($caseName -like '*Continue*'){$fixture.Assembly.GetType('PairShapeChecks',$true)::Run([IO.Path]::GetFullPath($HlbootDat))}
        $fixture::TransactionCase($caseName)
        if ($caseName -eq 'TxBounds') {
            foreach ($endpoint in $left,$right) {
                Use-Side $endpoint.Side
                $node=$endpoint.Side.Node
                $link=$linkField.GetValue($node)
                $off=$link.GetType().GetField('LootOff',$instance)
                Assert-Value ($off.GetValue($link)) 'OFF must hold for the faulted run'
                $node.GetType().GetMethod('PairAtTitle',$instance).Invoke($node,$null)
                Assert-Value ($off.GetValue($link)) 'OFF cleared before the worker left PLAY'
                Drain-Exchange $endpoint
                Assert-Value (!$off.GetValue($link) -and $linkField.GetValue($node) -eq $link) 'OFF survived title on the same connection'
            }
            Write-Output 'VERIFIED both workers reset OFF at title on the original links'
        }
        if ($caseName -in 'TxDepart','TxDepartAsk') {
            # ASK can reach the guest on either side of the loot receipt.
            $refresh=$exchangeType.GetMethod('Refresh',$instance)
            $refresh.Invoke($left.Exchange,$null)
            Relay-PairExchange
            Assert-Value (@($pairTrace | Where-Object { $_ -cmatch '^PAIR_ASK\|' }).Count -gt 0) 'no ASK for departure'
            $fixture::DepartAtTitle()
            $title=$exchangeType.GetMethod('AtTitle',$instance)
            $title.Invoke($right.Exchange,$null)
            $title.Invoke($left.Exchange,$null)
            Relay-PairExchange
            Assert-Value (@($pairTrace | Where-Object { $_ -cmatch '^PAIR_HERO\|' }).Count -gt 0) 'no addressed answer'
            $fixture::DepartContinue()
        }
        if($caseName -in 'TxWalletReconnect','TxAloneRejoin','TxAloneRejoinNext'){ . "$PSScriptRoot/fixtures/SharedLootRelink.ps1" }
    }else{$fixture::GatewayCase($caseName)}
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
