# Run the shipping receive pump inside the two-seat Shared Loot fixture, once per switch value.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('Both','Off','On')][string]$Mode='Both')
$ErrorActionPreference='Stop'
if (!$RefDir) { $RefDir=(Get-Content -Raw "$PSScriptRoot/../../build/local.json" | ConvertFrom-Json).RefDir }
$root=[IO.Directory]::CreateTempSubdirectory('tc-fence-loop-').FullName
$tests="$root/tests/offline"
$null=New-Item -ItemType Directory -Force $tests,"$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/gates/Compile-InMemory.ps1" -Destination "$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/retarget-gameproxy.ps1" -Destination "$root/build"
Copy-Item -LiteralPath "$PSScriptRoot/fixtures" -Destination $tests -Recurse
foreach($file in 'Test-LobbySequences.ps1','Test-SharedLootFix1.ps1','Test-SharedLootGateway.ps1'){
    Copy-Item -LiteralPath "$PSScriptRoot/$file" -Destination $tests
}
# Add only a private dispatch entry, as in Test-ExitFenceFlush.
function Add-FenceCase($file,$anchor,$insert){
    $body=[IO.File]::ReadAllText($file)
    if($body.Split($anchor,[StringSplitOptions]::None).Length -ne 2){throw "Missing unique case entry in $file"}
    [IO.File]::WriteAllText($file,$body.Replace($anchor,$insert+$anchor))
}
Add-FenceCase "$tests/Test-SharedLootGateway.ps1" "'TxHost'," "'TxFenceLoop',"
Add-FenceCase "$tests/fixtures/SharedLootTransactions.cs" 'if(row=="TxAfter")' 'if(row=="TxFenceLoop"){FenceLoop();return;} '
Copy-Item -LiteralPath "$tests/fixtures/FenceLoop.cs" -Destination "$tests/fixtures/SharedLootGatewayFenceLoop.cs"
$old=$env:TC_RX_FENCE_LOOP
$errors=0
try {
    foreach ($arm in 'Off','On'){
        if ($Mode -ne 'Both' -and $Mode -ne $arm) { continue }
        $env:TC_RX_FENCE_LOOP=if ($arm -eq 'On') { '1' } else { $null }
        $lines=@(& "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-SharedLootGateway.ps1" -Build $Build -Case TxFenceLoop -RefDir $RefDir -WorkDir "$root/pair-$arm")
        $lines
        $passed=@($lines -like "LOOP PASS *").Count
        $failed=@($lines -like "LOOP FAIL *").Count
        "fence loop mode=$arm pass=$passed fail=$failed"
        if ($LASTEXITCODE -ne 0 -or $failed -ne 0 -or $passed -ne 37) { $errors++ }
    }
} finally { $env:TC_RX_FENCE_LOOP=$old }
exit [int]($errors -ne 0)
