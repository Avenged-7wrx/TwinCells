[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-transactions-$PID"))
$ErrorActionPreference='Stop'
$cases='TxHost','TxClient','TxSave','TxDepart','TxDepartAsk','TxDepartDeadline','TxDepartCross','TxDepartEnd','TxDepartLink','TxDepartFault','TxDepartOvertake','TxDepartOld','TxDepartStale','TxDepartLost','TxDepartLostDisk','TxDepartLostAsk','TxAbort','TxCancel','TxBounds','TxRecut','TxTimeout','TxPickerMenuCancel','TxPickerMenuQuitHost','TxLocalSaleHost','TxLocalSaleClient','TxWalletHost','TxWalletClient','TxWalletReconnect','TxWalletDeathGold','TxWalletGuestGold','TxWalletGuestFault','TxRestart','TxDoor','TxCut','TxDeferred','TxChoices','TxNoEffect','TxPickerGoldHost','TxPickerGoldClient','TxPickerGemHost','TxPickerGemClient','TxPickerCellHost','TxPickerCellClient','TxPickerCellDoor','TxPickerDoorOrder','TxPickerDoorLateDone','TxPickerDoorLinkLoss','TxPickerDoorReturn','TxPickerGemBacklog','TxPickerEquipmentHost','TxPickerEquipmentClient','TxPickerMenuHost','TxPickerMenuClient','TxPickerMenuEarly','TxPickerMenuSave','TxPickerMenuSaveLater','TxPickerFloorContinueHost','TxPickerChestContinueHost','TxEquipmentHost','TxEquipmentClient','TxGemCut','TxAloneDoor','TxAlonePortal','TxAloneRoom','TxAloneCut','TxAloneRestart','TxAloneRejoin','TxAloneRejoinNext','TxRoomHostAlone','TxRoomGuestAlone','TxRoomSameTime','TxRoomStale','TxRoomCells','TxRoomLostCells','TxRoomReturn','TxRoomFixtures','TxRoomWallet','TxRoomDoor','TxRoomSave','TxRoomWire','TxRoomIdle','TxRoomCrossing','TxRoomLateGrant','TxRoomChest','TxRoomBoth','TxRoomNextFloor','TxRoomFirstFloor','TxRoomRestart','TxRoomRift','TxRoomMenu','TxRoomKill','TxQuitGuestApart','TxQuitHostApart','TxQuitInviteGuest','TxQuitInviteHost','TxQuitUncut','TxQuitSaved','TxQuitOff','TxQuitEnded','TxQuitAfterGuest','TxQuitOffEarly','TxQuitHostFinished','TxQuitSceneHost','TxQuitSceneShort','TxQuitSceneTwice','TxQuitSceneBegins','TxQuitSceneCheckpoint','TxQuitSceneOwnGuest','TxQuitSceneOwnHost','TxQuitSceneBoth','TxQuitSceneForced','TxQuitSceneNative','TxQuitSceneDoor','TxQuitSceneDoorTwice','TxQuitSceneGuestDoor','TxQuitSceneCrossing','TxQuitSceneCrossingAway','TxQuitSceneBack','TxQuitScenePopup','TxQuitSceneAlone'
$failed=0
foreach($name in $cases){
    # The pair save's patched generic call sites stay in place only without tiered compilation (see Test-PairFloorItems.ps1).
    $tiered=$env:DOTNET_TieredCompilation
    if($name -like '*Continue*'){$env:DOTNET_TieredCompilation='0'}
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -WorkDir (Join-Path $WorkDir $name)
    $env:DOTNET_TieredCompilation=$tiered
    if($LASTEXITCODE){$failed++}
}
$reversed='TxWalletHost','TxWalletClient','TxWalletReconnect','TxHost','TxClient','TxSave','TxDepart','TxDepartAsk','TxAbort','TxCancel','TxRestart','TxDoor'
foreach($name in $reversed) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -ReversePlayers -WorkDir (Join-Path $WorkDir "$name-reversed")
    if($LASTEXITCODE){$failed++}
}
"transactions cases=$($cases.Count + $reversed.Count) failures=$failed"
exit [int]($failed -ne 0)
