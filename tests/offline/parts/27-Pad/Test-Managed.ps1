# Managed checks of CoopPadFix (unit U5). pwsh 7. Pattern of alpha2-lobby\Test-Managed.ps1: compiles the game-free part
# sources (source\PadFixRules.cs, source\PadFixNativeAbi.cs) with checks\*Checks.cs in memory and calls every public
# static class whose name ends in "Checks" through its static int Run(). Prints "<Name>: PASS" per class and "ALL PASS".
# -SourceRoot / -ChecksRoot: used by checks\Test-Mutants.ps1 to run the same checks over a mutated copy.
param([string]$SourceRoot=(Join-Path $PSScriptRoot 'source'),[string]$ChecksRoot=(Join-Path $PSScriptRoot 'checks'))
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$files=@(@('PadFixRules.cs','PadFixNativeAbi.cs')|ForEach-Object{Join-Path $SourceRoot $_})+@(Get-ChildItem -LiteralPath $ChecksRoot -File -Filter '*Checks.cs'|Sort-Object Name|ForEach-Object FullName)
foreach($f in $files){if(!(Test-Path -LiteralPath $f -PathType Leaf)){throw "Missing $f"}}
$asm=Add-Type -Path $files -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1
$failures=0
foreach($t in ($asm.Assembly.GetTypes()|Where-Object{$_.IsPublic -and $_.Name -like '*Checks'}|Sort-Object Name)){
  $run=$t.GetMethod('Run',[Reflection.BindingFlags]'Public,Static',$null,[Type[]]@(),$null)
  if(!$run){Write-Host "$($t.Name): no static Run()";$failures++;continue}
  $n=[int]$run.Invoke($null,$null);Write-Host ('{0}: {1}' -f $t.Name,$(if($n){"$n FAILED"}else{'PASS'}));$failures+=$n
}
if($failures){throw "$failures managed check(s) failed"}
'ALL PASS'
