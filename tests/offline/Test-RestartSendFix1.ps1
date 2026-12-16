[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$probe = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/RestartSendProbe.cs') -References (Join-Path $RefDir '0Harmony.dll')
$bridgeType = $probe.GetType('MeasuredRestartBridge', $true)
$probeType = $probe.GetType('RestartSendProbe', $true)
function New-MeasuredBridge($server) {
    $field = $nodeType.GetField('_steamBridge', $instance)
    $bridge = [Reflection.DispatchProxy]::Create($field.FieldType, $bridgeType)
    $field.SetValue($server, $bridge)
    return $bridge
}
$failures = 0
foreach ($steam in $false, $true) {
    $server = New-TestServer
    $peer = New-TestPeer 101 2
    $bridge = New-MeasuredBridge $server
    $order = $probeType::Ordering($server, $peer, $bridge, $steam)
    $adapter = if ($steam) { 'Steam' } else { 'TCP' }
    $outcome = if ($order -ceq 'LDESC|PrisonStart -> LDESC|Promenade') { 'PASS' } else { $failures++; 'FAIL' }
    Write-Host "$outcome finding 6 $adapter $order"
}
$server = New-TestServer
$peer = New-TestPeer 101 2
$bridge = New-MeasuredBridge $server
$measure = $probeType::LockHold($server, $peer, $bridge)
Write-Host "$($measure[1]) finding 7 $($measure[0])"
if ($measure[1] -cne 'PASS') { $failures++ }
if ($failures) { throw "$failures restart send regression(s)" }
