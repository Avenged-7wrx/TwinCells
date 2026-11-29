# Managed checks of the pure rules (no game types). pwsh 7. Compiles *Rules.cs + *Checks.cs of this folder
# in memory and calls every public static class whose name ends in "Checks" through its static int Run().
param([string[]]$Only=@())   # e.g. -Only LobbyCap  (file-name prefixes)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$files=@(Get-ChildItem -LiteralPath $PSScriptRoot -File|Where-Object{$_.Name -like '*Rules.cs' -or $_.Name -like '*Checks.cs'}|Where-Object{$n=$_.Name;!$Only.Count -or @($Only|Where-Object{$n -like ($_+'*')}).Count}|Sort-Object Name)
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
