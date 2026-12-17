# Fresh pwsh 7. Only local doubles below. Do not source any game harness.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Probe-B11.ps1"
$trace = [Collections.Generic.List[string]]::new()
function Check-Recipe($ok,$msg) { if (!$ok) { throw "$msg [$($trace -join ',')]" } }
function Wait-SharedCut {}
function Cpu-Load { 0 }
function Both-States { @{host=@{level='Bridge'};client=@{level='Bridge'}} }
function Door-Candidates { @{uid=9;cx=4;cy=5;destination='Bridge';dist=100} }
function Safe-Door { $true }
function Hero-State { @{heroCells=$(if($trace.Contains('client b11-door')){3}else{2})} }
function Mobs { @{level='T_Bridge';mobs=@()} }
function T($role,$command,$extra) {
    $trace.Add("$role $command")
    if ($command -eq 'exits') { return @{level='T_Bridge'} }
    Check-Recipe ($command -eq 'place' -and [math]::Abs($extra.dx) -eq 1) 'no early press or QA kill'
}
function X($role,$command,$timeout,$extra) {
    Check-Recipe ($role -ceq $extra.role -and $timeout -eq 20) 'seat mismatch'
    $trace.Add("$role $command")
    switch ($command) {
        b11-door {
            Check-Recipe ($extra.mode -ceq $trial -and $extra.batch.Length -eq 32) 'door mode'
            if ($role -eq 'host') { $script:batch=$extra.batch }
            else { Check-Recipe ($extra.batch -ceq $script:batch) 'batch mismatch' }
        }
        b11-wallet {
            if ($role -eq 'host') { Check-Recipe ($extra.watch -eq $true) 'host ledger watch' }
            return @{fixture=@{rev=1;bank=26;money=26;scopeHash='scope'}}
        }
        b11-drop {
            Check-Recipe ($extra.transport -ceq $kind -and $role -eq 'client' -and $extra.bank -eq 26) 'wrong drop'
        }
        b11-boss { Check-Recipe ($extra.boss -ceq $choice -and $extra.destination -ceq 'Bridge') 'boss selection' }
        default { throw "unexpected command $command" }
    }
}
function Log-Lines($role,$pattern) {
    if ($role -ceq 'host' -and $trace.Contains('client b11-door')) {
        '[B11] door commit contact=100 dispatch=104 commit=127 frequency=1000 id=f:1'
    }
}
function Test-DoorWindow($q,$d,$c,$f) { $q -eq 100 -and $d -eq 104 -and $c -eq 127 -and $f -eq 1000 }
foreach ($trial in 'p1','window') {
    $trace.Clear()
    $row = Invoke-B11Door $trial
    Check-Recipe ($trace -join ',' -ceq 'host exits,client exits,host place,client place,host b11-door,client b11-door') 'door order'
    Check-Recipe ($row.inWindow -and $row.ms -eq 27 -and $row.host.delta -eq 1 -and $row.client.late -eq 0) 'receipt parser'
}
foreach ($kind in 'tcp','steam') {
    $trace.Clear()
    $null = Start-B11Reconnect $kind
    Check-Recipe ($trace -join ',' -ceq 'client b11-wallet,host b11-wallet,client b11-drop') 'rejoin order'
}
$trace.Clear()
$choice='Behemoth'
$null = Start-B11Boss $choice
Check-Recipe ($trace -join ',' -ceq 'client b11-boss,host b11-boss') 'boss order'
'PASS mocked QA recipes door=p1,window reconnect=tcp,steam boss=Behemoth'
