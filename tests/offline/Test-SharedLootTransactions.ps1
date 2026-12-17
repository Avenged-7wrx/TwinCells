[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-transactions-$PID"))
$ErrorActionPreference='Stop'
$cases='TxHost','TxClient','TxSave','TxDepart','TxDepartAsk','TxDepartDeadline','TxDepartCross','TxDepartEnd','TxDepartLink','TxDepartFault','TxDepartOvertake','TxDepartOld','TxDepartStale','TxAbort','TxCancel','TxBounds','TxRecut','TxTimeout','TxPickerMenuCancel','TxLocalSaleHost','TxLocalSaleClient','TxWalletHost','TxWalletClient','TxWalletReconnect','TxRestart','TxDoor','TxCut','TxDeferred','TxChoices','TxNoEffect','TxPickerGoldHost','TxPickerGoldClient','TxPickerGemHost','TxPickerGemClient','TxPickerCellHost','TxPickerCellClient','TxPickerCellDoor','TxPickerDoorOrder','TxPickerDoorLateDone','TxPickerDoorLinkLoss','TxPickerDoorReturn','TxPickerGemBacklog','TxPickerEquipmentHost','TxPickerEquipmentClient','TxPickerMenuHost','TxPickerMenuClient','TxPickerMenuEarly','TxEquipmentHost','TxEquipmentClient','TxGemCut'
$failed=0
foreach($name in $cases){
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -WorkDir (Join-Path $WorkDir $name)
    if($LASTEXITCODE){$failed++}
}
$reversed='TxWalletHost','TxWalletClient','TxWalletReconnect','TxHost','TxClient','TxSave','TxDepart','TxDepartAsk','TxAbort','TxCancel','TxRestart','TxDoor'
foreach($name in $reversed) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -ReversePlayers -WorkDir (Join-Path $WorkDir "$name-reversed")
    if($LASTEXITCODE){$failed++}
}
"transactions cases=$($cases.Count + $reversed.Count) failures=$failed"
exit [int]($failed -ne 0)
