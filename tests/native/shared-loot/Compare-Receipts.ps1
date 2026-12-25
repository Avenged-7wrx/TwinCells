[CmdletBinding()]
param([Parameter(Mandatory)][string]$HostLog, [Parameter(Mandatory)][string]$ClientLog,
      [Parameter(Mandatory)][string]$Scope, [Parameter(Mandatory)][string]$Manifest,
      [Parameter(Mandatory)][string]$HostFloor, [Parameter(Mandatory)][string]$ClientFloor,
      [string]$HostBefore, [string]$ClientBefore)
$ErrorActionPreference='Stop'
# Use an interval containing only the fixture deltas. The manifest comes from the
# native producer's request/acknowledgement, independently of either receipt log.
$expected = @(Import-Csv -LiteralPath $Manifest)
if (!$expected.Count) { throw 'Empty fixture manifest' }
foreach ($row in $expected) {
    if ($row.kind -cnotin 'Equipment','Gold','Gem','Cell','Treasure' -or
        $row.x -notmatch '^-?\d+$' -or $row.y -notmatch '^-?\d+$' -or $row.value -notmatch '^\d+$') {
        throw 'Invalid expected kind, x, y or value'
    }
}
function Read-Receipts([string]$path,[string]$verb) {
    $pattern='\[SharedLoot\]\s+'+$verb+' id=(?<id>'+[regex]::Escape($Scope)+':(?<seq>[1-9][0-9]*)) kind=(?<kind>\w+) x=(?<x>-?\d+) y=(?<y>-?\d+) value=(?<value>\d+)(?:\s|$)'
    $index=0
    $previous=0
    $reader=[IO.File]::OpenText((Resolve-Path -LiteralPath $path).Path)
    try { while ($null -ne ($line=$reader.ReadLine())) {
        if ($line -cnotmatch ('\[SharedLoot\]\s+'+$verb+' id='+[regex]::Escape($Scope)+':')) { continue }
        if ($line -cnotmatch $pattern) { throw "$verb malformed receipt" }
        if ($index -ge $expected.Count) { throw "$verb additional occurrence" }
        $e=$expected[$index++]
        if ($Matches.kind -cne $e.kind -or $Matches.x -cne $e.x -or $Matches.y -cne $e.y -or $Matches.value -cne $e.value) {
            throw "$verb occurrence $index differs from fixture"
        }
        $sequence=[int]$Matches.seq
        if ($sequence -le $previous) { throw "$verb duplicate or reversed occurrence $sequence" }
        $previous=$sequence
        $Matches.id
    } } finally { $reader.Dispose() }
    if ($index -ne $expected.Count) { throw "$verb expected $($expected.Count) occurrences, observed $index" }
}
$hostIds=@(Read-Receipts $HostLog 'author')
$clientIds=@(Read-Receipts $ClientLog 'materialized')
for ($i=0; $i -lt $expected.Count; $i++) {
    if ($hostIds[$i] -cne $clientIds[$i]) { throw "Different host/client occurrence at row $($i+1)" }
}
if ([bool]$HostBefore -ne [bool]$ClientBefore) { throw 'Both pre-drop observations are required together' }
function Check-Floor([string]$path,[string]$role,[string]$beforePath) {
    $reply=Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    $f=$reply.fixture
    if ($reply.ok -ne $true -or !$reply.id -or $reply.processId -le 0 -or $reply.processStartTicks -le 0 -or
        $f.role -cne $role -or $f.scope -cne $Scope -or $null -eq $f.actors -or $null -eq $f.ledger) {
        throw "Invalid $role native observation"
    }
    $rows=@($f.actors)
    if ($beforePath) {
        $before=Get-Content -Raw -LiteralPath $beforePath | ConvertFrom-Json
        $b=$before.fixture
        if (!$before.ok -or !$before.id -or $before.id -ceq $reply.id -or $before.processId -ne $reply.processId -or
            $before.processStartTicks -ne $reply.processStartTicks -or $b.role -cne $role -or $b.scope -cne $Scope -or
            $b.x -ne $f.x -or $b.y -ne $f.y -or $null -eq $b.actors) { throw "Invalid $role pre-drop observation" }
        # The operator isolates this five-by-five area. An occupied baseline cannot prove attribution.
        if (@($b.actors).Count -ne 0) { throw "$role drop area was occupied before the fixture" }
    }
    if ($rows.Count -ne $expected.Count) { throw "$role floor expected $($expected.Count) actors, observed $($rows.Count)" }
    $physical=[Collections.Generic.HashSet[string]]::new()
    for ($i=0; $i -lt $expected.Count; $i++) {
        $e=$expected[$i]
        $a=@($rows | Where-Object id -CEQ $hostIds[$i])
        if ($a.Count -ne 1 -or $null -eq $a[0].uid -or !$a[0].pointer -or !$physical.Add("$($a[0].pointer)") -or
            $a[0].kind -cne $e.kind -or "$($a[0].x)" -cne $e.x -or "$($a[0].y)" -cne $e.y -or
            [Math]::Abs([long]$f.x-[long]$e.x) -gt 2 -or [Math]::Abs([long]$f.y-[long]$e.y) -gt 2 -or "$($a[0].value)" -cne $e.value) {
            throw "$role physical binding or payload differs for $($hostIds[$i])"
        }
        if ($role -ceq 'host') {
            $entry=@($f.ledger | Where-Object id -CEQ $hostIds[$i])
            $kind=@{Gold='Gold';Gem='Gold';Treasure='Gold';Cell='Cells';Equipment='Equipment'}[$e.kind]
            if ($entry.Count -ne 1 -or $entry[0].state -cne 'Available' -or $entry[0].kind -cne $kind) {
                throw "Host ledger lookup differs for $($hostIds[$i])"
            }
        }
    }
    if ($f.ledger.Count -ne $(if ($role -ceq 'host') {$expected.Count} else {0})) { throw "$role ledger count" }
}
Check-Floor $HostFloor host $HostBefore
Check-Floor $ClientFloor client $ClientBefore
"PASS scope=$Scope receipts=$($expected.Count) hostActors=$($hostIds.Count) clientActors=$($clientIds.Count) ledger=$($hostIds.Count)"
