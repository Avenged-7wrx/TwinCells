param([Parameter(Mandatory)][string]$ModDir,[Parameter(Mandatory)][string]$RefDir)
# Twin Cells M1 B4b (gate G9, kind worker; tests-matrix.md 1.2 row 18): derived from the Alpha2 steam-invites
# Test-HostInvites.ps1 (1C980185..., Alpha2 verification files).
# Changes, and only these: no game root (the audit host copy), no base-release and candidate-manifest pins: the subject is
# the build's mod folder -ModDir (TwinCells.dll and TwinCells.SteamWorker.dll, which HostInviteChecks.cs loads next to each
# other) and the DCCM host DLLs are -RefDir (also passed where the original passed the game root; the checks only probe its
# coremod/cache, which does not exist there); the work folder is the staged suite folder; the per-mode JSON goes to files
# and stdout gets one fixed line per mode and a verdict (G9 pins them). Modes fixed and disabled run as in the original.
# Its HostInviteChecks.cs is the steam-invites line's final version F96BA643 (the experiment folder, the one its review
# saw pass: fixed 33, disabled 32 checks), not the earlier build-source copy 1ADB9214 that the Alpha2 map names, whose one
# run failed before any check (its Main binds Newtonsoft.Json before the resolver exists; F96BA643 moves that call into
# RunAndReport and adds the four InviteErrorTranspiler fail-closed checks).
# Mode baseline is not run: its subject was the shipped Alpha1 worker CoopSteamInviteWorker 78B8FC41 (death-dpad-1.1.2),
# which pins the base release 378BE6B0 in Bind and carries the old assembly identity, so it cannot bind TwinCells.dll or
# the checks compiled against TwinCells.SteamWorker.dll; its repair rows were the Alpha1-to-Alpha2 evidence, not M1's.
$ErrorActionPreference='Stop'
$ModDir=[IO.Path]::GetFullPath($ModDir);$hostDir=[IO.Path]::GetFullPath($RefDir)
$worker=Join-Path $ModDir 'TwinCells.SteamWorker.dll';$base=Join-Path $ModDir 'TwinCells.dll'
$target=Join-Path $PSScriptRoot 'work-host';New-Item -ItemType Directory -Path $target|Out-Null
Add-Type -Path (Join-Path $hostDir 'Mono.Cecil.dll')
$refs=@((Get-ChildItem -LiteralPath $hostDir -Filter '*.dll'|Where-Object Name -ne 'Steamworks.NET.dll').FullName)+@((Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName)
Add-Type -Path (Join-Path $PSScriptRoot 'OfflineFixtureBuilder.cs') -ReferencedAssemblies $refs
$fake=Join-Path $target 'Steamworks.NET.dll';[SteamInviteOfflineFixtureBuilder]::Build((Join-Path $hostDir 'Steamworks.NET.dll'),$fake)
$library=Join-Path $target 'Runner.Library.dll';Add-Type -Path (Join-Path $PSScriptRoot 'HostInviteChecks.cs') -ReferencedAssemblies ($refs+@($fake,$worker)) -OutputAssembly $library -CompilerOptions '/nowarn:1701'
$a=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($library)
try{$a.MainModule.Kind=[Mono.Cecil.ModuleKind]::Console;$a.MainModule.EntryPoint=$a.MainModule.Types|Where-Object Name -eq 'HostInviteChecks'|ForEach-Object Methods|Where-Object Name -eq 'Main';$runner=Join-Path $target 'Runner.dll';$a.Write($runner)}finally{$a.Dispose()}
@{runtimeOptions=@{tfm='net10.0';framework=@{name='Microsoft.NETCore.App';version='10.0.0'};rollForward='Major'}}|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $target 'Runner.runtimeconfig.json')
$dotnet=Join-Path ${env:ProgramW6432} 'dotnet/dotnet.exe';$rows=@()
foreach($mode in @('fixed','disabled')){
 $text=& $dotnet exec $runner $fake $hostDir $hostDir $worker $mode|Out-String;$code=$LASTEXITCODE
 $text|Set-Content -LiteralPath (Join-Path $target ($mode+'-raw.json'));$parsed=$text|ConvertFrom-Json
 $rows+=@{mode=$mode;exit=$code;workerSha256=(Get-FileHash -LiteralPath $worker).Hash;result=$parsed}
}
$report=@{result=if(@($rows|Where-Object {$_.exit -ne 0 -or $_.result.result -ne 'PASS'}).Count){'FAIL'}else{'PASS'};modDir=$ModDir;rows=$rows;baseSha256=(Get-FileHash -LiteralPath $base).Hash;workerSha256=(Get-FileHash -LiteralPath $worker).Hash;fakeSteamSha256=(Get-FileHash -LiteralPath $fake).Hash;sources=@('HostInviteChecks.cs','OfflineFixtureBuilder.cs','Test-HostInvites.ps1'|ForEach-Object {@{name=$_;sha256=(Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $_)).Hash}});gameLaunched=$false;steamApiInitialized=$false;accountCalls=$false;deployed=$false;nativeCardOrPeerJoinVerified=$false}
$report|ConvertTo-Json -Depth 12|Set-Content -LiteralPath (Join-Path $target 'result.json')
$total=0;foreach($r in $rows){$total+=[int]$r.result.checks;Write-Output ('Test-HostInvites {0}: result={1} checks={2} failures={3} exit={4}' -f $r.mode,$r.result.result,$r.result.checks,$r.result.failures,$r.exit);foreach($x in @($r.result.rows|Where-Object {-not $_.pass})){Write-Output ('  FAIL '+$x.name)}}
Write-Output ('Test-HostInvites: {0} modes={1} checks={2}' -f $report.result,$rows.Count,$total)
if($report.result -ne 'PASS'){exit 1}
