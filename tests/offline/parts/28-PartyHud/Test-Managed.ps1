# Managed checks of CoopPartyHud (unit U16). pwsh 7. No game, no game assemblies. Pattern of alpha2-transition-gate.
# 1. Compiles source\CoopPartyHudRules.cs with checks\CoopPartyHudChecks.cs and runs every check (layout fit of names of
#    1..32 characters incl. wide characters, floor 0.65, widening, the stats-drop last resort, HP text "current / max" incl.
#    0/max and over-max clamps, stat colour mapping, plain name to ui.Text (no double escape), token absent -> stats hidden,
#    the per-panel stats decision, the send gate, the receive gate, the relayout-on-metrics rule, CPHUD1 codec round trip
#    and malformed-line rejection, slot <-> net id, fault gate).
# 2. Mutation check: compiles each mutant of the rules below (one exact text replacement, applied exactly once; types renamed
#    per mutant so they can share this process) with the same checks; every mutant must fail at least one check.
# Prints "RESULT: PASS n/n; mutants killed m/m" (exit 0) or "RESULT: FAIL ..." (exit 1). Writes nothing.
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){'RESULT: FAIL Test-Managed.ps1 must run under pwsh 7';exit 1}
$rules=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'source\CoopPartyHudRules.cs'))
$checks=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'checks\CoopPartyHudChecks.cs'))
$mutants=@(
    @{id='H1-hp-percent';find='public static string HpText(int life,int maxLife)=>I(SafeLife(life,maxLife))+" / "+I(SafeMax(maxLife));';replace='public static string HpText(int life,int maxLife)=>I(Percent(life,maxLife))+"%";'},
    @{id='H2-no-over-max-clamp';find='return life<0?0:life>m?m:life;';replace='return life<0?0:life;'},
    @{id='H3-no-negative-clamp';find='return life<0?0:life>m?m:life;';replace='return life>m?m:life;'},
    @{id='H4-max-not-clamped';find='public static int SafeMax(int maxLife)=>maxLife<0?0:maxLife;';replace='public static int SafeMax(int maxLife)=>maxLife;'},
    @{id='H5-fill-threshold';find='public static int FillColor(int percent)=>percent<=25?0xC94040';replace='public static int FillColor(int percent)=>percent<=30?0xC94040'},
    @{id='N1-name-trimmed-9';find='return s.Length==0?"Guest":s;';replace='return s.Length==0?"Guest":s.Length<=9?s:s.Substring(0,8)+"…";'},
    @{id='N2-control-kept';find='sb.Append(char.IsControl(c)?'' '':c);';replace='sb.Append(c);'},
    @{id='N3-uitext-double-escape';find='public static string UiText(string name)=>name;';replace='public static string UiText(string name)=>name==null?null:name.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;");'},
    @{id='C1-stat-colours-swapped';find='index==0?BrutalityFallback:index==1?TacticFallback:SurvivalFallback';replace='index==0?TacticFallback:index==1?BrutalityFallback:SurvivalFallback'},
    @{id='C2-game-colour-ignored';find='if(!gameKnown)return StatFallback(index);';replace='return StatFallback(index);'},
    @{id='C3-name-colour-ignores-lobby';find='lobbyKnown&&paletteIndex>=0&&paletteIndex<paletteCount&&(rgb&0xFFFFFF)!=0?rgb&0xFFFFFF:NameGold;';replace='NameGold;'},
    @{id='C4-tier-id';find='{"Brutality","Tactic","Survival"}';replace='{"Brutality","Tactics","Survival"}'},
    @{id='W1-stats-without-token';find='=>partEnabled&&capable&&known;';replace='=>partEnabled&&known;'},
    @{id='W2-capability-forever';find='nowMs-lastSeenMs<=CapabilityTtlMs';replace='true'},
    @{id='W3-loose-field-count';find='if(p.Length!=6||p[1]!="S")return false;';replace='if(p.Length<6||p[1]!="S")return false;'},
    @{id='W4-leading-zero';find='if(s.Length>1&&s[0]==''0'')return false;';replace=''},
    @{id='W5-sender-zero';find='if(!Number(p[2],1,MaxSenderId,out var sender))return false;';replace='if(!Number(p[2],0,MaxSenderId,out var sender))return false;'},
    @{id='W6-tag-prefix-only';find='!line.StartsWith(Tag,StringComparison.Ordinal))return false;';replace='!line.StartsWith("CPHUD",StringComparison.Ordinal))return false;'},
    @{id='W7-encode-unclamped';find='+"|"+I(ClampTier(s.Brutality))+';replace='+"|"+I(s.Brutality)+'},
    @{id='W8-no-heartbeat';find='Due(lastSentMs,nowMs,changed?MinSendMs:HeartbeatMs)';replace='Due(lastSentMs,nowMs,changed?MinSendMs:long.MaxValue)'},
    @{id='W9-no-rate-limit';find='Due(lastSentMs,nowMs,changed?MinSendMs:HeartbeatMs)';replace='Due(lastSentMs,nowMs,changed?0:HeartbeatMs)'},
    @{id='W10-tier-range';find='if(!Number(p[3],0,MaxTier,out var b)';replace='if(!Number(p[3],-1,MaxTier+1,out var b)'},
    @{id='L1-widen-before-shrink';find='if(i==scales.Length-1)';replace='if(i==0)'},
    @{id='L2-no-max-width';find='f.Width=Math.Min(MaxWidth,need);';replace='f.Width=need;'},
    @{id='L3-stat-order';find='return index==0?x0:index==1?x1:x2;';replace='return index==0?x2:index==1?x1:x0;'},
    @{id='L4-hp-not-centred';find='BarX+Math.Max(0,(BarWidth(panelWidth)-Math.Max(0,textWidth))/2.0)';replace='BarX'},
    @{id='L5-panel-smaller-than-base';find='BaseWidth=300,';replace='BaseWidth=290,'},
    @{id='L6-no-shrink';find='NameScaleFloor=0.65,';replace='NameScaleFloor=0.8,'},
    @{id='L7-stats-room-ignored';find='-(statsWidth>0?statsWidth+NameGap:0)';replace=''},
    @{id='L8-no-stats-drop';find='if(need>MaxWidth&&statsWidth>0){f.StatsDropped=true;';replace='if(need>MaxWidth&&statsWidth<0){f.StatsDropped=true;'},
    @{id='L9-drop-whenever-widened';find='if(need>MaxWidth&&statsWidth>0){';replace='if(need>BaseWidth&&statsWidth>0){'},
    @{id='L10-drop-keeps-max-width';find='statsWidth=0;need=WidthFor(w,0);}';replace='statsWidth=0;need=MaxWidth;}'},
    @{id='L11-visible-ignores-drop';find='=>statsShown&&!statsDropped;';replace='=>statsShown;'},
    @{id='L12-floor-far-below';find='NameScaleFloor=0.65,';replace='NameScaleFloor=0.55,'},
    @{id='M1-metrics-never-change';find='if(double.IsNaN(a)||double.IsNaN(b)||Math.Abs(a-b)>1e-6)return true;';replace=''},
    @{id='M2-metrics-missing-unchanged';find='if(laid==null||now==null||laid.Length!=now.Length)return true;';replace='if(laid==null||now==null||laid.Length!=now.Length)return false;'},
    @{id='S2-slot-stats-without-capability';find='=>remoteId>0&&ShowStats(true,peerKnown&&Capable(peerSeenMs,nowMs),peerKnown);';replace='=>remoteId>0&&peerKnown;'},
    @{id='S3-slot-stats-without-remote';find='=>remoteId>0&&ShowStats(true,';replace='=>ShowStats(true,'},
    @{id='W11-send-without-remote';find='=>!sendOff&&hasRemote&&ownId>0&&ShouldSend(';replace='=>!sendOff&&ownId>0&&ShouldSend('},
    @{id='W12-send-while-off';find='=>!sendOff&&hasRemote&&ownId>0&&ShouldSend(';replace='=>hasRemote&&ownId>0&&ShouldSend('},
    @{id='W13-host-trusts-payload-sender';find='transportSender.Value==payloadSender&&';replace=''},
    @{id='W14-host-accepts-incomplete';find='&&senderCompleted';replace=''},
    @{id='W15-client-accepts-own-line';find=':ownId>0&&payloadSender!=ownId;';replace=':ownId>0;'},
    @{id='S1-slot-off-by-one';find='if(id>=localId)id=slot+2;';replace='if(id>localId)id=slot+2;'},
    @{id='G1-gate-never-trips';find='if(++consecutive>=MaxConsecutiveFaults||total>=MaxTotalFaults)Tripped=true;';replace='++consecutive;'},
    @{id='G2-log-no-cooldown';find='(!seen||nowMs<lastMs||nowMs-lastMs>=cooldownMs)';replace='true'}
)
function Invoke-Suite([string]$Rules,[string]$Checks,[string]$Suffix){
    $r=$Rules.Replace('CoopPartyHudRules','CoopPartyHudRules'+$Suffix);$c=$Checks.Replace('CoopPartyHudRules','CoopPartyHudRules'+$Suffix).Replace('CoopPartyHudChecks','CoopPartyHudChecks'+$Suffix)
    # One compilation unit: every using directive of both files first, then both bodies.
    $usings=[Collections.Generic.List[string]]::new();$bodies=[Text.StringBuilder]::new()
    foreach($text in @($r,$c)){foreach($line in ($text -split "`r?`n")){if($line -match '^using [A-Za-z0-9_.= ]+;\s*$'){if(!$usings.Contains($line.Trim())){$usings.Add($line.Trim())}}else{[void]$bodies.AppendLine($line)}}}
    Add-Type -TypeDefinition (($usings -join "`n")+"`n"+$bodies.ToString()) -Language CSharp -IgnoreWarnings
    $total=0;$failed=('CoopPartyHudChecks'+$Suffix -as [type])::Run([ref]$total)
    [pscustomobject]@{total=$total;failed=@($failed)}
}
try{
    $base=Invoke-Suite $rules $checks ''
    if($base.total -lt 900){"RESULT: FAIL only $($base.total) checks ran";exit 1}
    if($base.failed.Count){"RESULT: FAIL $($base.total-$base.failed.Count)/$($base.total) failed: "+(@($base.failed|Select-Object -First 20) -join ', ');exit 1}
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
