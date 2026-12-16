[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$sources = 'GraphLoadLogSink.cs','RestartPairRand.cs' | ForEach-Object { Join-Path $PSScriptRoot "fixtures/$_" }
$helper = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $sources -References (Join-Path $RefDir 'Serilog.dll')
$probe = $helper.GetType('RestartPairRand', $true)
$patcher = [HarmonyLib.Harmony]::new('twincells.offline.graph-load-rng')
$null = $patcher.Patch([dc.libs.Rand].GetProperty('seed').SetMethod, [HarmonyLib.HarmonyMethod]::new($probe.GetMethod('BeforeSet')))
$rng = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.Rand])
$graphLock = $syncType.GetField('_levelGraphLock', $static).GetValue($null)
$sink = [Activator]::CreateInstance($helper.GetType('GraphLoadLogSink', $true), @($graphLock))
$config = [Serilog.LoggerConfiguration]::new()
$null = $config.MinimumLevel.Debug()
$null = $config.WriteTo.Sink($sink, [Serilog.Events.LogEventLevel]::Debug)
$logger = $config.CreateLogger()
$syncType.GetMethod('ConfigureLogger', $static).Invoke($null, @($logger))
$entryType = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
$entry = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($entryType)
$entryType.BaseType.BaseType.GetField('<Logger>k__BackingField', $instance).SetValue($entry, $logger)
$entryType.GetField('_netRole', $instance).SetValue($entry, [Enum]::Parse($assembly.GetType('NetRole'), 'Client'))
$load = $entryType.GetMethod('Hook_LevelGen_generateGraph', $instance)
$claim = $syncType.GetMethod('TryWaitApplyRemoteLevelPair', $static)
$claims = $syncType.GetField('_claimedLevelGraphs', $static).GetValue($null)
$cache = $syncType.GetField('_remoteLevelGraphs', $static).GetValue($null)
$levelField = $entryType.GetField('levelId', $instance)
# Only the injected orig and native RNG setter are substitutes. The real outer hook must unwind its claim.
$abandon = [Management.Automation.LanguagePrimitives]::ConvertTo({
    param($gen, $user, $level, $loadRng)
    $id = $levelField.GetValue($entry)
    Assert-Value ($claim.Invoke($null, @($id, $loadRng, 0, 0))) "failed to claim $id"
    throw "abandon managed graph load $id"
}, $load.GetParameters()[0].ParameterType)
try {
    $client = New-Client $true
    Receive-Wire $client $true 'RESTART|baseline|1|0|0'
    foreach ($index in 1..12) {
        $id = "Fixture$index"
        $levelField.SetValue($entry, $id)
        $graph = '{"LevelId":"' + $id + '","Seq":2,"GenerationSeed":{"Seq":1,"Seed":37},"Nodes":[{"Uid":"one"}]}'
        Receive-Wire $client $true "LGRAPH|$graph"
        Receive-Wire $client $true "LGRAPH|$graph"
        # Give prior entries distinct ages even on coarse Windows clocks.
        $cache[$id].ReceivedAtTick = $index
        try {
            $null = $load.Invoke($entry, @($abandon, $null, $null, $null, $rng))
            throw 'native stand-in did not abandon the load'
        } catch {
            if ($_.Exception.ToString() -notmatch "abandon managed graph load $id") { throw }
        }
    }
    Write-Host "Graph load: cache entries=$($cache.Count) abandoned claims=$($claims.Count) duplicate logs=$($sink.DuplicateLogs) under monitor=$($sink.UnderGraphLock)"
    Assert-Value ($cache.Count -eq 8 -and $claims.Count -eq 0) 'abandoned graph loads kept claims outside the eight-entry cache'
    Assert-Value ($sink.DuplicateLogs -eq 12 -and $sink.UnderGraphLock -eq 0) 'duplicate logger retained graph monitor'
    Assert-Value ($claim.Invoke($null, @('Fixture12', $rng, 0, 0)) -and $probe::Seed -eq 37) 'latest unbound pair could not be retried'
    Write-Host 'PASS graph-load unwind, bounded cache, duplicate logging and fresh-load retry'
} finally {
    $syncType.GetMethod('ConfigureLogger', $static).Invoke($null, @([Serilog.Log]::Logger))
    $current.SetValue($null, $null)
    $logger.Dispose()
}
