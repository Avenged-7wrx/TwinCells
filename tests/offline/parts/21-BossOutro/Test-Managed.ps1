# M1 B2b (TwinCells G9 suite rules.BossOutro): derived from Alpha2 verification files
# (C38258BF7ECB4857EC28E7A00BA6CC37DA16A5BAA58A714BEB1C0D9DE61545E2). Kept unchanged: its lines :1-3, :9-11, :13-15, :25-26
# (part 1, BossOutroChecks with its in-memory mutants). Removed: the -SkipProxy parameter (:8), the reference list used only
# by part 2 (:12) and part 2 itself (:16-24, BossOutroProxyChecks against the audit host's GameProxy; deleted with
# BossOutroProxyFingerprint.cs in M1, G8 replaces it), and the header lines :4-7 that describe part 2.
# Prints "BossOutroChecks: <n> checks, <n> passed; mutants killed <m>/<m>" (written by the checks), "BossOutroChecks: PASS"
# and "ALL PASS".
# Managed checks of the CoopBossOutroFix part (unit U1). pwsh 7. No game runs; nothing is written.
#  1. BossOutroChecks: source\BossOutroRules.cs + checks\BossOutroChecks.cs compiled in memory (no game types): oracle tables
#     of every decision, each table run against deliberately broken copies of the decision (mutants; each must be caught).
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$src=Join-Path $PSScriptRoot 'source';$chk=Join-Path $PSScriptRoot 'checks'
$failures=0
Add-Type -Path (Join-Path $src 'BossOutroRules.cs'),(Join-Path $chk 'BossOutroChecks.cs') -CompilerOptions '/nowarn:1701'
$n=[BossOutroChecks]::Run();Write-Host ('BossOutroChecks: {0}' -f $(if($n){"$n FAILED"}else{'PASS'}));$failures+=$n
if($failures){throw "$failures managed check(s) failed"}
'ALL PASS'
