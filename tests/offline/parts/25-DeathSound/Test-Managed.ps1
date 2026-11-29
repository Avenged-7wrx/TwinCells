# Managed checks of CoopDeathSoundFix's pure rules, plus mutation testing. pwsh 7. No game, nothing written outside the
# process (Add-Type compiles in memory). Pattern: alpha2-lobby\Test-Managed.ps1 (rules + checks compiled together, every
# public *Checks class run through its static int Run()) and the opt-20261111\mutants runners (each mutant is one exact
# textual change of the rules file that must make the checks fail).
#   source\DeathSoundRules.cs  + checks\DeathSoundChecks.cs  -> "DeathSoundChecks: PASS"
#   checks\DeathSoundMutants.json: every mutant applies exactly once and is killed -> "Mutants: killed N/N"
# Prints "ALL PASS" only when both hold; throws otherwise.
param([switch]$NoMutants)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-Managed.ps1 must run under pwsh 7'}
$rules=Join-Path $PSScriptRoot 'source\DeathSoundRules.cs'
$checks=Join-Path $PSScriptRoot 'checks\DeathSoundChecks.cs'
$refs=@((Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName)
function Invoke-Checks([string]$RulesText,[string]$Tag){
    # Each compilation gets its own type names (suffix) so the mutants can be loaded into this one process.
    $suffix='_'+$Tag
    $r=$RulesText -replace '\bDeathSoundRules\b',('DeathSoundRules'+$suffix)
    $c=(Get-Content -LiteralPath $checks -Raw) -replace '\bDeathSoundRules\b',('DeathSoundRules'+$suffix) -replace '\bDeathSoundChecks\b',('DeathSoundChecks'+$suffix)
    # One compilation unit: both files' using directives first, then both bodies.
    $usings=[Collections.Generic.List[string]]::new();$bodies=@()
    foreach($text in @($r,$c)){$lines=$text -split "`r?`n";$k=0;while($k -lt $lines.Count -and ($lines[$k] -match '^\s*using\s' -or $lines[$k].Trim() -eq '')){if($lines[$k].Trim() -ne '' -and !$usings.Contains($lines[$k].Trim())){$usings.Add($lines[$k].Trim())};$k++};$bodies+=($lines[$k..($lines.Count-1)] -join "`n")}
    $asm=(Add-Type -TypeDefinition (($usings -join "`n")+"`n"+($bodies -join "`n")) -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701' -PassThru|Select-Object -First 1).Assembly
    $t=$asm.GetType('DeathSoundChecks'+$suffix,$true)
    $out=[Console]::Out;$sw=[IO.StringWriter]::new();[Console]::SetOut($sw)
    # A check run that throws counts as failed (-2): the mutant crashed the checks.
    try{$n=[int]$t.GetMethod('Run').Invoke($null,$null)}catch{$n=-2;$sw.WriteLine('  threw: '+$_.Exception.GetBaseException().Message)}finally{[Console]::SetOut($out)}
    [pscustomobject]@{failed=$n;text=$sw.ToString()}
}
$original=Get-Content -LiteralPath $rules -Raw
$base=Invoke-Checks $original 'orig'
Write-Host ($base.text.TrimEnd())
Write-Host ('DeathSoundChecks: {0}' -f $(if($base.failed){"$($base.failed) FAILED"}else{'PASS'}))
if($base.failed){throw "$($base.failed) managed check(s) failed"}
if($NoMutants){'ALL PASS (mutants not run)';return}
$mutants=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'checks\DeathSoundMutants.json') -Raw|ConvertFrom-Json
$killed=0;$survivors=@();$i=0
foreach($m in $mutants){
    $i++
    $count=([regex]::Matches($original,[regex]::Escape($m.find))).Count
    if($count -ne 1){throw "Mutant $($m.id) applies $count times (must be exactly 1)"}
    $text=$original.Replace($m.find,$m.replace)
    # A mutant that does not compile is a broken mutant, not a kill: the run stops.
    try{$r=Invoke-Checks $text ('m'+$i)}catch{throw "Mutant $($m.id) does not compile: $($_.Exception.Message)"}
    if($r.failed -ne 0){$killed++;Write-Host ("  killed   {0} ({1})" -f $m.id,$(if($r.failed -lt 0){'the checks threw: '+(($r.text -split "`n"|Where-Object{$_ -match 'threw'}) -join ' ').Trim()}else{"$($r.failed) check(s) failed"}))}
    else{$survivors+=$m.id;Write-Host ("  SURVIVED {0}" -f $m.id)}
}
Write-Host ('Mutants: killed {0}/{1}' -f $killed,$mutants.Count)
if($survivors.Count){throw "Surviving mutants: $($survivors -join ', ')"}
'ALL PASS'
