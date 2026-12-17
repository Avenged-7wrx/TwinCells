# Dot-source ONLY in an existing owned QA session with the probe-fix1 helpers.
# No installation, staging, process launch, saving, controller input or shutdown.
function Get-B11Exit([string]$Destination) {
    $left = T host exits
    $right = T client exits
    $mh = Mobs host
    $mg = Mobs client
    if (!$left.level -or $left.level -cne $right.level -or $mh.level -cne $left.level -or $mg.level -cne $right.level) {
        throw 'Peers changed floors'
    }
    $door = Door-Candidates $left $right @() | Where-Object {
        (!$Destination -or $_.destination -ceq $Destination) -and
        (Safe-Door $_ $mh.mobs) -and (Safe-Door $_ $mg.mobs)
    } | Sort-Object dist | Select-Object -First 1
    if (!$door) { throw 'No safe common exit' }
    $dest = [string]$door.destination
    $null = T host place @{exitUid=[int]$door.uid; destination=$dest; dx=-1}
    $null = T client place @{cx=[int]$door.cx; cy=[int]$door.cy; destination=$dest; dx=1}
    @{level=$left.level; cx=[int]$door.cx; cy=[int]$door.cy; destination=$dest}
}

function Invoke-B11Door {
    param([Parameter(Mandatory)][ValidateSet('p1','window')][string]$Trial,
          [ValidateRange(0,30)][int]$DelayMs=0, [string]$Destination)
    $null = Wait-SharedCut
    $arg = Get-B11Exit $Destination
    $null = Wait-SharedCut
    $arg += @{mode=$Trial.ToLowerInvariant(); batch=[guid]::NewGuid().ToString('N'); delayMs=$DelayMs}
    $pattern = '\[B11\]|\[SharedLoot\] picked id=|Sent transition commit|Applying host transition commit|LOOT_QUARANTINE'
    $start = @{}
    $before = @{}
    foreach ($role in 'host','client') {
        $start[$role] = @(Log-Lines $role $pattern).Count
        $before[$role] = (Hero-State $role).heroCells
        if ($null -eq $before[$role]) { throw "Missing $role cell baseline" }
    }
    $cpu = Cpu-Load
    $null = X host b11-door 20 ($arg + @{role='host'})
    try { $null = X client b11-door 20 ($arg + @{role='client'}) }
    catch { $null = X host b11-stop 20 @{role='host'}; throw }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $line = Log-Lines host $pattern | Select-Object -Skip $start.host |
            Where-Object { $_ -match '\[B11\] door commit contact=' } | Select-Object -First 1
        if ($line) { break }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt 35)
    $cpuCommit = Cpu-Load
    if (!$line -or $line -notmatch 'contact=(\d+) dispatch=(\d+) commit=(\d+) frequency=(\d+)') {
        throw "No measured commit for $($arg.batch) CPU=$cpu/$cpuCommit"
    }
    $q,$d,$c,$f = [long]$Matches[1],[long]$Matches[2],[long]$Matches[3],[long]$Matches[4]
    $row = [ordered]@{
        batch=$arg.batch; mode=$Trial; destination=$arg.destination; raw=$line
        ms=(1000.0*($c-$q)/$f); inWindow=(Test-DoorWindow $q $d $c $f)
        cpuBefore=$cpu; cpuCommit=$cpuCommit
    }
    # Keep raw receipts and independent counters. A time hit alone is not a pass.
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        $state = Both-States
        if ($state.host.level -ceq $arg.destination -and $state.client.level -ceq $arg.destination) { break }
        Start-Sleep -Milliseconds 500
    } while ($wait.Elapsed.TotalSeconds -lt 90)
    $row.arrival = @($state.host.level,$state.client.level)
    $one = @{host=(Hero-State host).heroCells; client=(Hero-State client).heroCells}
    Start-Sleep -Seconds 3
    foreach ($role in 'host','client') {
        $two = (Hero-State $role).heroCells
        $row[$role] = @{
            delta=$(if ($null -ne $one[$role]) { $one[$role]-$before[$role] })
            late=$(if ($null -ne $one[$role] -and $null -ne $two) { $two-$one[$role] })
            evidence=@(Log-Lines $role $pattern | Select-Object -Skip $start[$role])
        }
    }
    $row.cpuEnd = Cpu-Load
    [pscustomobject]$row
}

function Start-B11Reconnect {
    param([Parameter(Mandatory)][ValidateSet('tcp','steam')][string]$Transport)
    $null = Wait-SharedCut
    $g = (X client b11-wallet 20 @{role='client'}).fixture
    $h = (X host b11-wallet 20 @{role='host'; watch=$true}).fixture
    try {
        if ($g.scopeHash -cne $h.scopeHash -or $g.bank -ne $h.bank -or $g.rev -ne $h.rev -or $g.money -ne $g.bank) {
            throw 'Different starting wallets'
        }
        $null = X client b11-drop 20 @{role='client'; transport=$Transport.ToLowerInvariant()
            rev=$h.rev; bank=$h.bank; scopeHash=$h.scopeHash}
    } catch { $null = X host b11-stop 20 @{role='host'}; throw }
    [pscustomobject]@{host=$h; client=$g; transport=$Transport}
}

function Start-B11Boss {
    param([Parameter(Mandatory)][ValidateSet('Behemoth','TimeKeeper','KingsHand',IgnoreCase=$false)][string]$Boss)
    $arena = @{Behemoth='Bridge'; TimeKeeper='TopClockTower'; KingsHand='Throne'}[$Boss]
    $s = Both-States
    $arg = if ($s.host.level -ceq $arena -and $s.client.level -ceq $arena) {
        @{level=$arena; destination=$arena}
    } else { Get-B11Exit $arena }
    $arg.boss = $Boss
    $null = X client b11-boss 20 ($arg + @{role='client'})
    try { $null = X host b11-boss 20 ($arg + @{role='host'}) }
    catch { $null = X client b11-stop 20 @{role='client'}; throw }
    [pscustomobject]$arg
}
