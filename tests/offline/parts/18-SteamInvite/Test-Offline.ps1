param([Parameter(Mandatory)][string]$ModDir,[Parameter(Mandatory)][string]$RefDir)
# Twin Cells M1 B4b (gate G9, kind worker; tests-matrix.md 1.2 row 18): derived from the Alpha2 steam-invites
# Test-Offline.ps1 (0CB8F8DF..., Alpha2 verification files).
# Changes, and only these: no game root (the audit host copy) and no Build.ps1 run: the subject is the build's mod folder
# -ModDir (TwinCells.dll and TwinCells.SteamWorker.dll, which OfflineIntegrationChecks.cs loads next to each other) and the
# DCCM host DLLs are -RefDir (the pinned refs-dccm-35.13.5 folder, also passed where the original passed the game root:
# the checks only probe its coremod/cache, which does not exist there); the work folder is the staged suite folder; the
# per-mode JSON goes to files and stdout gets one fixed line per mode and a verdict (G9 pins them). The three modes, the
# fake Steamworks fixture, the runner build and the dotnet host call are the original's.
$ErrorActionPreference='Stop'
$ModDir=[IO.Path]::GetFullPath($ModDir);$hostDir=[IO.Path]::GetFullPath($RefDir)
$target=Join-Path $PSScriptRoot 'work-offline';New-Item -ItemType Directory -Path $target|Out-Null
Add-Type -Path (Join-Path $hostDir 'Mono.Cecil.dll')
$refs=@((Get-ChildItem $hostDir -Filter '*.dll'|Where-Object Name -ne 'Steamworks.NET.dll').FullName)+@((Get-ChildItem (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName)
Add-Type -Path (Join-Path $PSScriptRoot 'OfflineFixtureBuilder.cs') -ReferencedAssemblies $refs
$fake=Join-Path $target 'Steamworks.NET.dll';[SteamInviteOfflineFixtureBuilder]::Build((Join-Path $hostDir 'Steamworks.NET.dll'),$fake)
$worker=Join-Path $ModDir 'TwinCells.SteamWorker.dll';$library=Join-Path $target 'Runner.Library.dll'
Add-Type -Path (Join-Path $PSScriptRoot 'OfflineIntegrationChecks.cs') -ReferencedAssemblies ($refs+@($fake,$worker)) -OutputAssembly $library -CompilerOptions '/nowarn:1701'
$a=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($library);try{$a.MainModule.Kind=[Mono.Cecil.ModuleKind]::Console;$a.MainModule.EntryPoint=$a.MainModule.Types|Where-Object Name -eq 'SteamInviteOfflineIntegrationChecks'|ForEach-Object Methods|Where-Object Name -eq 'Main';$runner=Join-Path $target 'Runner.dll';$a.Write($runner)}finally{$a.Dispose()}
@{runtimeOptions=@{tfm='net10.0';framework=@{name='Microsoft.NETCore.App';version='10.0.0'};rollForward='Major'}}|ConvertTo-Json -Depth 4|Set-Content (Join-Path $target 'Runner.runtimeconfig.json')
$dotnet=Join-Path ${env:ProgramW6432} 'dotnet/dotnet.exe'
$rows=@();foreach($mode in @('parent','worker','retire')){$result=(& $dotnet exec $runner $fake $hostDir $hostDir $worker $mode|Out-String);$exit=$LASTEXITCODE;$result|Set-Content (Join-Path $target ($mode+'-raw.json'));$parsed=$result|ConvertFrom-Json;$rows+=@{mode=$mode;exit=$exit;result=$parsed};}
$report=@{result=if(@($rows|Where-Object {$_.exit -ne 0 -or $_.result.result -ne 'PASS'}).Count){'FAIL'}else{'PASS'};modDir=$ModDir;rows=$rows;baseSha256=(Get-FileHash (Join-Path $ModDir 'TwinCells.dll')).Hash;workerSha256=(Get-FileHash $worker).Hash;fakeSteamSha256=(Get-FileHash $fake).Hash;sourceHashes=@(Get-ChildItem -LiteralPath $PSScriptRoot -File|Where-Object Extension -in @('.cs','.ps1')|ForEach-Object {@{name=$_.Name;sha256=(Get-FileHash $_.FullName).Hash}});gameLaunched=$false;steamApiInitialized=$false;accountCalls=$false;deployed=$false}
$report|ConvertTo-Json -Depth 12|Set-Content (Join-Path $target 'result.json')
$total=0;foreach($r in $rows){$total+=[int]$r.result.checks;Write-Output ('Test-Offline {0}: result={1} checks={2} failures={3} exit={4}' -f $r.mode,$r.result.result,$r.result.checks,$r.result.failures,$r.exit);foreach($x in @($r.result.rows|Where-Object {-not $_.pass})){Write-Output ('  FAIL '+$x.name)}}
Write-Output ('Test-Offline: {0} modes={1} checks={2}' -f $report.result,$rows.Count,$total)
if($report.result -ne 'PASS'){exit 1}
