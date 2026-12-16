[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build,[string]$RefDir,[switch]$Measure,
      [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-fix2-$PID"))
$ErrorActionPreference='Stop'
& "$PSScriptRoot/Test-SharedLootFix1.ps1" -Build $Build -RefDir $RefDir -WorkDir $WorkDir -Measure:$Measure -Fix2
if ($LASTEXITCODE) { exit $LASTEXITCODE }
if (!$Measure) {
    $argsForScorer=@{
        HostLog=Join-Path $WorkDir host.log
        ClientLog=Join-Path $WorkDir client.log
        Manifest=Join-Path $WorkDir manifest.csv
        Scope=Get-Content -Raw (Join-Path $WorkDir scope.txt)
        HostFloor=Join-Path $WorkDir host-floor.json
    }
    $checker=Join-Path $PSScriptRoot '../native/shared-loot/Compare-Receipts.ps1'
    & $checker @argsForScorer -ClientFloor (Join-Path $WorkDir client-floor.json)
    try {
        & $checker @argsForScorer -ClientFloor (Join-Path $WorkDir client-extra.json)
        throw 'Accepted the extra unbound client actor'
    } catch {
        if ($_.Exception.Message -cne 'client floor expected 2 actors, observed 3') { throw }
        "PASS native floor counterexample rejected: $($_.Exception.Message)"
    }
}
