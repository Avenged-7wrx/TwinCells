[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build)
$ErrorActionPreference='Stop'
$failed=0
foreach ($case in 'TxPickerMenuCancel','TxPickerMenuQuitHost','TxQuitUncut','TxQuitSaved') {
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $case -WorkDir (Join-Path ([IO.Path]::GetTempPath()) "tc-restfix-$PID-$case")
    if ($LASTEXITCODE) { $failed++ }
}
"RESTFIX swap and quit failures=$failed"
exit [int]($failed -ne 0)
