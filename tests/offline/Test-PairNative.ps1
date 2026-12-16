[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat, [string]$WorkDir,[string]$CapturedGeneration,[switch]$Baseline,[switch]$BetaSmoke,
    [ValidatePattern('^(C[1-4]|C3Paid|P1|P1Depart|K3|Transitions|RetainedCosts|FollowCost|RoomChanges|RushEntry|RushAbandon|RushResume|RushRestart|ChestRouting|GuestPauseTcp|GuestPauseSteam|DoorCancelTcp|DoorCancelSteam|BlockedCancel|StandingDoor|TravelCosts)$')][string]$AuditCase)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$config=Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json
if (!$RefDir){$RefDir=$config.RefDir}
if (!$HlbootDat){$HlbootDat=Join-Path (Split-Path $config.SteamApi64 -Parent) 'hlboot.dat'}
if (!$WorkDir){$WorkDir=[IO.Directory]::CreateTempSubdirectory('pair-proof-').FullName}
$private=(New-Item -ItemType Directory -Force $WorkDir).FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $private 'dccm/coremod'
$refs=foreach($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy'){
    $p=[IO.Path]::GetFullPath((Join-Path $RefDir "$name.dll"))
    $null=[Reflection.Assembly]::LoadFrom($p)
    $p
}
$dll=(Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
$null=[Reflection.Assembly]::LoadFrom($dll)
if (!$Baseline -and !$BetaSmoke -and !$AuditCase) {
    $null=[Reflection.Assembly]::LoadFrom((Join-Path $RefDir 'Mono.Cecil.dll'))
    $image=[Mono.Cecil.ModuleDefinition]::ReadModule($dll)
    $pin=[Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $RefDir 'GameProxy.dll'))
    try {
        $constructors=[Collections.Generic.HashSet[string]]::new()
        foreach ($type in $image.GetTypes()) {
            $core = $type.FullName -match '^TwinCells\.(Pairs|Modes\.SharedLoot)\.'
            $bridge = $type.FullName -match '^(DeadCellsMultiplayerMod\.(LobbySession|ModEntry)|NetNode)(/|$)'
            if (!$core -and !$bridge) {continue}
            foreach ($m in $type.Methods.Where({$_.HasBody})) {
                if (!$core -and $m.Name -notmatch 'Pair|SharedLoot|OnClientLaunchTransition|ForceExitToMainMenu|Hook__Save') {continue}
                foreach ($op in $m.Body.Instructions.Where({$_.OpCode.Code -eq 'Newobj' -and $_.Operand.DeclaringType.Scope.Name -eq 'GameProxy'})) {
                    $ref=$op.Operand
                    $owner=$pin.GetType($ref.DeclaringType.FullName)
                    if ($owner.BaseType.FullName -eq 'System.MulticastDelegate') { continue }
                    $ctor=$owner.Methods.Where({$_.FullName -ceq $ref.FullName})
                    if ($ctor.Count -ne 1 -or !($ctor[0].Body.Instructions.Operand -like '*::__inst_construct__(*')) {
                        throw "Uninitialized HashLink object in $($m.FullName): $ref"
                    }
                    $null=$constructors.Add($ref.FullName)
                }
            }
        }
        if ($constructors.Count -lt 9 -or !($constructors -like '*dc.pr.TitleScreen::.ctor*')) { throw 'Incomplete native constructor audit' }
        "PAIR/Shared Loot native constructor audit PASS types=$($constructors.Count)"
        $constructors | Sort-Object | ForEach-Object {"  VM-initialized $_"}
    } finally { $image.Dispose(); $pin.Dispose() }
}
$proxy=Join-Path $private 'GameProxy.dll'
& (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
# Compile with the existing friend identity so the fixture exercises the actual shipped pair methods.
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$refs=@($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $proxy + $dll
$metadata=[Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach($p in (@(Get-ChildItem (Join-Path $PSHOME 'ref') -Filter '*.dll' | ForEach-Object FullName)+$refs)){
    $metadata.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($p))
}
$trees=[Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
$sources=@('PairNativeFixture.cs','PairDropFixture.cs','PairPinnedGraph.cs','PairPinnedWriter.cs','PairShapeChecks.cs','PairProcessFixture.cs','PairSteamFixture.cs')
if (!$Baseline) {
    $sources += @(Get-ChildItem "$PSScriptRoot/fixtures/AuditIdentity*.cs" -Name)
    $sources += 'StoryDiskFixture.cs','PairStoryCrashFixture.cs'
}
foreach($name in $sources){
    $src=[IO.File]::ReadAllText((Join-Path $PSScriptRoot "fixtures/$name"))
    if ($Baseline){$src="#define BASELINE`n"+$src}
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($src))
}
$options=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compiler=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts',$trees,$metadata,$options)
$buffer=[IO.MemoryStream]::new(); $result=$compiler.Emit($buffer)
if(!$result.Success){throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine)}
$fixture=[Reflection.Assembly]::Load($buffer.ToArray())
try {
    $fixture.GetType('PairShapeChecks')::Run([IO.Path]::GetFullPath($HlbootDat))
    if ($CapturedGeneration) { $fixture.GetType("PairNativeFixture")::CapturedHeads($private,(Resolve-Path -LiteralPath $CapturedGeneration).Path); exit 0 }
    if ($BetaSmoke) { $fixture.GetType('PairNativeFixture')::SmokeRegressions($private); exit 0 }
    if($AuditCase){
        $fixture.GetType('PairNativeFixture')::RunIdentityCase($AuditCase,$private)
        exit 0
    }
    $fixture.GetType('PairNativeFixture')::Run($private)
    $fixture.GetType('PairSteamFixture')::Run()
} catch {throw $_.Exception.ToString()}

$fixturePath=Join-Path $private ("fixture-"+[guid]::NewGuid().ToString('N')+'.dll')
[IO.File]::WriteAllBytes($fixturePath,$buffer.ToArray())
$saveRoot=Join-Path $private ("process-"+[guid]::NewGuid().ToString('N'))
$processProof=$fixture.GetType('PairProcessFixture')
function Test-ProcessBoundary([string]$boundary,[int]$expectedExit) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File (Join-Path $PSScriptRoot 'fixtures/PairProcessProbe.ps1') -Dll $dll -Fixture $fixturePath -SaveRoot $saveRoot -Boundary $boundary
    if ($LASTEXITCODE -ne $expectedExit){throw "$boundary child exit $LASTEXITCODE, expected $expectedExit"}
}
$lease=$processProof::Start($saveRoot)
try { Test-ProcessBoundary 'lock' 73 } finally { $lease.Dispose() }
"PASS process second writer refused while first process owns pair.lock"
Test-ProcessBoundary 'after-reservation' 74
$processProof::CheckHead($saveRoot,1)
"PASS process termination after ticket reservation retained old generation"
Test-ProcessBoundary 'before-head' 74
$processProof::CheckHead($saveRoot,1)
"PASS process termination before HEAD move retained old generation"
Test-ProcessBoundary 'after-head' 74
$processProof::CheckHead($saveRoot,2)
"PASS process termination after HEAD move recovered new generation and released lease"
foreach($boundary in 'import-component','import-before-head'){
    Test-ProcessBoundary $boundary 74
    $processProof::CheckImportRetry($saveRoot,$boundary)
    "PASS process termination at $boundary reopened empty receiver, reimported sender's only generation and verified durable HEAD"
}
foreach($boundary in 'draft-component','before-waiting','after-waiting','waiting-committed'){
    Test-ProcessBoundary $boundary 74
    $processProof::CheckDraftCrash($saveRoot,$boundary)
    "PASS process termination at $boundary preserved exactly one recoverable generation and rejected the previous process confirmation"
}
"PAIR PROCESS FIXTURES PASS checks=10"
if (!$Baseline) {
    & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -HlbootDat $HlbootDat -WorkDir (Join-Path $private 'beta-smoke') -BetaSmoke
    if ($LASTEXITCODE) {throw 'Beta smoke regressions failed'}
    $cases=@('C1','C2','C3','C3Paid','C4','P1','P1Depart','K3','Transitions','RetainedCosts','FollowCost','RoomChanges','RushEntry','RushAbandon','RushResume','RushRestart','ChestRouting','GuestPauseTcp','GuestPauseSteam','DoorCancelTcp','DoorCancelSteam','BlockedCancel','StandingDoor','TravelCosts')
    foreach ($case in $cases) {
        & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -HlbootDat $HlbootDat -WorkDir (Join-Path $private "audit-$case") -AuditCase $case
        if ($LASTEXITCODE -ne 0) {throw "Instance identity $case failed, child exit $LASTEXITCODE"}
    }
    "INSTANCE IDENTITY REGRESSIONS PASS cases=$($cases.Count)"
    foreach($point in 'before-story-receipt','after-story-receipt','before-story-replace','after-story-replace','during-story-compaction','before-head','before-head-rename','after-head'){
        $folder=[IO.Directory]::CreateDirectory((Join-Path $private ("story-"+$point+"-"+[guid]::NewGuid().ToString('N')))).FullName
        & "$PSHOME/pwsh.exe" -NoProfile -File "$PSScriptRoot/fixtures/PairProcessProbe.ps1" -Dll $dll -Fixture $fixturePath -SaveRoot $folder -Boundary $point -Story
        if($LASTEXITCODE -eq 0){throw "Writer survived $point"}
        $fixture.GetType('PairStoryCrashFixture')::Cold($folder,$point)
        "PASS PAIR story writer killed at $point, offline profile and both publication cursors reopened"
    }
    'PAIR STORY PROCESS FIXTURES PASS kills=8 coldReopens=8'
}
exit 0
