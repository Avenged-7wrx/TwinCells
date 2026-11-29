# M1 B2b (TwinCells G9 suite rules.ReviveCost): derived from Alpha2 verification files
# (2D9D0BEE6C305DFC37A429BCDCAB7160519DA324EBAE440A709DD270AB7944D0). Kept unchanged: its lines :1-3, :5, :7-10, :12-24.
# Changed: the base mod for CoopReviveCostChecks.BaseDll (the IL-pin recomputation) is the parameter -BaseDll, which G9
# fills with the release DLL of build/local.json ReleaseDll (SHA-256 378BE6B0..., the same file the checks pin); the
# original read it from the audit host copy (:11, header :4, both replaced). Parameter line :6 gained -BaseDll.
# Managed checks of part CoopReviveCostFix's pure rules. pwsh 7, offline. Pattern of alpha2-lobby\Test-Managed.ps1: compiles
# source\CoopReviveCostRules.cs (or -Rules <mutant copy>, used by Test-Mutants.ps1) + checks\*Checks.cs in memory and runs
# every public static class whose name ends in "Checks" through its static int Run(). CoopReviveCostChecks.BaseDll is the
# release base mod given by -BaseDll (378BE6B0, read only), for the IL-pin recomputation.
# Output: "CoopReviveCostChecks: PASS", "ALL PASS", "RESULT: PASS <n>/<n>"; on failure "RESULT: FAIL" and exit code 1.
param([string]$Rules='',[Parameter(Mandatory)][string]$BaseDll)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$rulesFile=if($Rules){[IO.Path]::GetFullPath($Rules)}else{Join-Path $PSScriptRoot 'source\CoopReviveCostRules.cs'}
$files=@($rulesFile)+@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'checks') -File -Filter '*Checks.cs'|Sort-Object Name|ForEach-Object FullName)
$base=[IO.Path]::GetFullPath($BaseDll)
try{$asm=Add-Type -Path $files -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1}catch{"COMPILE FAILED: $($_.Exception.Message)";'RESULT: FAIL';exit 1}
$failures=0;$total=0
foreach($t in ($asm.Assembly.GetTypes()|Where-Object{$_.IsPublic -and $_.Name -like '*Checks'}|Sort-Object Name)){
  $run=$t.GetMethod('Run',[Reflection.BindingFlags]'Public,Static',$null,[Type[]]@(),$null)
  if(!$run){Write-Host "$($t.Name): no static Run()";$failures++;continue}
  $f=$t.GetField('BaseDll');if($f){$f.SetValue($null,$base)}
  try{$n=[int]$run.Invoke($null,$null)}catch{Write-Host "$($t.Name): threw $($_.Exception.GetBaseException().Message)";$n=1}
  $p=$t.GetProperty('Total');if($p){$total+=[int]$p.GetValue($null)}
  Write-Host ('{0}: {1}' -f $t.Name,$(if($n){"$n FAILED"}else{'PASS'}));$failures+=$n
}
if($failures){"RESULT: FAIL ($failures failed of $total)";exit 1}
'ALL PASS'
"RESULT: PASS $total/$total"
