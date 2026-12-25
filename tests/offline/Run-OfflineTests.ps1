[CmdletBinding()]
param(
  # DCCM 35.13.5 host DLLs + runtime GameProxy.dll (the build's RefDir). Default: build/local.json RefDir.
  [string]$RefDir,
  # Optional: a coremod/mods folder to run the legacy guard on (read-only listing), e.g. an audit copy.
  [string]$AuditModsDir,
  # Optional: folder that receives offline-tests.log. Its subfolder tmp\ is the tests' TempDir (M1 B2 review round 1: the
  # IlBytes test that replaces a loaded file); without -LogDir that test is skipped.
  [string]$LogDir,
  # A build runs the generated-counter allocation check and requires the startup and mob lookup replays.
  [string]$Build,
  # Require the named B13 cases even if -Build was omitted from a build-verification invocation.
  [switch]$RequireB13,
  # Pinned bytecode for the PAIR/interaction proxy fixture. Defaults to the sibling of local.json SteamApi64.
  [string]$HlbootDat,
  # Detached inputs for the build-backed Shared Loot and story suites.
  [string]$LootReviewDir,
  [string]$StoryRoot,
  [string]$Python
)
# Offline tests (no game, no DCCM process): compiles the pure src/ files, legacy/MultiplayerSettingsStorage.cs (for the
# real settings data class) and tests/offline/*.cs in memory with the pinned pwsh 7 Roslyn, then runs every Test* method.
# Also runs the parts-pass suite: build/lib/PartsPass.cs with tests/offline/partspass/*.cs (sample sources; Roslyn is a
# reference of that second assembly), the G-PARITY classifier suite: build/gates/ILParity.cs with
# tests/offline/parity/*.cs (hand-made IL samples; a third assembly), and (M1 B2a) the platform suite: src/Platform and
# src/Diagnostics with tests/offline/platform/*.cs (a fourth assembly, with PartsPass.cs and Roslyn for its round trip),
# and (M1 B3a) the HookHub suite: the same files with tests/offline/hookhub/*.cs and the real 0Harmony.dll of RefDir,
# and (M1 B4a) the worker suite: src.SteamWorker/*.cs with tests/offline/worker/*.cs (the 8 exact-count transpiler asserts).
# Read-only: the fixture is only read (the settings test checks its hash before and after).
# Exit code 0 = all run tests passed, 1 = a test failed, 2 = error.
$ErrorActionPreference = 'Stop'
$TestDir = $PSScriptRoot
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $TestDir '..\..'))
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  if (-not $RefDir) {
    $lj = Join-Path $RepoRoot 'build\local.json'
    if (Test-Path -LiteralPath $lj) { $RefDir = [string](Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).RefDir }
  }
  if (-not $RefDir) { throw '-RefDir (or build/local.json RefDir) is required' }
  $sources = @(
    'build\generated\TwinCells.GlobalUsings.g.cs', 'src\Pairs\PairIdentity.cs', 'src\Pairs\PairFiles.cs',
    'src\Pairs\PairStore.cs', 'src\Pairs\PairStore.Exchange.cs', 'src\Pairs\PairWire.cs', 'src\Pairs\PairExchange.cs', 'src\Pairs\PairExchange.Range.cs', 'src\Pairs\PairWorker.cs', 'src\Pairs\PairSession.cs', 'src\Pairs\HeroRecord.cs', 'src\Pairs\PairDrops.cs',
    'src\Pairs\PairStory.cs', 'src\Pairs\PairStorySummary.cs', 'src\Pairs\PairSession.Story.cs',
    'src\Network\ReceiveInbox.cs', 'src\Network\ReceiveLog.cs',
    'src\Difficulty\CoopDifficultyRules.cs', 'src\Difficulty\CoopDifficultySession.cs', 'parts\10-Lobby\LobbyUiRules.cs',
    'src\Modes\SharedLoot\SharedLootLobby.cs',
    'src\Presence\PositionMotion.cs', 'src\Restart\RestartMachine.cs', 'src\Restart\RestartWire.cs', 'src\Identity\Product.cs', 'src\Compat\LegacyNames.cs', 'src\Compat\PeerCompat.cs',
    'src\Settings\LegacySettingsImport.cs', 'src\Settings\MenuConfigLocation.cs',
    'src\Startup\LegacyGuard.cs', 'src\Startup\EnvironmentPins.cs', 'src\Startup\ProxyMemberCheck.cs',
    'src\UI\MenuFocus.cs',
    'legacy\MultiplayerSettingsStorage.cs', 'src\Platform\Haptics\TriggerPolicy.cs', 'src\Platform\Haptics\VibrationPolicy.cs',
    'src\Platform\PadFeedback.cs', 'src\Platform\Dccm\DualSenseOutput.cs', 'src\Platform\Dccm\DualSenseSdl.cs') | ForEach-Object { Join-Path $RepoRoot $_ }
  $sources += @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'src/Story') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $sources += Join-Path $TestDir 'fixtures/StoryDiskFixture.cs'
  $sources += @('src/Platform/Haptics/SoundDsp.cs','src/Platform/Haptics/SoundBank.cs','src/Platform/Haptics/MotionHaptics.cs', 'src/Platform/Haptics/MotionMixer.cs',
    'src/Platform/Haptics/CatalogueHaptics.cs','src/Platform/Dccm/MotionWasapi.cs') | ForEach-Object { Join-Path $RepoRoot $_ }
  $sources += @(Get-ChildItem -LiteralPath $TestDir -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $sources += @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'src\Modes\SharedLoot\Rules') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $sources += @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'shared-loot') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $refs = @('ModCore.dll', 'ModCore.Common.dll', 'Serilog.dll', 'Newtonsoft.Json.dll') | ForEach-Object { Join-Path $RefDir $_ }
  # ModCore types are referenced by MultiplayerSettingsStorage (not used by the tests); resolve them from RefDir if asked.
  $resolver = [ResolveEventHandler] {
    param($s, $e)
    $n = [Reflection.AssemblyName]::new($e.Name).Name
    $p = Join-Path $RefDir "$n.dll"
    if (@('ModCore', 'ModCore.Common', 'Serilog') -contains $n -and (Test-Path -LiteralPath $p)) { return [Reflection.Assembly]::LoadFrom($p) }
    return $null
  }
  [AppDomain]::CurrentDomain.add_AssemblyResolve($resolver)
  $asm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $sources -References $refs -AssemblyName 'TwinCells.Tests.Offline'
  # M1 B1a: the parts-pass suite (tests/offline/partspass/*.cs) runs build/lib/PartsPass.cs on sample sources; it is a
  # separate assembly because it references the pinned Roslyn of pwsh 7.
  # M1 B3c: plus build/gates/ProxyRefs.cs (the owner column of the GameProxy member list) and build/gates/GPatch.cs (gate
  # G-PATCH's DLL half), tested on stand-in assemblies by tests/offline/partspass/BuildDataTests.cs.
  $ppSources = @((Join-Path $TestDir 'TestKit.cs'), (Join-Path $RepoRoot 'build\lib\PartsPass.cs'), (Join-Path $RepoRoot 'build\gates\ProxyRefs.cs'), (Join-Path $RepoRoot 'build\gates\GPatch.cs')) +
    @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'partspass') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $ppRefs = @((Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'))
  $ppAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $ppSources -References $ppRefs -AssemblyName 'TwinCells.Tests.PartsPass'
  # M1 B1b: the G-PARITY classifier suite (tests/offline/parity/*.cs) runs build/gates/ILParity.cs on hand-made IL samples.
  $prSources = @((Join-Path $TestDir 'TestKit.cs'), (Join-Path $RepoRoot 'build\gates\ILParity.cs')) +
    @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'parity') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $prAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $prSources -AssemblyName 'TwinCells.Tests.Parity'
  # M1 B2a: the platform suite (tests/offline/platform/*.cs) runs the M1 platform classes (every file of src/Platform and
  # src/Diagnostics) and, for the counter round trip, build/lib/PartsPass.cs on sample parts compiled with those same
  # files (a fourth assembly; Roslyn is a reference, like the parts-pass suite).
  # M1 B3a: src/Platform now holds HookHub (HarmonyLib types): the platform suite references the DCCM 0Harmony.dll of
  # RefDir (metadata; its tests do not patch).
  # M1 B3b: plus build/lib/LogGrammar.cs, the reader of docs/log-grammar.tsv (the static log-grammar test, D-M1-31).
  $harmonyRef = Join-Path $RefDir '0Harmony.dll'
  $plSources = @((Join-Path $TestDir 'TestKit.cs'), (Join-Path $RepoRoot 'build\lib\PartsPass.cs'), (Join-Path $RepoRoot 'build\lib\LogGrammar.cs')) +
    @(foreach ($d in 'src\Platform', 'src\Diagnostics') { Get-ChildItem -LiteralPath (Join-Path $RepoRoot $d) -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName }) +
    @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'platform') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $plAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $plSources -References ($ppRefs + $harmonyRef) -AssemblyName 'TwinCells.Tests.Platform'
  # M1 B3a: the HookHub suite (tests/offline/hookhub/*.cs): HookHub with the real HarmonyX 2.16.1 of RefDir on stand-in
  # targets in this process (a fifth assembly; src/Platform, src/Diagnostics, PartsPass.cs for the key cross-check). 0Harmony
  # is loaded from RefDir first (LoadFrom: its MonoMod dependencies resolve from the same folder), so the in-memory suite
  # binds to it by name.
  $hhSources = @((Join-Path $TestDir 'TestKit.cs'), (Join-Path $RepoRoot 'build\lib\PartsPass.cs')) +
    @(foreach ($d in 'src\Platform', 'src\Diagnostics') { Get-ChildItem -LiteralPath (Join-Path $RepoRoot $d) -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName }) +
    @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'hookhub') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $null = [Reflection.Assembly]::LoadFrom($harmonyRef)
  $detourRefs = @(foreach ($n in 'Mono.Cecil','MonoMod.Utils','MonoMod.Core','MonoMod.RuntimeDetour') { Join-Path $RefDir "$n.dll" })
  foreach ($dependency in $detourRefs) { $null = [Reflection.Assembly]::LoadFrom($dependency) }
  $hhAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $hhSources -References ($ppRefs + $harmonyRef + $detourRefs) -AssemblyName 'TwinCells.Tests.HookHub'
  # M1 B4a: the worker suite (tests/offline/worker/*.cs): the Steam worker sources (src.SteamWorker/, in the order of its
  # order.tsv) with the exact-count tests of its 8 transpiler installs, against the DCCM 0Harmony, Newtonsoft.Json and
  # Steamworks.NET of RefDir (a sixth assembly). Steamworks.NET is loaded from RefDir first, as 0Harmony above, so the
  # in-memory suite binds to it by name; its native steam_api64 is never called.
  $wkDir = Join-Path $RepoRoot 'src.SteamWorker'
  $wkOrder = @([IO.File]::ReadAllLines((Join-Path $wkDir 'order.tsv')) | Where-Object { $_.Trim().Length -gt 0 -and -not $_.StartsWith('#') } | ForEach-Object { Join-Path $wkDir $_.Split("`t")[1] })
  $wkSources = @((Join-Path $TestDir 'TestKit.cs')) + $wkOrder + @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'worker') -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
  $wkRefs = @($harmonyRef, (Join-Path $RefDir 'Newtonsoft.Json.dll'), (Join-Path $RefDir 'Steamworks.NET.dll'))
  $null = [Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Steamworks.NET.dll'))
  $wkAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $wkSources -References $wkRefs -AssemblyName 'TwinCells.Tests.Worker'

  # Replay the production difficulty callbacks against managed native writers. The
  # fixture provides only the proxy surface and DCCM routing state, with no game refs.
  $difficultySources = @((Join-Path $TestDir 'TestKit.cs')) +
    @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'src\Difficulty') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName) +
    @(Get-ChildItem -LiteralPath (Join-Path $TestDir 'fixtures\difficulty') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName) +
    @('legacy\PortableCore\RunLaunchDescriptor.cs', 'legacy\MUser.cs', 'src\Modes\SharedLoot\Rules\LootMode.cs' |
        ForEach-Object { Join-Path $RepoRoot $_ }) +
    @('BossSyncHelpers.cs','BossSyncConstants.cs' | ForEach-Object { Join-Path $RepoRoot "legacy\Mobs\Bosses\$_" })
  $difficultyAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $difficultySources -References (Join-Path $RefDir 'Newtonsoft.Json.dll') -AssemblyName 'TwinCells.Tests.DifficultyRuntime'
} catch { Write-Host "offline tests ERROR: $($_.Exception.Message)"; exit 2 }

