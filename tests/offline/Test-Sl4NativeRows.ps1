[CmdletBinding()]
param([string]$Build, [string]$Sheet=(Join-Path $PSScriptRoot '../../docs/shared-loot/SL4-ROWS.md'),
      [string]$Checker=(Join-Path $PSScriptRoot '../native/shared-loot/Compare-Receipts.ps1'), [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-sl4-rows-$PID"))
$ErrorActionPreference='Stop'
if ($Build) {
    $sha=(Get-FileHash -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Hash
    $sheetText=Get-Content -Raw -LiteralPath $Sheet
    if ($sheetText -cnotmatch ('The mod SHA-256 is `'+$sha+'`')) { throw "Row sheet does not pin the tested DLL $sha" }
    "PASS row sheet pins tested DLL $sha"
}
$null=New-Item -ItemType Directory -Force $WorkDir
$scope='00000000000000000000000000000002:00000000000000000000000000000001.7.00000000000000000000000000000002.9.23.42'
$manifest=Join-Path $WorkDir expected.csv
Set-Content -LiteralPath $manifest -Value 'kind,x,y,value','Gold,4,5,1','Gold,4,5,1'
function Floor($role,[int[]]$physicalIds,[int[]]$ledgerIds) {
    $i=0
    $actors=@(foreach($seq in $physicalIds) {
        $i++
        if ($seq -eq -1) { @{uid=$i;pointer=1000+$i;kind='Cell';x=5;y=5;value=17;id=$null}; continue }
        @{uid=$i;pointer=1000+$i;kind='Gold';x=4;y=5;value=1;id=$(if($seq){"${scope}:$seq"})}
    })
    $ledger=@(foreach($seq in $ledgerIds){@{id="${scope}:$seq";kind='Gold';state='Available'}})
    $path=Join-Path $WorkDir "$role-floor.json"
    @{id="observe-$role";ok=$true;processId=37;processStartTicks=48;fixture=@{
        role=$role;scope=$scope;x=4;y=5;actors=$actors;ledger=$ledger}} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $path
    $path
}
function Case([string]$name,[int[]]$left,[int[]]$right,[bool]$pass,[int]$value=1,
              [int[]]$clientActors=@(1,2),[int[]]$ledgerIds=@(1,2),[int[]]$hostActors=@(1,2)) {
    $hostPath=Join-Path $WorkDir host.log
    $clientPath=Join-Path $WorkDir client.log
    Set-Content -LiteralPath $hostPath -Value @($left|ForEach-Object {"[SharedLoot] author id=${scope}:$_ kind=Gold x=4 y=5 value=1"})
    Set-Content -LiteralPath $clientPath -Value @($right|ForEach-Object {"[SharedLoot] materialized id=${scope}:$_ kind=Gold x=4 y=5 value=$value"})
    $ok=$true
    try { & $checker -HostLog $hostPath -ClientLog $clientPath -Scope $scope -Manifest $manifest `
            -HostFloor (Floor host $hostActors $ledgerIds) -ClientFloor (Floor client $clientActors @()) | Out-Null }
    catch { $ok=$false; $why=$_.Exception.Message }
    if ($ok -ne $pass) { throw "$name expected=$pass actual=$ok $why" }
    "PASS $name expectedAccept=$pass actual=$ok $why"
}
Case complete @(1,2) @(1,2) $true
Case both-missing @(1) @(1) $false
Case host-reversed @(2,1) @(1,2) $false
Case both-reversed @(2,1) @(2,1) $false
Case duplicate @(1,2) @(1,1) $false
Case wrong-id @(1,2) @(1,3) $false
Case extra @(1,2,3) @(1,2,3) $false
Case wrong-value @(1,2) @(1,2) $false 17
Case third-unbound-client @(1,2) @(1,2) $false -clientActors @(1,2,0)
Case extra-different-kind @(1,2) @(1,2) $false -clientActors @(1,2,-1)
Case missing-client-binding @(1,2) @(1,2) $false -clientActors @(1,0)
Case incorrect-host-binding @(1,2) @(1,2) $false -hostActors @(1,3)
Case wrong-ledger @(1,2) @(1,2) $false -ledgerIds @(1,3)
Case missing-ledger @(1,2) @(1,2) $false -ledgerIds @(1)

# Fold an independent empty/occupied baseline into the same receipts and post-drop floor.
$hostPre=Floor host @() @()
$h0=Get-Content -Raw $hostPre | ConvertFrom-Json
$h0.id='host-before'
$hostPre=Join-Path $WorkDir host-before.json
$h0 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $hostPre
$clientPre=Floor client @() @()
$c0=Get-Content -Raw $clientPre | ConvertFrom-Json
$c0.id='client-before'
$clientPre=Join-Path $WorkDir client-before.json
$c0 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $clientPre
Case clean-baseline @(1,2) @(1,2) $true
$params=@{HostLog=Join-Path $WorkDir host.log;ClientLog=Join-Path $WorkDir client.log;Scope=$scope;Manifest=$manifest
    HostFloor=Join-Path $WorkDir host-floor.json;ClientFloor=Join-Path $WorkDir client-floor.json;HostBefore=$hostPre;ClientBefore=$clientPre}
& $Checker @params
$c0.fixture.actors=@(@{pointer=2100;uid=30;kind='Cell';x=6;y=4;value=17;id=$null})
$c0 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $clientPre
try { & $Checker @params; throw 'Accepted an occupied area' }
catch { if ($_.Exception.Message -cne 'client drop area was occupied before the fixture') { throw } }
'PASS occupied pre-drop area refused'
