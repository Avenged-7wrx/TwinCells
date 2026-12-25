[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat, [string]$WorkDir,[string]$CapturedGeneration,[switch]$Baseline,[switch]$BetaSmoke,
    [string]$ExitRaceSource, [string]$ExitCase,
    [ValidatePattern('^(C[1-4]|C3Paid|P1|P1Depart|K3|Transitions|RetainedCosts|FollowCost|RoomChanges|RushEntry|RushAbandon|RushResume|RushRestart|ChestRouting|GuestPauseTcp|GuestPauseSteam|DoorCancelTcp|DoorCancelSteam|BlockedCancel|StandingDoor|TravelCosts|Lifts)$')][string]$AuditCase)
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
if (!$Baseline -and !$BetaSmoke -and !$AuditCase -and !$ExitRaceSource) {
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
if ($ExitRaceSource) {
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($ExitRaceSource)))
}
if ($BetaSmoke) {
    # Drive the existing B9 host row through the main pump before its original disk + hero assertions.
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText(@'
using System;
using System.Diagnostics;
using System.Threading;
using dc.pr;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;

public static partial class PairNativeFixture
{
    static int exitThread;
    static void SlowPartnerExit(PairSession session)
    {
        Properties(typeof(dc.libs.Process),"paused destroyed");
        int main = Environment.CurrentManagedThreadId, writer = 0, durable = 0;
        long captures = session.Captures;
        session.Store.Checkpoint = point => {
            if (point == "before-waiting") {
                writer = Environment.CurrentManagedThreadId;
                Thread.Sleep(200);
            }
            if (point == "after-waiting") Volatile.Write(ref durable, 1);
        };
        var timer = Stopwatch.StartNew();
        LobbySession.PairReturnToTitle();
        double entry = timer.Elapsed.TotalMilliseconds, maxPump = 0;
        bool pending = titleCalls == 0 && Volatile.Read(ref durable) == 0 && nativeGame.paused;
        int frames = 0;
        while (titleCalls == 0 && timer.ElapsedMilliseconds < 10000) {
            var start = Stopwatch.GetTimestamp();
            MainThreadPump.ProcessMainThreadQueue();
            maxPump = Math.Max(maxPump, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (Volatile.Read(ref durable) == 0) frames++;
            if (titleCalls == 0) Thread.Sleep(1);
        }
        Console.WriteLine($"B43 delayMs=200 entryMs={entry:F3} maxPumpMs={maxPump:F3} elapsedMs={timer.Elapsed.TotalMilliseconds:F3} framesBeforeDurable={frames} main={main} writer={writer} title={exitThread} calls={titleCalls}");
        Check(pending && frames > 0 && entry < 150 && writer != 0 && writer != main &&
            exitThread == main && durable == 1 && titleCalls == 1 && session.Captures == captures + 1,
            "B43 main thread kept pumping until the exact host draft became durable");
        session.Store.Checkpoint = null;
    }

    static void ReloadPartnerExit(PairSession session)
    {
        var ids = session.Players;
        var guest = Player(5);
        Populated(guest,"Ossuary",13);
        session.ConfirmPeer(ids.Peer,session.CoopId,4,17,session.PendingChallenge.Value,NativeHero.Capture(ids.Peer,guest).Encode());
        session.Flush();
        string head = session.Revision;
        foreach (bool host in new[]{true,false}) {
            PairMode.Leave();
            PairMode.Request();
            var cold = PairMode.Bind(root,host ? ids : new(ids.Peer,ids.Local),true);
            cold.Reconcile(head);
            cold.BeginContinue();
            var user = PairNativeIO.TryLoad(()=>PairNativeIO.ReadSave(x=>ParseFile(x,true),Blob(cold.Content(PairStore.World))));
            var restored = user.mainGame;
            PairNativeIO.RestoreReady(restored,restored.hero);
            Check(cold.Store.Head.Manifest.Generation == 1 && restored.data.money == (host ? 761 : 500) &&
                restored.hero.cells == (host ? 22 : 55) && restored.hero.inventory.items.length == 2 &&
                ((dc.tool.InventItem)restored.hero.inventory.items.getDyn(0)).ammo == (host ? 3 : 6),
                "B43 generation 1 cold reload, wallet and inventory host=" + host);
        }
    }
}
'@))
}
foreach($name in $sources){
    $src=[IO.File]::ReadAllText((Join-Path $PSScriptRoot "fixtures/$name"))
    if ($BetaSmoke -and $name -eq 'PairNativeFixture.cs') {
        $call='LobbySession.PairReturnToTitle\(\);(?=\s+var waiting=session.Store.Waiting\(\);)'
        $assert='("host title did not wait for latest durable hero and world"\);)'
        if ([regex]::Matches($src,$call).Count -ne 1 -or [regex]::Matches($src,$assert).Count -ne 1) {
            throw 'B9 host exit fixture changed'
        }
        $src=$src -creplace $call,'SlowPartnerExit(session);' -creplace $assert,'$1 ReloadPartnerExit(session);'
        $src=$src.Replace('SmokeExit(){titleCalls++;','SmokeExit(){exitThread=Environment.CurrentManagedThreadId;titleCalls++;')
    }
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
    if ($ExitCase -like 'quit-*') { $fixture.GetType('PairNativeFixture')::ExitQuit($private,$ExitCase); throw 'The process did not exit' }
    if ($ExitRaceSource) { $fixture.GetType('PairNativeFixture')::ExitRaces($private,$ExitCase); exit 0 }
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
    # The rows call the patched native proxies often enough for a tier-1 recompile. Under CPU load that drops the
    # detours in the middle of a row. Without a recompile every row keeps its stand-ins.
    $threshold=$env:DOTNET_TC_CallCountThreshold; $env:DOTNET_TC_CallCountThreshold='7FFFFFFF'
    & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -HlbootDat $HlbootDat -WorkDir (Join-Path $private 'beta-smoke') -BetaSmoke
    $env:DOTNET_TC_CallCountThreshold=$threshold
    if ($LASTEXITCODE) {throw 'Beta smoke regressions failed'}
    $cases=@('C1','C2','C3','C3Paid','C4','P1','P1Depart','K3','Transitions','RetainedCosts','FollowCost','RoomChanges','RushEntry','RushAbandon','RushResume','RushRestart','ChestRouting','GuestPauseTcp','GuestPauseSteam','DoorCancelTcp','DoorCancelSteam','BlockedCancel','StandingDoor','TravelCosts','Lifts')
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
