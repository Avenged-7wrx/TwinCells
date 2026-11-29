[CmdletBinding()]
param(
  # DCCM 35.13.5 host DLLs + runtime GameProxy.dll (the build's RefDir). Default: build/local.json RefDir.
  [string]$RefDir,
  # Optional: a coremod/mods folder to run the legacy guard on (read-only listing), e.g. an audit copy.
  [string]$AuditModsDir,
  # Optional: folder that receives offline-tests.log. Its subfolder tmp\ is the tests' TempDir (M1 B2 review round 1: the
  # IlBytes test that replaces a loaded file); without -LogDir that test is skipped.
  [string]$LogDir,
  # Optional build.ps1 output folder. Supplying it requires the named B13 DLL tests to run.
  [string]$Build,
  # Require the named B13 cases even if -Build was omitted from a build-verification invocation.
  [switch]$RequireB13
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
    'src\Identity\Product.cs', 'src\Compat\LegacyNames.cs', 'src\Compat\PeerCompat.cs',
    'src\Settings\LegacySettingsImport.cs', 'src\Settings\MenuConfigLocation.cs',
    'src\Startup\LegacyGuard.cs', 'src\Startup\EnvironmentPins.cs', 'src\Startup\ProxyMemberCheck.cs',
    'legacy\MultiplayerSettingsStorage.cs') | ForEach-Object { Join-Path $RepoRoot $_ }
  $sources += @(Get-ChildItem -LiteralPath $TestDir -Filter *.cs -File | Sort-Object Name | ForEach-Object FullName)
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
  $hhAsm = & (Join-Path $RepoRoot 'build\gates\Compile-InMemory.ps1') -Sources $hhSources -References ($ppRefs + $harmonyRef) -AssemblyName 'TwinCells.Tests.HookHub'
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
if ($Build -or $RequireB13) {
  $requiredB13 = @(
    'ReplicaMetadataTests.TestFirstReplicaLookupAfterWarmup',
    'ReplicaMetadataTests.TestReplicaMetadataWarmupFailureLeavesStartupAndLookupWorking',
    'NativeMobIdentityScanTests.TestRegistryScanMatchesUnfilteredSelection'
  )
  foreach ($case in $requiredB13) {
    $pattern = '^(?:PASS|FAIL|SKIP) ' + [regex]::Escape($case) + '(?:$|: |  \[)'
    $matching = @($result | Where-Object { $_ -cmatch $pattern })
    if ($matching.Count -ne 1) {
      $result += "FAIL ${case}: expected one result for the required B13 case, got $($matching.Count)"
    } elseif ($matching[0].StartsWith('SKIP ')) {
      $index = [Array]::IndexOf($result, $matching[0])
      $result[$index] = 'FAIL ' + $matching[0].Substring(5) + ' (required B13 case skipped)'
    }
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
