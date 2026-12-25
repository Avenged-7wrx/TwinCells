# NET13-GAMEFIXC: one set of rewards and one bank. The rows are in fixtures/SharedLootMoney.cs and run on two seats through the real
# PAIR menu, gateway, ledger and wire. TxRoomMoneyOff and TxRoomMoneyWire guard what must not change and are green on the base DLL.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-money-$PID"))
$ErrorActionPreference='Stop'
$cases='TxRoomFight','TxRoomBoss','TxRoomGem','TxRoomGemSave','TxRoomGemTicket','TxRoomGemApart','TxRoomNugget','TxRoomNuggetApart',
    'TxRoomNuggetTicket','TxRoomPile','TxRoomWall','TxRoomWallApart','TxRoomWallSeen','TxRoomSecrets','TxRoomFire','TxRoomYolo','TxRoomGift','TxRoomDoorSpent',
    'TxRoomDoorBreak','TxRoomDoorGift','TxRoomPurse',
    'TxRoomPurseLate','TxRoomMoneyOff','TxRoomMoneyWire','TxRoomMoneyLink'
$failed=0
foreach($name in $cases){
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -WorkDir (Join-Path $WorkDir $name)
    if($LASTEXITCODE){$failed++}
}
"money cases=$($cases.Count) failures=$failed"
exit [int]($failed -ne 0)
