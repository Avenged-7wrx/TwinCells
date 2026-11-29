# M1 B2b (TwinCells G9 suite rules.LobbyRefresh): derived from Alpha2 verification files
# (CF85F784...; the U12 driver of Alpha2's G9 CoopOpt row). Kept unchanged: :14, the functions Merge, Quiet and
# Apply-Mutants (:50-69), the reference list (:70), :71-82 of section A (LobbyRefreshRules + checks\LobbyRefreshChecks.cs,
# then every mutant of checks\LobbyRefreshMutants.json, each one exact textual change that must make the checks fail),
# :149. Changed: :13 (only -NoMutants is left), :15 (the script name in the message), :33-37 (the source table keeps the three
# LobbyRefresh files, at their staged paths), :83-84 (without the $result.lobby bookkeeping and Save of the result.json),
# :145 (the catch keeps only the failure note) and :148 (the message names LobbyRefresh). Removed: section B
# (OptHostT3Proxy + OptT3ProxyChecks and their mutants: deleted with OptHostT3Proxy.cs in M1, G8 and G-PATCH replace
# them), section C (loaded proxies, same reason), the audit host inputs and pins (:16-32, :88-90), the alpha2-opt build
# lookup (:38-43) and the result folder (:44-49, :85, :146-147). The rules file is staged at source\LobbyRefreshRules.cs
# (in Alpha2 it was the external alpha2-lobby\source\LobbyRefreshRules.cs, pinned to the CoopLobby row); it belongs to
# part 10.
# Prints "LobbyRefreshChecks_orig: <n> checks, 0 failed", "LobbyRefreshChecks: PASS", one "killed" line per mutant,
# "Mutants (lobby): killed <m>/<m>" and "ALL PASS"; throws otherwise.
param([switch]$NoMutants)
$ErrorActionPreference='Stop'
if($PSVersionTable.PSVersion.Major -lt 7){throw 'Test-LobbyRefresh.ps1 must run under pwsh 7'}
$src=[ordered]@{lobbyRules=(Join-Path $PSScriptRoot 'source\LobbyRefreshRules.cs');lobbyChecks=(Join-Path $PSScriptRoot 'checks\LobbyRefreshChecks.cs');lobbyMutants=(Join-Path $PSScriptRoot 'checks\LobbyRefreshMutants.json')}
# One compilation unit from several files: their using directives first, then their bodies.
function Merge([string[]]$Texts){
    $usings=[Collections.Generic.List[string]]::new();$bodies=@()
    foreach($text in $Texts){$lines=$text -split "`r?`n";$k=0;while($k -lt $lines.Count -and ($lines[$k] -match '^\s*using\s' -or $lines[$k].Trim() -eq '')){if($lines[$k].Trim() -ne '' -and !$usings.Contains($lines[$k].Trim())){$usings.Add($lines[$k].Trim())};$k++};$bodies+=($lines[$k..($lines.Count-1)] -join "`n")}
    ($usings -join "`n")+"`n"+($bodies -join "`n")
}
function Quiet([scriptblock]$Body){$o=[Console]::Out;$sw=[IO.StringWriter]::new();[Console]::SetOut($sw);try{$n=& $Body}catch{$n=-2;$sw.WriteLine('  threw: '+$_.Exception.GetBaseException().Message)}finally{[Console]::SetOut($o)};[pscustomobject]@{failed=[int]$n;text=$sw.ToString()}}
function Apply-Mutants([string]$Original,[string]$JsonPath,[scriptblock]$Invoke,[string]$Label){
    $mutants=Get-Content -LiteralPath $JsonPath -Raw|ConvertFrom-Json;$killed=0;$survivors=@();$rows=@();$i=0
    foreach($m in $mutants){
        $i++;$count=([regex]::Matches($Original,[regex]::Escape($m.find))).Count
        if($count -ne 1){throw "$Label mutant $($m.id) applies $count times (must be exactly 1)"}
        try{$r=& $Invoke ($Original.Replace($m.find,$m.replace)) ('m'+$i)}catch{throw "$Label mutant $($m.id) does not compile: $($_.Exception.Message)"}
        $k=$r.failed -ne 0;if($k){$killed++}else{$survivors+=$m.id}
        $rows+=[ordered]@{id=$m.id;killed=$k;failed=$r.failed}
        Write-Host ("  {0} {1} ({2})" -f $(if($k){'killed  '}else{'SURVIVED'}),$m.id,$(if($r.failed -lt 0){'the checks threw'}else{"$($r.failed) check(s) failed"}))
    }
    Write-Host ("Mutants ({0}): killed {1}/{2}" -f $Label,$killed,$mutants.Count)
    [pscustomobject]@{killed=$killed;total=$mutants.Count;survivors=$survivors;rows=$rows}
}
$refs=@((Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName)
$failures=@()
try{
    # ---- A. LobbyRefreshRules ----
    $lobbyRules=Get-Content -LiteralPath $src.lobbyRules -Raw;$lobbyChecks=Get-Content -LiteralPath $src.lobbyChecks -Raw
    $invokeLobby={param([string]$RulesText,[string]$Tag)
        $s='_'+$Tag
        $text=Merge @(($RulesText -replace '\bLobbyRefreshRules\b',('LobbyRefreshRules'+$s)),($lobbyChecks -replace '\bLobbyRefreshRules\b',('LobbyRefreshRules'+$s) -replace '\bLobbyRefreshChecks\b',('LobbyRefreshChecks'+$s)))
        $asm=(Add-Type -TypeDefinition $text -ReferencedAssemblies $refs -CompilerOptions '/nowarn:1701' -PassThru|Select-Object -First 1).Assembly
        $t=$asm.GetType('LobbyRefreshChecks'+$s,$true)
        Quiet {[int]$t.GetMethod('Run').Invoke($null,$null)}
    }
    $a=& $invokeLobby $lobbyRules 'orig';Write-Host ($a.text.TrimEnd());Write-Host ('LobbyRefreshChecks: {0}' -f $(if($a.failed){"$($a.failed) FAILED"}else{'PASS'}))
    if($a.failed){$failures+='LobbyRefreshChecks'}
    if(!$NoMutants){$mu=Apply-Mutants $lobbyRules $src.lobbyMutants $invokeLobby 'lobby';if($mu.survivors.Count){$failures+="lobby mutants survived: $($mu.survivors -join ',')"}}
}catch{$failures+=('error: '+$_.Exception.Message)}
if($failures.Count){throw ("LobbyRefresh managed checks failed: "+($failures -join '; '))}
'ALL PASS'
