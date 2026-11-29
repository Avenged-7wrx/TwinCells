# M1 B2b (TwinCells G9 suite rules.Diag): derived from Alpha2 verification files
# (48225911EC53E039B4792D5C9670C8238F79A024C9D319CF26B5D066FFDC67BD). Kept unchanged: its lines :8-10, :12-13, :15-17,
# :34-35 (suite 1, CoopDiagChecks on the pure rules). Removed: the -GameRoot parameter and its check (:7, :11; the audit
# host copy is never read in M1), suite 2 CoopDiagPinChecks (:19-25; deleted with the pin table, G-PATCH and G6 replace
# it) and suite 8 OptGuardChecks (:27-32; a bound suite on TwinCells.dll in batch B11). Prints "CoopDiagChecks: PASS n/n"
# and "ALL PASS". The original header :1-5 follows (its :6 named the audit host input and is dropped).
# G9 driver of the CoopDiag pack row (Alpha2 integration fragment, 2026-11-12; snapshot root tests\suite-files\CoopDiag).
# Derived from alpha2-diag\Test-Managed.ps1 (AE076EBF6522A9790B583DE0485DBA35029C880369AFF5A5072033DAA4906E3B): its suites
# 1 CoopDiagChecks (pure rules), 2 CoopDiagPinChecks (every IL/field/file pin of CoopDiagPinTable re-read from the pinned
# files, with mutants) and 8 OptGuardChecks (no patch target in CoopOpt's foreign-patch guards). Those lines are copied
# unchanged (Test-Managed.ps1 :23-36, :50, :74-78, :81-82); suites 3-7 are not run here (tests\suites.json notRun reasons).
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-PackSuite.ps1 must run under pwsh 7'}
$here=$PSScriptRoot
$failures=0
function Report([string]$Suite,[int]$Total,$Failed){if(@($Failed).Count){Write-Host ("{0}: FAIL {1}/{2} failed: {3}" -f $Suite,@($Failed).Count,$Total,(@($Failed) -join ', '));$script:failures++}else{Write-Host ("{0}: PASS {1}/{1}" -f $Suite,$Total)}}

# 1. Rules.
$a=Add-Type -Path @((Join-Path $here 'source\CoopDiagRules.cs'),(Join-Path $here 'checks\CoopDiagChecks.cs')) -PassThru -CompilerOptions '/nowarn:1701'|Select-Object -First 1
$t=0;$f=[CoopDiagChecks]::Run([ref]$t);if($t -lt 60){Write-Host "CoopDiagChecks: FAIL only $t checks ran";$failures++}else{Report 'CoopDiagChecks' $t $f}
if($failures){throw "$failures managed check suite(s) failed"}
'ALL PASS'
