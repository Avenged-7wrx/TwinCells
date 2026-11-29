# Managed checks of CoopBranchVisibilityFix (unit U9). pwsh 7. No game, no game assemblies.
# 1. Compiles source\CoopBranchVisibilityRules.cs with source\CoopBranchVisibilityChecks.cs and runs every check.
# 2. Mutation check: compiles each mutant of the rules below (one exact text replacement, applied exactly once; types renamed
#    per mutant so they can share this process) with the same checks; every mutant must fail at least one check.
# Prints "RESULT: PASS n/n; mutants killed m/m" (exit 0) or "RESULT: FAIL ..." (exit 1). Writes nothing.
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){'RESULT: FAIL Test-Managed.ps1 must run under pwsh 7';exit 1}
$src=Join-Path $PSScriptRoot 'source'
$rules=[IO.File]::ReadAllText((Join-Path $src 'CoopBranchVisibilityRules.cs'))
$checks=[IO.File]::ReadAllText((Join-Path $src 'CoopBranchVisibilityChecks.cs'))
$mutants=@(
    @{id='M1-same-is-different';find='if(r==l)return Relation.Same;';replace='if(r==l)return Relation.Different;'},
    @{id='M2-main-vs-branch-unknown';find='if(r==0||l==0)return Relation.Different;';replace='if(r==0||l==0)return Relation.Unknown;'},
    @{id='M3-no-hysteresis';find='if(now-t.DifferentSince>=holdTicks)t.Hidden=true;';replace='t.Hidden=true;'},
    @{id='M4-never-shown-again';find='else{t.DifferentSince=0;t.Hidden=false;}';replace='else{t.DifferentSince=0;}'},
    @{id='M5-untagged-token';find='return StableTag|(int)(hash&HashMask);';replace='return (int)(hash&0x7FFFFFFF);'},
    @{id='M6-secret-key-has-seed';find='if(secretOnly)return "SECRET|"+id+"|"+size;';replace='if(secretOnly)return "SECRET|"+id+"|"+size+"|"+seed.ToString(CultureInfo.InvariantCulture);'},
    @{id='M7-corpse-ignores-hide';find='=>levelEquals&&!hidden;';replace='=>levelEquals;'},
    @{id='M8-head-ignores-ghost';find='=>ghostVisible&&(!normalVisible||!addVisible);';replace='=>(!normalVisible||!addVisible);'},
    @{id='M9-incomplete-cached';find='=>secretOnly||!hasZChild||zLinkCount>0;';replace='=>true;'},
    @{id='M10-no-level-check';find='if(!string.Equals(remoteRoomLevel.Trim(),level,StringComparison.Ordinal)||';replace='if(false&&!string.Equals(remoteRoomLevel.Trim(),level,StringComparison.Ordinal)||'},
    @{id='M11-legacy-pairs-hidden';find='        return Relation.Unknown;               // a base index token';replace='        return Relation.Different;               // a base index token'},
    @{id='M12-gate-never-trips';find='if(++consecutive>=MaxConsecutiveFaults||total>=MaxTotalFaults)Tripped=true;';replace='++consecutive;'}
)
function Invoke-Suite([string]$Rules,[string]$Checks,[string]$Suffix){
    $r=$Rules.Replace('CoopBranchVisibilityRules','CoopBranchVisibilityRules'+$Suffix);$c=$Checks.Replace('CoopBranchVisibilityRules','CoopBranchVisibilityRules'+$Suffix).Replace('CoopBranchVisibilityChecks','CoopBranchVisibilityChecks'+$Suffix)
    # One compilation unit: every using directive of both files first, then both bodies.
    $usings=[Collections.Generic.List[string]]::new();$bodies=[Text.StringBuilder]::new()
    foreach($text in @($r,$c)){foreach($line in ($text -split "`r?`n")){if($line -match '^using [A-Za-z0-9_.= ]+;\s*$'){if(!$usings.Contains($line.Trim())){$usings.Add($line.Trim())}}else{[void]$bodies.AppendLine($line)}}}
    Add-Type -TypeDefinition (($usings -join "`n")+"`n"+$bodies.ToString()) -Language CSharp
    $total=0;$failed=('CoopBranchVisibilityChecks'+$Suffix -as [type])::Run([ref]$total)
    [pscustomobject]@{total=$total;failed=@($failed)}
}
try{
    $base=Invoke-Suite $rules $checks ''
    if($base.total -lt 75){"RESULT: FAIL only $($base.total) checks ran";exit 1}
    if($base.failed.Count){"RESULT: FAIL $($base.total-$base.failed.Count)/$($base.total) failed: "+($base.failed -join ', ');exit 1}
    $killed=0;$survivors=@();$n=0
    foreach($m in $mutants){
        $n++;$at=$rules.IndexOf($m.find,[StringComparison]::Ordinal)
        if($at -lt 0 -or $rules.IndexOf($m.find,$at+1,[StringComparison]::Ordinal) -ge 0){"RESULT: FAIL mutant $($m.id) site not found exactly once";exit 1}
        $mutated=$rules.Substring(0,$at)+$m.replace+$rules.Substring($at+$m.find.Length)
        $r=Invoke-Suite $mutated $checks ('M'+$n)
        if($r.failed.Count -gt 0){$killed++;$by=@($r.failed|Select-Object -First 3) -join ', ';Write-Host ("  mutant {0}: killed by {1}" -f $m.id,$by)}else{$survivors+=$m.id}
    }
    if($survivors.Count){"RESULT: FAIL mutants survived: "+($survivors -join ', ');exit 1}
    "RESULT: PASS $($base.total)/$($base.total); mutants killed $killed/$($mutants.Count)";exit 0
}catch{"RESULT: FAIL exception: "+$_.Exception.Message;exit 1}