$settings = [Collections.Generic.Dictionary[string,string]]::new()
$settings['FixtureDir'] = Join-Path $TestDir 'fixtures'
$settings['RefDir'] = [IO.Path]::GetFullPath($RefDir)
$settings['MemberList'] = Join-Path $RepoRoot 'build\gameproxy-members.txt'
$settings['RepoRoot'] = $RepoRoot
if ($AuditModsDir) { $settings['AuditModsDir'] = [IO.Path]::GetFullPath($AuditModsDir) }
$settings['RefPackDir'] = Join-Path $PSHOME 'ref'
if ($Build) { $settings['Build'] = [IO.Path]::GetFullPath($Build) }
if ($LogDir) { $settings['TempDir'] = Join-Path ([IO.Path]::GetFullPath($LogDir)) 'tmp'; New-Item -ItemType Directory -Force -Path $settings['TempDir'] | Out-Null }
$runner = $asm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result = @($runner.GetMethod('Run').Invoke($null, @($asm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
# M1 B1 review round 4: the resolver (a PowerShell script block) serves only the src suite above. The parts-pass suite
# compiles and emits samples with Roslyn, whose concurrent binding can raise AssemblyResolve (a satellite resource lookup)
# on a worker thread, where a script block cannot run: the process then dies of a stack overflow. Neither later suite
# needs the resolver.
[AppDomain]::CurrentDomain.remove_AssemblyResolve($resolver)
$ppRunner = $ppAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($ppRunner.GetMethod('Run').Invoke($null, @($ppAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
$prRunner = $prAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($prRunner.GetMethod('Run').Invoke($null, @($prAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
$plRunner = $plAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($plRunner.GetMethod('Run').Invoke($null, @($plAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
$hhRunner = $hhAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($hhRunner.GetMethod('Run').Invoke($null, @($hhAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
$wkRunner = $wkAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($wkRunner.GetMethod('Run').Invoke($null, @($wkAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
$difficultyRunner = $difficultyAsm.GetType('TwinCells.Tests.Offline.TestRunner', $true)
$result += @($difficultyRunner.GetMethod('Run').Invoke($null, @($difficultyAsm, [Collections.Generic.IReadOnlyDictionary[string,string]]$settings)))
if ($Build) {
  # The allocation test installs Harmony patches in its own managed process, on the actual built DLL.
  $counterTest = Join-Path $TestDir 'counters\Run-CounterAllocations.ps1'
  $counterDll = Join-Path $settings['Build'] 'mod\TwinCells\TwinCells.dll'
  $counterOut = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File $counterTest -Dll $counterDll -RefDir $settings['RefDir'] 2>&1)
  $counterExit = $LASTEXITCODE
  if ($LogDir) { [IO.File]::WriteAllLines((Join-Path $LogDir 'counter-allocations.log'), [string[]]$counterOut) }
  $counterResult = @($counterOut | Where-Object { $_ -clike 'PASS CounterAllocations.TestAllEntries:*' })
  if ($counterExit -eq 0 -and $counterResult.Count -eq 1) {
    $result += [string]$counterResult[0]
  } else {
    foreach ($line in $counterOut) { Write-Host $line }
    $result += "FAIL CounterAllocations.TestAllEntries: child exit $counterExit ($($counterResult.Count) pass lines)"
  }
}
$registryCase = 'NativeMobIdentityScanTests.TestRegistryScanMatchesUnfilteredSelection'
$aliasCase = 'NativeMobIdentityScanTests.TestEnsureMobTrackedAliasCache'
if ($Build) {
  # The alias replay uses unpatched proxy getters over a synthetic heap. The legacy
  # lookup replay patches those getters before JIT. Isolate their method bodies.
  $aliasArgs = @('-RefDir', $RefDir, '-Build', $Build)
  if ($LogDir) { $aliasArgs += @('-ScratchRoot', (Join-Path $LogDir 'mob-replay')) }
  $registryOutput = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File (Join-Path $TestDir 'Run-MobAliasReplay.ps1') @aliasArgs -RegistryScan)
  if ($LASTEXITCODE -eq 0) { $result += $registryOutput }
  else { $result += "FAIL ${registryCase}: $($registryOutput -join ' ')" }
  $aliasOutput = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File (Join-Path $TestDir 'Run-MobAliasReplay.ps1') @aliasArgs)
  if ($LASTEXITCODE -eq 0) { $result += $aliasOutput }
  else { $result += "FAIL ${aliasCase}: $($aliasOutput -join ' ')" }
  # A raw writer can disqualify the shortcut for the lifetime of a load context.
  $nativeCases = [ordered]@{
    NativeHookOnly = @('-NativeHookOnly')
    PreinstalledRaw = @('-PreinstalledRaw')
    SyncProxy = @('-SyncProxy')
    ThrowingTrace = @('-ThrowingTrace')
    ColdListener = @('-ColdListener')
    ColdWorldRetirement = @('-ColdWorldRetirement')
    ChannelChanges = @('-ChannelChanges')
    GlobalEvents = @('-GlobalEvents')
    SteadyPlay = @('-SteadyOnly')
    WarmReplacementEntry = @('-ReplacementEntry','Warm')
    RebuiltReplacementEntry = @('-ReplacementEntry','Rebuilt')
  }
  foreach ($case in $nativeCases.Keys) {
    $caseArgs = $nativeCases[$case]
    $nativeOutput = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File (Join-Path $TestDir 'Run-MobAliasReplay.ps1') @aliasArgs @caseArgs)
    $status = if ($LASTEXITCODE -eq 0) { 'PASS' } else { 'FAIL' }
    $result += "$status NativeMobIdentityScanTests.Test$case  [$nativeOutput]"
  }
} else {
  $result += "SKIP ${registryCase}: setting Build not given"
  $result += "SKIP ${aliasCase}: setting Build not given"
}
if ($Build -or $RequireB13) {
  $requiredCases = @(
    'PairTests.TestPairPowerLoss',
    'PairTests.TestPairPowerLossLarge',
    'PairTests.TestPairDurabilityOrder',
    'ReplicaMetadataTests.TestFirstReplicaLookupAfterWarmup',
    'ReplicaMetadataTests.TestReplicaMetadataWarmupFailureLeavesStartupAndLookupWorking',
    $registryCase
  )
  if ($Build) {
    $requiredCases += $aliasCase
    $requiredCases += @($nativeCases.Keys | ForEach-Object { "NativeMobIdentityScanTests.Test$_" })
  }
  foreach ($case in $requiredCases) {
    $pattern = '^(?:PASS|FAIL|SKIP) ' + [regex]::Escape($case) + '(?:$|: |  \[)'
    $matching = @($result | Where-Object { $_ -cmatch $pattern })
    if ($matching.Count -ne 1) {
      $result += "FAIL ${case}: expected one result for the required build case, got $($matching.Count)"
    } elseif ($matching[0].StartsWith('SKIP ')) {
      $index = [Array]::IndexOf($result, $matching[0])
      $result[$index] = 'FAIL ' + $matching[0].Substring(5) + ' (required build case skipped)'
    }
  }
}
if ($Build) {
  # Each replay owns process-wide mod state and loads the supplied DLL in a fresh CLR.
  $work = Join-Path (Split-Path $RepoRoot -Parent) 'TwinCells-verification-inputs'
  if (!$Python) {
    # The pinned pwsh distribution has a sibling Python runtime. Prefer it to the Store alias.
    $bundled = Join-Path $PSHOME '../../python/python.exe'
    $Python = if (Test-Path -LiteralPath $bundled -PathType Leaf) { (Resolve-Path -LiteralPath $bundled).ProviderPath } else { 'python' }
  }
  if (!$StoryRoot) { $StoryRoot = Join-Path $work 'story-test' }
  if (!$LootReviewDir) { $LootReviewDir = Join-Path $work 'shared-loot/review-sl4-fix4' }
  $replayRoot = if ($LogDir) { $LogDir } else { [IO.Directory]::CreateTempSubdirectory('tc-replays-').FullName }
  # PairNative includes K3 with both gateways and the downed Transitions matrix.
  # Fix16 covers the original cases plus HostAwardRestart (17) and CrossModeCarry (18).
  # GcRootTailNative (M2 B11 GC2): part 07's GC root tail receiver through DCCM's real native GC entry (Hook_gc_major).
  $replays = @(
    'DownedBranch', 'DownedAffectExpiry', 'HookSkipAudit', 'TransitionGate', 'RestartGateOrdering', 'CastleGraph',
    'NetHostLobby', 'ReceiveHardening', 'B16World', 'B11Hostile', 'PairPlayer', 'LobbySlotChooser',
    'SharedLootFix1', 'SharedLootFix2', 'SharedLootFix3', 'SharedLootFix4', 'SharedLootFix5',
    'SharedLootGateway', 'SharedLootPickup', 'SharedLootTransactions', 'SharedLootWire', 'PairNative',
    'Guardian', 'BossCombatReplay', 'BossCues', 'BossFactoryOrdering', 'BossReplicaOwners', 'StoryDeathAuthority', 'BossState'
    'Fix15', 'Fix16', 'Fix19', 'StoryTransport', 'PatchedJoin', 'DifficultyWire', 'GcRootTailNative',
    'GcRootTail', 'ReceiveIngress', 'ReceiveHeadroom', 'LinkQuality', 'SteamTelemetry', 'MobCounters', 'MobDraw',
    'AnimRepair', 'SnapshotFenceIndex', 'ActivationReuse', 'SteamJoinDeadlineFix2', 'DoorFixtureCache', 'SpectateFollow', 'B11Unproven',
    'SessionExitRaces', 'GuestHpFloor', 'TcpReliableFix3', 'TcpRealtimeBuffer', 'ReceiveOrdering', 'MobAnimSurvives', 'RoomEntryPresence',
    'RemoteWeaponOrder', 'B11Low', 'GuestHpOrder', 'MobMoveBudget', 'PositionMotion', 'ReviveRetry', 'ExitFenceFlush',
    'EarlyMoveConsume', 'GhostTeardown', 'HitBatching', 'Prejit', 'MobPrediction', 'MobConvergence',
    'AnimBacklog', 'CinematicBacklog', 'MobPayloadCache', 'TombstoneDiet', 'SendAllocs', 'Part19Reflection', 'LogOutsideLock',
    'HookScope', 'AttackTells', 'RenderDiet', 'SteamWriterFix2', 'FenceLoop', 'KeyframeDiet', 'GuestThreat',
    'LevelLoadPreparation', 'SteamMenuFix6', 'KillPending', 'SendCoalescer', 'Wire113', 'Extensions113', 'SeparatedRooms',
    'ManualRestartLoadFix9', 'MobMove2', 'DownedSync', 'SessionTeardown', 'ChallengeSeedJoin', 'LobbySequences', 'StrikeOwnership',
    'DoorWorld', 'StoryScenes', 'PairRunEnd', 'LinkLoss', 'MenuPad', 'CoopTexts', 'PartyHudScale', 'HitVerdict', 'HitImpulse',
    'RoomOwners', 'RoomHandover', 'CcIntent', 'PartnerWeapon', 'RunClock', 'LobbyTexts', 'SharedLootMoney', 'GuestEnemies',
    'RemoteActivation', 'FirstFight', 'SteamExit', 'EnemyPlaces', 'FlyFix', 'ContinueReadyFix12', 'StoryNativeProfile', 'GuestFeel', 'WorldWindows', 'EnemyMotion', 'PairFloorItems',
    'BossRushDoor'
  )
  foreach ($replay in $replays) {
    $driver = "$TestDir/Test-$replay.ps1"
    $extra = @()
    if ($replay -in 'Fix15','Fix16','Fix19') {
      $driver = if ($replay -eq 'Fix19') { "$TestDir/giant/Test-Fix19.ps1" } else { "$TestDir/giant/Test-Fix16.ps1" }
      if ($replay -eq 'Fix15') { $extra += '-Fix15' }
      $extra += @('-StoryRoot', $StoryRoot, '-Python', $Python, '-OutputDir', (Join-Path $replayRoot $replay))
    }
    if ($replay -eq 'SharedLootFix5') { $extra += @('-ReviewDir', $LootReviewDir) }
    if ($replay -eq 'StoryTransport') { $extra += '-Shipped' }
    $declared = (Get-Command -Name $driver).Parameters
    if ($declared.ContainsKey('RefDir')) { $extra += @('-RefDir', $RefDir) }
    if ($HlbootDat -and $declared.ContainsKey('HlbootDat')) { $extra += @('-HlbootDat', $HlbootDat) }
    $lines = @(& "$PSHOME/pwsh.exe" -NoProfile -File $driver -Build $Build @extra 2>&1)
    $code = $LASTEXITCODE
    if ($LogDir) { $lines | Set-Content -LiteralPath (Join-Path $LogDir "$replay.log") }
    if ($code -eq 0) { $result += "PASS $replay  [$($lines[-1])]" }
    else { $result += "FAIL $replay (exit $code): $($lines -join ' | ')" }
  }
}
$pass =@($result | Where-Object { $_.StartsWith('PASS') }).Count
$failed = @($result | Where-Object { $_.StartsWith('FAIL') }).Count
$skip = @($result | Where-Object { $_.StartsWith('SKIP') }).Count
$out = [Collections.Generic.List[string]]::new()
$out.Add("offline tests: sources=$($sources.Count) partspass sources=$($ppSources.Count) parity sources=$($prSources.Count) platform sources=$($plSources.Count) hookhub sources=$($hhSources.Count) worker sources=$($wkSources.Count) (repo $RepoRoot)")
foreach ($l in $result) { $out.Add($l) }
$out.Add("total=$($result.Count) pass=$pass fail=$failed skip=$skip")
$out.Add($(if ($failed -eq 0) { 'OFFLINE TESTS: PASS' } else { 'OFFLINE TESTS: FAIL' }))
if ($LogDir) { New-Item -ItemType Directory -Force -Path $LogDir | Out-Null; [IO.File]::WriteAllLines((Join-Path $LogDir 'offline-tests.log'), [string[]]$out) }
foreach ($l in $out) { Write-Host $l }
if ($failed -eq 0) { exit 0 } else { exit 1 }
