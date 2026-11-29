# Managed checks of the pure CoopComboFix rules (no game types). pwsh 7. Same shape as alpha2-lobby\Test-Managed.ps1:
# compiles source\*Rules.cs + checks\*Checks.cs in memory and calls every public static class whose name ends in "Checks"
# through its static int Run(). Prints "ComboFixChecks: PASS" and "ALL PASS" (the lines a G9 suite row can expect).
# The other offline checks of this part: checks\Test-Fingerprint.ps1 (symbolic GameProxy pin), checks\Test-Glue.ps1 (the
# built DLL bound against the real release DLL: IL pins, hook signatures, Harmony patch shapes, handler semantics) and
# checks\Test-Mutants.ps1 (every rules mutant must fail here).
param([string[]]$Only=@(),[string]$RulesPath='')   # -RulesPath: a mutated copy of ComboFixRules.cs (Test-Mutants.ps1)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$rules=@(if($RulesPath){Get-Item -LiteralPath $RulesPath}else{Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'source') -File -Filter '*Rules.cs'})
$files=@(@($rules)+@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'checks') -File -Filter '*Checks.cs')|Where-Object{$n=$_.Name;!$Only.Count -or @($Only|Where-Object{$n -like ($_+'*')}).Count}|Sort-Object Name)
if(!$files.Count){'no rules/checks files';return}
$asm=Add-Type -Path $files.FullName -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1
$failures=0
foreach($t in ($asm.Assembly.GetTypes()|Where-Object{$_.IsPublic -and $_.Name -like '*Checks'}|Sort-Object Name)){
  $run=$t.GetMethod('Run',[Reflection.BindingFlags]'Public,Static',$null,[Type[]]@(),$null)
  if(!$run){Write-Host "$($t.Name): no static Run()";$failures++;continue}
  $n=[int]$run.Invoke($null,$null);Write-Host ('{0}: {1}' -f $t.Name,$(if($n){"$n FAILED"}else{'PASS'}));$failures+=$n
}
if($failures){throw "$failures managed check(s) failed"}
'ALL PASS'
