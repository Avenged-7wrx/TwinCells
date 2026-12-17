[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$RefDir,
  [Parameter(Mandatory)][string]$Build,
  [string]$ScratchRoot,
  [switch]$Freeze2,
  [switch]$RegistryScan,
  [switch]$ReviewOnly,
  [switch]$NativeHookOnly,
  [switch]$PreinstalledRaw,
  [switch]$SyncProxy,
  [switch]$ThrowingTrace,
  [switch]$ColdListener,
  [switch]$ColdWorldRetirement,
  [switch]$ChannelChanges,
  [switch]$GlobalEvents,
  [switch]$SteadyOnly,
  [ValidateRange(1,300)][int]$SteadySeconds = 3,
  [ValidateSet('Warm','Rebuilt')][string]$ReplacementEntry
)
# Offline managed replay. Harmony patches and JITted getter call sites belong to
# their loaded assembly, so run one build per process.
$ErrorActionPreference = 'Stop'
# Exact counter and injected getter ordinals require stationary JIT call sites on
# both sides. A CLR tier transition can legitimately make a cached attempt retry.
# Set this on the paired and registry replay children. The focused patch tests also run on
# the default, tiered runtime.
if (!$ReviewOnly -and !$NativeHookOnly -and !$PreinstalledRaw -and !$SyncProxy -and !$ThrowingTrace -and !$ColdListener -and !$ChannelChanges -and !$GlobalEvents -and !$SteadyOnly -and !$ReplacementEntry -and $env:DOTNET_TieredCompilation -ne '0') {
  $child = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
  $child.UseShellExecute = $false
  $child.Environment['DOTNET_TieredCompilation'] = '0'
  foreach ($word in @('-NoProfile','-NonInteractive','-File',$PSCommandPath,'-RefDir',$RefDir,'-Build',$Build)) {
    $child.ArgumentList.Add($word)
  }
  if ($ScratchRoot) { $child.ArgumentList.Add('-ScratchRoot'); $child.ArgumentList.Add($ScratchRoot) }
  if ($RegistryScan) { $child.ArgumentList.Add('-RegistryScan') }
  if ($Freeze2) { $child.ArgumentList.Add('-Freeze2') }
  if ($ColdWorldRetirement) { $child.ArgumentList.Add('-ColdWorldRetirement') }
  $process = [Diagnostics.Process]::Start($child)
  try { $process.WaitForExit(); $code = $process.ExitCode } finally { $process.Dispose() }
  exit $code
}
$temporaryRoot = $null
if (!$ScratchRoot) {
  $temporaryRoot = [IO.Directory]::CreateTempSubdirectory('TwinCells-MobReplay-')
  $ScratchRoot = $temporaryRoot.FullName
}
try {
  $env:DCCM_OverridePath_CORE_ROOT = Join-Path ([IO.Path]::GetFullPath($ScratchRoot)) 'dccm/coremod'
  $repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
  $harmony = Join-Path $RefDir '0Harmony.dll'
  [void][Reflection.Assembly]::LoadFrom($harmony)
  $sources = @('TestKit.cs', 'hookhub/NativeMobIdentityScanTests.cs', 'hookhub/NativeMobIdentityCacheTests.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
  $refs = @($harmony) + @(foreach ($n in 'MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') { Join-Path $RefDir "$n.dll" })
  $assembly = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $sources -References $refs
  $settings = [Collections.Generic.Dictionary[string,string]]::new()
  $settings.Add('RefDir', [IO.Path]::GetFullPath($RefDir))
  $settings.Add('Build', [IO.Path]::GetFullPath($Build))
  if ($ReviewOnly) { $settings.Add('ReviewOnly', 'true') }
  if ($NativeHookOnly) { $settings.Add('NativeHookOnly', 'true') }
  if ($PreinstalledRaw) { $settings.Add('PreinstalledRaw', 'true') }
  if ($SyncProxy) { $settings.Add('SyncProxy', 'true') }
  if ($ThrowingTrace) { $settings.Add('ThrowingTrace', 'true') }
  if ($ColdListener) { $settings.Add('ColdListener', 'true') }
  if ($ColdWorldRetirement) { $settings.Add('ColdWorldRetirement', 'true') }
  if ($ChannelChanges) { $settings.Add('ChannelChanges', 'true') }
  if ($GlobalEvents) { $settings.Add('GlobalEvents', 'true') }
  if ($SteadyOnly) { $settings.Add('SteadyOnly', $SteadySeconds.ToString([Globalization.CultureInfo]::InvariantCulture)) }
  if ($ReplacementEntry) { $settings.Add('ReplacementEntry', $ReplacementEntry) }
  $ctx = [Activator]::CreateInstance($assembly.GetType('TwinCells.Tests.Offline.TestContext'), [object[]]@($settings))
  $ctx.Note("DOTNET_TieredCompilation=$($env:DOTNET_TieredCompilation ?? 'runtime default')")
  $type = $assembly.GetType('TwinCells.Tests.Offline.NativeMobIdentityScanTests')
  if ($RegistryScan) {
    $type.GetMethod('ReplayRegistryScan').Invoke($null, [object[]]@($ctx))
    "PASS NativeMobIdentityScanTests.TestRegistryScanMatchesUnfilteredSelection  [$($ctx.Notes -join '; ')]"
    return
  }
  $type.GetMethod('ReplayEnsure').Invoke($null, [object[]]@($ctx, ![bool]$Freeze2))
  "PASS NativeMobIdentityScanTests.TestEnsureMobTrackedAliasCache  [$($ctx.Notes -join '; ')]"
}
catch {
  $failure = $_.Exception.GetBaseException()
  "$failure ($($ctx.Notes -join '; '))"
  exit 1
}
finally {
  if ($temporaryRoot) {
    $actual = Get-Item -LiteralPath $temporaryRoot.FullName
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($actual.Parent.FullName -ne $temp -or $actual.Name -notlike 'TwinCells-MobReplay-*' -or
        ($actual.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'unexpected replay scratch directory' }
    Remove-Item -LiteralPath $actual.FullName -Recurse -Force
  }
}
