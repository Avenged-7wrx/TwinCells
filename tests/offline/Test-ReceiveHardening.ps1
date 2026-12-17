[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('All','Benchmark','Framing','Ids','Dispatch','Coordinates','Packets','Graphs','Wake')]
    [string]$Case = 'All')
# Invoke in a fresh pwsh. The product readers use memory streams and managed bridge
# doubles. The Steam packet test replaces the three SDK entry points before any poll.
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$references = @('0Harmony.dll','Steamworks.NET.dll','Serilog.dll','ModCore.dll','ModCore.Common.dll') | ForEach-Object { Join-Path $RefDir $_ }
$references += Join-Path $Build 'mod/TwinCells/TwinCells.dll'
$lib = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -AsPartsFixture -Sources @(
    "$PSScriptRoot/fixtures/ReceiveHardening.cs", "$PSScriptRoot/fixtures/ReceiveProbeSink.cs",
    "$PSScriptRoot/fixtures/TcpFixtureStream.cs", "$PSScriptRoot/fixtures/RestartRecordingBridge.cs"
) -References $references
$test = $lib.GetType('ReceiveHardening', $true)
$errorsFound = [Collections.Generic.List[string]]::new()
function Test-Group([string]$group, [scriptblock]$body) {
    if ($Case -notin 'All',$group) { return }
    try {
        & $body
        Write-Host "PASS $group"
    } catch {
        Write-Host "FAIL $group $($_.Exception.GetBaseException())"
        $errorsFound.Add($group)
    }
}
function Get-SystemCpu {
    (Get-CimInstance -ClassName Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
}
function New-ReadyClient([bool]$steam) {
    $node = New-Client $steam
    Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
    return $node
}
Test-Group Benchmark {
    $null = $test::Benchmark((New-ReadyClient $false), 8192, 4096, 4)
    foreach ($row in @(@(128000,4096),@(128000,1460),@(1000000,4096))) {
        $cpu = Get-SystemCpu
        $samples = $test::Benchmark((New-ReadyClient $false), $row[0], $row[1], 3)
        $median = ($samples | Sort-Object)[1]
        $ms = ($samples | ForEach-Object { $_.ToString('F3',[Globalization.CultureInfo]::InvariantCulture) }) -join ','
        Write-Host "NET-11/HOST-01 chars=$($row[0]) read=$($row[1]) ms=[$ms] median_ms=$($median.ToString('F3',[Globalization.CultureInfo]::InvariantCulture)) CPU start/end $cpu%/$(Get-SystemCpu)%"
        if ($row[0] -eq 1000000 -and $median -ge 50) { throw '1M/4096 median exceeded 50 ms' }
    }
}
Test-Group Graphs {
    $badBounds = 0
    $mod = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
    $owner = $mod.GetProperty('Instance',$static)
    $previous = $owner.GetValue($null)
    $entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mod)
    $entry.levelId = 'Ossuary'
    $seen = $syncType.GetField('_lastReceivedLevelGraphSequenceByLevelId',$static).GetValue($null)
    $cache = $syncType.GetField('_remoteLevelGraphs',$static).GetValue($null)
    $reset = $syncType.GetMethod('ClearSessionWorldState',$static)
    function New-GraphText($name,$seq) {
        '{"LevelId":"' + $name + '","Seq":' + $seq + ',"PostGraphRandSeed":23,"Nodes":[{"Uid":"root","RType":"start"}]}'
    }
    try {
        $owner.SetValue($null,$entry)
        foreach ($steam in $false,$true) {
            foreach ($graphFirst in $false,$true) {
                $reset.Invoke($null,$null)
                $node = New-Client $steam
                Receive-Wire $node $steam 'RESTART|baseline|1|1|1'
                Receive-Wire $node $steam 'LSEED|Ossuary|40|17'
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 41)"
                Assert-Value ($cache['Ossuary'].Seq -eq 41) 'active pair missing'
                # A higher orphan advances the fence without replacing the bound pair.
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 45)"
                $syncType.GetMethod('ConsumeRemoteLevelGraph',$static).Invoke($null,@('Ossuary',$cache['Ossuary']))
                foreach ($id in 1..20) {
                    $level = "Biome$id"
                    $graph = "LGRAPH|$(New-GraphText $level ($id+50))"
                    if ($graphFirst) { Receive-Wire $node $steam $graph }
                    Receive-Wire $node $steam "LSEED|$level|$($id+50)|17"
                    Receive-Wire $node $steam $graph
                }
                Write-Host "HOST-06 steam=$steam graphFirst=$graphFirst cached=$($cache.Count) received=$($seen.Count) current=$($seen['Ossuary'])"
                Receive-Wire $node $steam 'LSEED|Ossuary|46|17'
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 44)"
                Assert-Value (!$cache.ContainsKey('Ossuary') -and $seen['Ossuary'] -eq 45) 'current stale graph republished'
                if ($seen.Count -ne 9 -or $cache.Count -ne 8) { $badBounds++ }
                foreach ($name in $cache.Keys) {
                    Assert-Value ($seen[$name] -eq $cache[$name].Seq) 'lost cached sequence'
                }
                # A restart claims PrisonStart without publishing a normal cached graph.
                $parts = @('RESTART|begin|2|-43|2|2','LSEED|PrisonStart|81|17|2',"LGRAPH|R|2|82|$(New-GraphText PrisonStart 82)")
                foreach ($index in $(if ($graphFirst) {2,1,0} else {0,1,2})) { Receive-Wire $node $steam $parts[$index] }
                Assert-Value (Try-Claim $node) 'restart not claimed'
                Write-Host "HOST-06 restart cached=$($cache.Count) received=$($seen.Count) current=$($seen['PrisonStart'])"
                if ($seen.Count -gt 9 -or $seen['PrisonStart'] -ne 82) { $badBounds++ }
                $reset.Invoke($null,$null)
                $next = New-ReadyClient $steam
                Receive-Wire $node $steam "LGRAPH|$(New-GraphText Ossuary 400)"
                Receive-Wire $next $steam 'LSEED|Ossuary|1|17'
                Receive-Wire $next $steam "LGRAPH|$(New-GraphText Ossuary 1)"
                Assert-Value ($seen.Count -eq 1 -and $cache['Ossuary'].Seq -eq 1) 'reconnect / Continue retained an old fence'
            }
        }
        Assert-Value ($badBounds -eq 0) "cached eight plus current violated $badBounds times"
    } finally {
        $owner.SetValue($null,$previous)
        $reset.Invoke($null,$null)
    }
}
Test-Group Framing {
    $failed = 0
    foreach ($hostRole in $false,$true) {
        $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $false }
        try { $test::Framing($node,$hostRole) }
        catch { $failed++; Write-Host $_.Exception.GetBaseException() }
    }
    if ($failed) { throw "framing failures on $failed role(s)" }
    $test::Limits((New-ReadyClient $false))
}
Test-Group Dispatch {
    $test::InstallFault()
    $failed = 0
    foreach ($hostRole in $true,$false) {
        foreach ($steam in $true,$false) {
            foreach ($faultFirst in $true,$false) {
                $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $steam }
                try { $test::Dispatch($node,$hostRole,$steam,$faultFirst) }
                catch {
                    $failed++
                    Write-Host "HOST-03 host=$hostRole steam=$steam faultFirst=$faultFirst $($_.Exception.GetBaseException())"
                }
            }
        }
    }
    if ($failed) { throw "dispatch failed $failed/8" }
}
Test-Group Packets { $test::Packets() }
Test-Group Wake {
    foreach ($hostRole in $false,$true) {
        $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $true }
        $test::WorkerWake($node, $hostRole)
    }
}
Test-Group Ids {
    $failed = 0
    foreach ($first in $false,$true) {
        foreach ($steam in $true,$false) {
            foreach ($hostRole in $false,$true) {
                $node = if ($hostRole) { New-TestServer } else { New-ReadyClient $steam }
                try { $test::Ids($node,$hostRole,$steam,$first) }
                catch { $failed++; Write-Host $_.Exception.GetBaseException() }
            }
        }
        try {
            $lines = $test::Relay((New-TestServer),$first)
            $test::Relayed((New-ReadyClient $true),$lines)
        } catch { $failed++; Write-Host $_.Exception.GetBaseException() }
    }
    if ($failed) { throw "id checks failed $failed/10" }
}
Test-Group Coordinates {
    $failures = 0
    foreach ($steam in $false,$true) {
        $failures += $test::Coordinates((New-ReadyClient $steam),$false,$steam)
        $failures += $test::Coordinates((New-TestServer),$true,$steam)
    }
    if ($failures) { throw "coordinates leaked in $failures groups" }
}
$current.SetValue($null, $null)
if ($errorsFound.Count) { throw "Failed receive groups: $($errorsFound -join ', ')" }
