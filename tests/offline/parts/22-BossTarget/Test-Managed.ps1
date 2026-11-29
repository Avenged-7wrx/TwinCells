# M1 B2b (TwinCells G9 suite rules.BossTarget): derived from Alpha2 verification files
# (3FDB7EEEE81CD8A6DBB3738A71E9754EC8F8201A1158AA3991DA804A3EA48184). Kept unchanged: its lines :1-4, :15-18, :30-37, :61-63
# (the rules group: CoopBossTargetRules.cs + CoopBossTargetChecks.cs). Changed: the parameter line :14 now accepts only
# -Group rules (and -SourceRoot), since the other groups left the suite. Removed: the default run over all groups (:19-29),
# the pins group (:5-7, :38, :53-60; CoopBossTargetPinChecks against the audit host copy, deleted in M1: G-PATCH and G8
# replace it) and the glue group (:8-10, :39-52; a bound suite on TwinCells.dll in batch B7), and the header lines :11-13
# that describe all three. Prints "CoopBossTargetChecks: PASS n/n".
# Managed checks of CoopBossTargetFix (unit U3). pwsh 7 only. Three groups, each in its own pwsh process (the rules type is
# compiled into several of them, and the glue modes need fresh static state):
#   rules  source\CoopBossTargetRules.cs + checks\CoopBossTargetChecks.cs: the pure decision table, allowlist, switches, pin
#          table shape, fault gate and log limiter (no game files).
param([ValidateSet('rules')][string]$Group='rules',[string]$SourceRoot='')
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
if(!$SourceRoot){$SourceRoot=Join-Path $PSScriptRoot 'source'}
$checksRoot=Join-Path $PSScriptRoot 'checks'
try{
    if($Group -eq 'rules'){
        Add-Type -Path @((Join-Path $SourceRoot 'CoopBossTargetRules.cs'),(Join-Path $checksRoot 'CoopBossTargetChecks.cs')) -CompilerOptions '/nowarn:1701'
        $n=[CoopBossTargetChecks]::Run();$total=[CoopBossTargetChecks]::Total
        if($total -lt 100){"CoopBossTargetChecks: FAIL only $total checks ran";exit 1}
        if($n){"CoopBossTargetChecks: FAIL $n of $total";exit 1}
        "CoopBossTargetChecks: PASS $total/$total";exit 0
    }
}catch{
    "RESULT: FAIL exception in group ${Group}: "+$_.Exception.GetBaseException().Message;exit 1
}
