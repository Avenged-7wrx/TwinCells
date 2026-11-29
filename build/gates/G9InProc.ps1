[CmdletBinding()]
param(
  # The suite spec G9.ps1 writes into its -ReportDir (inproc\<id>\spec.json): id, exact assembly name, compiled image
  # path, dependency files, entry type and method, settings (or null), result path, unload rounds.
  [Parameter(Mandatory)][string]$Spec
)
# Child of gate G9 (build/gates/G9.ps1; M1 B2 review round 1, finding "the replay suite's collectible context never
# unloads, and G9 never checks that it does"): runs ONE in-process suite in this process, through
# TwinCells.Gates.G9Runner (build/gates/G9Loader.cs): the compiled image (exact assembly name, item 12) is loaded into one
# collectible G9LoadContext, its entry runs, the context is unloaded, and up to <unloadRounds> forced collections show
# whether it went away. Writes only the result file the spec names (JSON: error, lines, resolved, unloaded = the round the
# context was gone, -1 = still alive). Each suite gets its own process, so a context that stays alive ends with it. The
# environment is G9's (hermetic). Exit code 0 = result written (the suite's own verdict is in it), 2 = error. M1 B5a: a spec
# with context "default" (a bound-suite mode that patches with HarmonyX; G9.ps1 $DefaultContext) runs in this process's
# default context (G9Runner.RunDefault); its result says unloaded = 0 (no unload check).
$ErrorActionPreference = 'Stop'
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  $s = Get-Content -Raw -LiteralPath $Spec | ConvertFrom-Json
  foreach ($k in 'id', 'exact', 'image', 'entryType', 'entryMethod', 'result', 'unloadRounds') { if ($null -eq $s.$k -or "$($s.$k)" -eq '') { throw "spec $Spec has no '$k'" } }
  if (-not ('TwinCells.Gates.G9Runner' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'G9Loader.cs') -CompilerOptions '/nowarn:1701' }
  $settings = $null
  if ($null -ne $s.settings) {
    $d = [Collections.Generic.Dictionary[string, string]]::new()
    foreach ($p in $s.settings.PSObject.Properties) { $d[$p.Name] = [string]$p.Value }
    $settings = [Collections.Generic.IReadOnlyDictionary[string, string]]$d
  }
  $res = [TwinCells.Gates.G9RunResult]::new()
  if ([string]$s.context -eq 'default') {
    # M1 B5a: a bound suite that patches with HarmonyX runs in the default context (G9Loader.cs RunDefault); 0 = no unload
    [TwinCells.Gates.G9Runner]::RunDefault([string]$s.id, [string]$s.image, [string]$s.exact, [string[]]@($s.deps | Where-Object { $_ }),
      [string]$s.entryType, [string]$s.entryMethod, $settings, $res)
    $rounds = 0
  } else {
    $weak = [TwinCells.Gates.G9Runner]::Run([string]$s.id, [IO.File]::ReadAllBytes([string]$s.image), [string]$s.exact, [string[]]@($s.deps | Where-Object { $_ }),
      [string]$s.entryType, [string]$s.entryMethod, $settings, $res)
    $Error.Clear()
    $rounds = [TwinCells.Gates.G9Runner]::WaitUnloaded($weak, [int]$s.unloadRounds)
  }
  $out = [ordered]@{ error = $res.Error; lines = @($res.Lines); resolved = @($res.Resolved); unloaded = $rounds }
  [IO.File]::WriteAllText([string]$s.result, ($out | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
  exit 0
} catch { Write-Host "G9InProc ERROR: $($_.Exception.Message)"; exit 2 }
