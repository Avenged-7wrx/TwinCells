[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$helper = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources (Join-Path $PSScriptRoot 'fixtures/RestartPairRand.cs')
$probe = $helper.GetType('RestartPairRand',$true)
$patcher = [HarmonyLib.Harmony]::new('twincells.offline.pair-rng')
$setter = [dc.libs.Rand].GetProperty('seed').SetMethod
$null = $patcher.Patch($setter, [HarmonyLib.HarmonyMethod]::new($probe.GetMethod('BeforeSet')))
$rng = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.Rand])
$reset = $syncType.GetMethod('ResetTransientNetworkState',$static)
$applySeed = $syncType.GetMethod('TryWaitApplyRemoteLevelSeed',$static)
$loadPair = $syncType.GetMethod('TryWaitApplyRemoteLevelPair',$static) ?? $applySeed
$waitGraph = $syncType.GetMethod('TryWaitGetRemoteLevelGraph',$static)
$consume = $syncType.GetMethod('ConsumeRemoteLevelGraph',$static)
$bind = $syncType.GetMethod('TryApplyRemoteLevelGraph',$static)
$pinWorld = $assembly.GetType('CoopSyncFixes',$true).GetMethod('PinOneWorldGraph',$static)
$null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Newtonsoft.Json.dll'))
$old = '{"LevelId":"PrisonStart","Seq":25,"PostGraphRandSeed":53,"Nodes":[{"Uid":"old"}]}'
$next = '{"LevelId":"PrisonStart","Seq":27,"PostGraphRandSeed":94,"Nodes":[{"Uid":"next"}]}'
function Select-Seed {
    $probe::Seed = [double]::NaN
    if (!$applySeed.Invoke($null,@('PrisonStart',$rng,0))) { return $null }
    return $probe::Seed
}
function Read-Graph {
    $argsForGraph = @('PrisonStart',0,$null)
    if (!$waitGraph.Invoke($null,$argsForGraph)) { return $null }
    return $argsForGraph[2]
}
function Assert-Pair($seed,$graph,$wantSeed,$wantGraph) {
    Assert-Value ($seed -eq $wantSeed -and $graph.Seq -eq $wantGraph) "selected seed=$seed graph=$($graph.Seq), expected seed=$wantSeed graph=$wantGraph"
}
$failed = 0
foreach ($steam in $false,$true) {
    $adapter = if ($steam) { 'Steam' } else { 'TCP' }
    foreach ($scenario in 'claim between pairs','publish before claim','self-contained graph','retry orphan graph','world snapshot','failed bind','delayed graph') {
        try {
            $reset.Invoke($null,$null)
            $client = New-Client $steam
            Receive-Wire $client $steam 'RESTART|baseline|1|0|0'
            if ($scenario -eq 'retry orphan graph') {
                Receive-Wire $client $steam "LGRAPH|$old"
                Assert-Value ($null -eq (Read-Graph)) 'orphan graph became eligible'
            }
            Receive-Wire $client $steam 'LSEED|PrisonStart|1|37'
            if ($scenario -eq 'delayed graph') {
                # Exercise the caller-supplied public cap, then scale both native load budgets.
                # Start observing the real loader on a separate managed thread before delaying LGRAPH.
                $probe::Seed = [double]::NaN
                $publicTimer = [Diagnostics.Stopwatch]::StartNew()
                $publicWait = $probe::WaitForPair($applySeed,$rng,100,0)
                Assert-Value (!$publicWait.WaitAsync([TimeSpan]::FromMilliseconds(750)).GetAwaiter().GetResult()) 'public seed wait ignored its deadline or claimed an incomplete pair'
                $publicTimer.Stop()
                $loadTimer = [Diagnostics.Stopwatch]::StartNew()
                $loader = $probe::WaitForPair($loadPair,$rng,180,1500)
                Start-Sleep -Milliseconds 400
                Assert-Value (!$loader.IsCompleted) 'complete-pair wait ended at the seed deadline'
                $graphDelay = $loadTimer.ElapsedMilliseconds
                Receive-Wire $client $steam "LGRAPH|$old"
                Assert-Value ($loader.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult()) 'late graph did not release seed wait'
                Assert-Pair $probe::Seed (Read-Graph) 37 25
                Write-Host "PASS $adapter $scenario (graph delivered after ${graphDelay}ms, seed budget 180ms, graph budget 1500ms, public 100ms call took $($publicTimer.ElapsedMilliseconds)ms)"
                continue
            }
            if ($scenario -eq 'publish before claim') {
                Assert-Value ($null -eq (Select-Seed) -and $null -eq (Read-Graph)) 'incomplete first pair became eligible'
            }
            Receive-Wire $client $steam "LGRAPH|$old"
            Receive-Wire $client $steam 'LSEED|PrisonStart|2|99'
            if ($scenario -eq 'claim between pairs') {
                $seed = Select-Seed
                Assert-Pair $seed (Read-Graph) 37 25
                Receive-Wire $client $steam "LGRAPH|$next"
                $pinned = Read-Graph
                Assert-Pair $seed $pinned 37 25
                $consume.Invoke($null,@('PrisonStart',$pinned))
                Assert-Pair (Select-Seed) (Read-Graph) 99 27
            } elseif ($scenario -eq 'publish before claim') {
                Receive-Wire $client $steam "LGRAPH|$next"
                Assert-Pair (Select-Seed) (Read-Graph) 99 27
            } elseif ($scenario -eq 'self-contained graph') {
                # A lost seed update or a between-hooks snapshot must not attach an
                # unrelated standalone LSEED to a graph carrying its own generation.
                $conflict = $next.Replace('"Seq":27','"Seq":27,"GenerationSeed":{"Seq":2,"Seed":777}')
                Receive-Wire $client $steam "LGRAPH|$conflict"
                Assert-Value ((Read-Graph).Seq -eq 25) 'conflicting RNG values in a single seed sequence advanced the graph'
                $standalone = $next.Replace('"Seq":27','"Seq":27,"GenerationSeed":{"Seq":3,"Seed":123}')
                Receive-Wire $client $steam "LGRAPH|$standalone"
                $olderSeed = $next.Replace('"Seq":27','"Seq":29,"GenerationSeed":{"Seq":1,"Seed":37}')
                Receive-Wire $client $steam "LGRAPH|$olderSeed"
                Assert-Pair (Select-Seed) (Read-Graph) 123 27
            } elseif ($scenario -eq 'world snapshot') {
                $pinned = $next.Replace('"Seq":27','"Seq":27,"GenerationSeed":{"Seq":3,"Seed":123}')
                $pinWorld.Invoke($null,@('PrisonStart','PrisonStart|2|99',$pinned))
                Assert-Pair (Select-Seed) (Read-Graph) 123 27
            } elseif ($scenario -eq 'failed bind') {
                $seed = Select-Seed
                $failedGraph = Read-Graph
                Assert-Pair $seed $failedGraph 37 25
                # Exercise a real failed bind before native room creation, using the existing
                # empty-node check. The subsequent get/generate callbacks are under test.
                $failedGraph.Nodes.Clear()
                $target = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.level.LevelStruct])
                $argsForBind = @('PrisonStart',$target,$rng,0,$null,'')
                Assert-Value (!$bind.Invoke($null,$argsForBind)) 'empty graph unexpectedly bound'
                Receive-Wire $client $steam "LGRAPH|$next"
                Assert-Pair $seed (Read-Graph) 37 25
                Assert-Pair (Select-Seed) (Read-Graph) 99 27
            } else {
                Assert-Pair (Select-Seed) (Read-Graph) 37 25
            }
            Write-Host "PASS $adapter $scenario"
        } catch {
            $failed++
            Write-Host "FAIL $adapter $scenario - $($_.Exception.Message)"
        }
    }
}
$current.SetValue($null,$null)
if ($failed) { throw "$failed ordinary pair regressions failed" }
