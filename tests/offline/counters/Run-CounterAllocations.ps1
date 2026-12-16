[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Dll,
  [Parameter(Mandatory)][string]$RefDir,
  [switch]$Baseline
)

# Run in a fresh pwsh process per DLL. No module initialization or game runner is invoked.
$ErrorActionPreference = 'Stop'
try {
  $dllPath = (Resolve-Path -LiteralPath $Dll).Path
  $refsPath = (Resolve-Path -LiteralPath $RefDir).Path
  $refFiles = @('0Harmony.dll', 'Mono.Cecil.dll', 'MonoMod.Utils.dll') | ForEach-Object { Join-Path $refsPath $_ }
  foreach ($file in $refFiles) { $null = [Reflection.Assembly]::LoadFrom($file) }
  $compile = Join-Path $PSScriptRoot '..\..\..\build\gates\Compile-InMemory.ps1'
  $sources = @('CounterAllocations.cs', 'CounterAllocationFixture.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
  $assembly = & $compile -Sources $sources -References $refFiles -AssemblyName 'TwinCells.Tests.CounterAllocations'
  $test = $assembly.GetType('TwinCells.Tests.Offline.CounterAllocations', $true).GetMethod('Run')
  $build = if ($Baseline) { 'before' } else { 'after' }
  "build=$build sha256=$((Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash)"
  # Finish collecting the in-memory compiler's temporary objects before the allocation fixture starts.
  [GC]::Collect()
  [GC]::WaitForPendingFinalizers()
  [GC]::Collect()
  $test.Invoke($null, @($dllPath, $refsPath, [bool]$Baseline))
  exit 0
} catch {
  [Console]::Error.WriteLine(($_.Exception.InnerException ?? $_.Exception).ToString())
  exit 1
}
