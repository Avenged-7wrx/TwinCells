[CmdletBinding()]
param(
  # The spec Invoke-ModuleHarness.ps1 writes into its -ReportDir: harness image, TwinCells.dll, 0Harmony.dll, RefDir, the
  # grammar file, the result path, the scenario filter.
  [Parameter(Mandatory)][string]$Spec,
  [string]$ExitShutdownTrace,
  [string]$ExitShutdownHold
)
# Child of gate G10 (build/gates/G10/Invoke-ModuleHarness.ps1): loads the DCCM 0Harmony.dll (its MonoMod dependencies
# resolve from the same folder), the built TwinCells.dll and the harness assembly TwinCells.Tests.Parts into this process
# (its own process: the static state of TwinCells.dll and Harmony's patches belong to the harness alone) and runs
# TwinCells.Tests.Parts.G10.Harness.Run, which writes the result file. Exit code 0 = result written, 2 = error.
$ErrorActionPreference = 'Stop'
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  $s = Get-Content -Raw -LiteralPath $Spec | ConvertFrom-Json
  foreach ($k in 'harness', 'dll', 'harmony', 'refDir', 'grammar', 'result') { if (-not $s.$k) { throw "spec $Spec has no '$k'" } }
  $null = [Reflection.Assembly]::LoadFrom([string]$s.harmony)
  $null = [Reflection.Assembly]::LoadFrom([string]$s.dll)
  $asm = [Reflection.Assembly]::LoadFrom([string]$s.harness)
  if ($asm.GetName().Name -cne 'TwinCells.Tests.Parts') { throw "the harness is named '$($asm.GetName().Name)'" }
  if ($ExitShutdownTrace) {
    foreach ($name in 'ModCore.dll', 'ModCore.Common.dll', 'HashlinkSharp.dll', 'Serilog.dll', 'GameProxy.dll') {
      $null = [Reflection.Assembly]::LoadFrom((Join-Path $s.refDir $name))
    }
    $null = $asm.GetType('TwinCells.Tests.Parts.G10.DualSenseExitShutdownCase', $true).GetMethod('Run').Invoke($null, @($ExitShutdownTrace, $ExitShutdownHold))
    throw 'DualSense exit shutdown child returned'
  }
  $run = $asm.GetType('TwinCells.Tests.Parts.G10.Harness', $true).GetMethod('Run')
  $null = $run.Invoke($null, @([string]$Spec))
  exit 0
} catch {
  $e = $_.Exception; while ($e -is [Reflection.TargetInvocationException] -and $e.InnerException) { $e = $e.InnerException }
  Write-Host "G10Child ERROR: $($e.GetType().Name): $($e.Message)"
  exit 2
}
