# Managed checks of CoopNameplateFix (unit U4). pwsh 7. Pattern of alpha2-lobby\Test-Managed.ps1: compiles
# source\NameplateRules.cs + checks\NameplateChecks.cs in memory (no game assemblies) and runs NameplateChecks.Run().
# Then a source guard: no part source file accesses a textColor member (owner decision 6: the player colour is kept; the
# CoopLobby colour is written by CoopLobby only). Output lines: "NameplateChecks: PASS (<n> checks)",
# "NameplateSourceGuard: PASS", "ALL PASS"; any failure throws (exit code 1).
# -RulesPath: run the checks against another copy of NameplateRules.cs (mutants\Test-Mutants.ps1).
param([string]$RulesPath=(Join-Path $PSScriptRoot 'source/NameplateRules.cs'),[switch]$SkipSourceGuard)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$checks=Join-Path $PSScriptRoot 'checks/NameplateChecks.cs'
$asm=Add-Type -Path @($RulesPath,$checks) -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1
$type=$asm.Assembly.GetType('NameplateChecks',$true)
$failures=[int]$type.GetMethod('Run').Invoke($null,$null)
$count=[int]$type.GetProperty('Count').GetValue($null)
if($count -lt 100){throw "only $count checks ran"}
Write-Host ('NameplateChecks: {0} ({1} checks)' -f $(if($failures){"$failures FAILED"}else{'PASS'}),$count)
if($failures){throw "$failures managed check(s) failed"}
if(!$SkipSourceGuard){
    # code only: each line up to its first "//" (no source line of the part has "//" inside a string literal)
    $hits=@(foreach($f in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'source') -File -Filter '*.cs'){$n=0;foreach($line in [IO.File]::ReadAllLines($f.FullName)){$n++;$code=($line -split '//',2)[0];if($code -cmatch '(\.\s*|\b)(textColor|set_textColor|get_textColor)\b'){"$($f.Name):$n"}}})
    if($hits.Count){$hits|ForEach-Object{Write-Host "  FAIL: textColor access $_"};throw 'source guard failed'}
    Write-Host 'NameplateSourceGuard: PASS'
}
'ALL PASS'
