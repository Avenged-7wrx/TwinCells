# Compiles the pure rules + checks (no game assemblies) and runs them. pwsh 7 only.
# Prints one line: RESULT: PASS n/n   or   RESULT: FAIL with the failed check names.
param([string]$Rules=(Join-Path $PSScriptRoot 'FrameFixRules.cs'))
$ErrorActionPreference='Stop'
try
{
    Add-Type -Path $Rules,(Join-Path $PSScriptRoot 'FrameFixChecks.cs')
    $total=0
    $failed=[FrameFixChecks]::Run([ref]$total)
    if($total -lt 30){"RESULT: FAIL only $total checks ran";exit 1}
    if($failed.Count -eq 0){"RESULT: PASS $total/$total";exit 0}
    "RESULT: FAIL $($total-$failed.Count)/$total failed: "+($failed -join ', ');exit 1
}
catch
{
    "RESULT: FAIL exception: "+$_.Exception.Message;exit 1
}
