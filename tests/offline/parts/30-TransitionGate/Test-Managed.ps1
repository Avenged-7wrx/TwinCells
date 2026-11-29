# Managed checks of CoopTransitionGate (unit U10). pwsh 7. No game, no game assemblies.
# 1. Compiles source\CoopTransitionGateRules.cs with source\CoopTransitionGateChecks.cs and runs every check.
# 2. Mutation check: compiles each mutant of the rules below (one exact text replacement, applied exactly once; types renamed
#    per mutant so they can share this process) with the same checks; every mutant must fail at least one check.
# Prints "RESULT: PASS n/n; mutants killed m/m" (exit 0) or "RESULT: FAIL ..." (exit 1). Writes nothing.
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){'RESULT: FAIL Test-Managed.ps1 must run under pwsh 7';exit 1}
$src=Join-Path $PSScriptRoot 'source'
$rules=[IO.File]::ReadAllText((Join-Path $src 'CoopTransitionGateRules.cs'))
$checks=[IO.File]::ReadAllText((Join-Path $src 'CoopTransitionGateChecks.cs'))
$mutants=@(
    @{id='G1-done-holds';find='if(i.PartnerDone){reason="partner-done";return Verdict.Release;}';replace='if(i.PartnerDone){reason="partner-done";return Verdict.Hold;}'},
    @{id='G2-closing-held';find='if(!i.WantOpen){reason="closing";return Verdict.Pass;}';replace='if(!i.WantOpen){reason="closing";return Verdict.Hold;}'},
    @{id='G3-latch-ignored';find='if(i.Released){reason="released";return Verdict.Pass;}';replace='if(i.Released&&string.Empty.Length>0){reason="released";return Verdict.Pass;}'},
    @{id='G4-old-peer-soft-lock';find='if(!i.PartnerCapable){reason="partner-without-gate";return Verdict.Release;}';replace='if(!i.PartnerCapable){reason="partner-without-gate";return Verdict.Hold;}'},
    @{id='G5-downed-ignored';find='if(i.PartnerDowned){reason="partner-downed";return Verdict.Release;}';replace='if(i.PartnerDowned&&string.Empty.Length>0){reason="partner-downed";return Verdict.Release;}'},
    @{id='G6-no-branch-wildcard';find='(a.Branch==b.Branch||a.Branch=="-"||b.Branch=="-")';replace='(a.Branch==b.Branch)'},
    @{id='G7-left-not-latched';find='if(Latched)return true;';replace='if(Latched&&string.Empty.Length>0)return true;'},
    @{id='G8-left-no-delay';find='if(nowMs-since>=LeftLevelMs)Latched=true;';replace='Latched=true;'},
    @{id='G9-capability-forever';find='nowMs-lastSeenMs<=CapabilityTtlMs';replace='true'},
    @{id='G10-loose-field-count';find='if(p.Length!=8||p[1]!="D"||p[7]!="1"||';replace='if(p.Length<8||p[1]!="D"||'},
    @{id='G11-branch-always-main';find='return !subLevel&&!secret?"0":"-";';replace='return "0";'},
    @{id='G12-solo-released';find='if(!i.Session){reason="solo";return Verdict.Pass;}';replace='if(!i.Session){reason="solo";return Verdict.Release;}'},
    @{id='G13-disconnect-holds';find='if(!i.Connected){reason="partner-disconnected";return Verdict.Release;}';replace='if(!i.Connected){reason="partner-disconnected";return Verdict.Hold;}'},
    @{id='G14-gate-never-trips';find='if(++consecutive>=MaxConsecutiveFaults||total>=MaxTotalFaults)Tripped=true;';replace='++consecutive;'},
    # Cell jitter (native run a2-U9-presence-U10-gate-3: Guillain cy 27 vs 28): the key match must tolerate it, and only it.
    @{id='G15-exact-cell';find='SameCell(a.Cx,a.Cy,b.Cx,b.Cy)&&';replace='a.Cx==b.Cx&&a.Cy==b.Cy&&'},
    @{id='G16-tolerance-too-wide';find='public const int CellTolerance=2;';replace='public const int CellTolerance=3;'},
    @{id='G17-tolerance-x-only';find='&&Math.Abs((long)ay-by)<=CellTolerance';replace=''},
    @{id='G18-cell-overflow';find='Math.Abs((long)ax-bx)';replace='Math.Abs(ax-bx)'}
)
function Invoke-Suite([string]$Rules,[string]$Checks,[string]$Suffix){
    $r=$Rules.Replace('CoopTransitionGateRules','CoopTransitionGateRules'+$Suffix);$c=$Checks.Replace('CoopTransitionGateRules','CoopTransitionGateRules'+$Suffix).Replace('CoopTransitionGateChecks','CoopTransitionGateChecks'+$Suffix)
    # One compilation unit: every using directive of both files first, then both bodies.
    $usings=[Collections.Generic.List[string]]::new();$bodies=[Text.StringBuilder]::new()
    foreach($text in @($r,$c)){foreach($line in ($text -split "`r?`n")){if($line -match '^using [A-Za-z0-9_.= ]+;\s*$'){if(!$usings.Contains($line.Trim())){$usings.Add($line.Trim())}}else{[void]$bodies.AppendLine($line)}}}
    Add-Type -TypeDefinition (($usings -join "`n")+"`n"+$bodies.ToString()) -Language CSharp
    $total=0;$failed=('CoopTransitionGateChecks'+$Suffix -as [type])::Run([ref]$total)
    [pscustomobject]@{total=$total;failed=@($failed)}
}
try{
    $base=Invoke-Suite $rules $checks ''
    if($base.total -lt 91){"RESULT: FAIL only $($base.total) checks ran";exit 1}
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
