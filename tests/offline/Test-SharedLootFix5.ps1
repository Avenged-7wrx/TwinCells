[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [string]$ReviewDir,
    [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-fix5-$PID")
)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$ReviewDir) {
    $ReviewDir=Join-Path (Split-Path -Parent $repo) 'TwinCells-verification-inputs/shared-loot/review-sl4-fix4'
}
# The closure controls drive both menu endpoints and persist the cold generations in separate
# processes. Use the same floor and PAIR transfer oracles with the mode-only deferred save edge.
$work=(New-Item -ItemType Directory -Force -Path (Join-Path $WorkDir ([guid]::NewGuid().ToString('N')))).FullName
$module=Join-Path $work 'scratch/build/mod/TwinCells'
$null=New-Item -ItemType Directory -Force -Path $module
foreach ($file in 'TwinCells.dll','TwinCells.SteamWorker.dll') {
    Copy-Item -LiteralPath (Join-Path $Build "mod/TwinCells/$file") -Destination $module
}
foreach ($file in 'Review-GameOrder.ps1','ReviewControls.cs','ReviewEdges.cs','ReviewPass.cs','ReviewDoorControls.cs','ReviewFrameCost.cs','ReviewSaveExchange.cs') {
    Copy-Item -LiteralPath (Join-Path $ReviewDir $file) -Destination $work
}
# M2 BETA1 B1: m2-int8 moved the exit transition watermark from the process-wide LevelExitSync._lastAppliedExitTransitionSequence
# to the connection (NetNode.LastAppliedExitTransitionSequence). HostDeparted reads it for its evidence line only; the copy
# reads the merged field. The review inputs are otherwise unchanged.
$edges=Join-Path $work 'ReviewEdges.cs'
$oldRead='Get<long>(d,"_lastAppliedExitTransitionSequence")'
$edgesText=[IO.File]::ReadAllText($edges)
if ([regex]::Matches($edgesText,[regex]::Escape($oldRead)).Count -ne 1) {throw 'ReviewEdges.cs no longer reads the exit watermark once'}
[IO.File]::WriteAllText($edges,$edgesText.Replace($oldRead,'Get<long>(server.Net,"LastAppliedExitTransitionSequence")'))
# Adapt the review's VM stand-ins to DCCM v35 and deferred host grants. Only
# the disposable copies above change. Reward counts and on-disk equality remain asserted.
function Update-ReviewFixture([string]$name,[string]$old,[string]$new) {
    $path=Join-Path $work $name
    $source=[IO.File]::ReadAllText($path)
    if ([regex]::Matches($source,[regex]::Escape($old)).Count -ne 1){throw "Missing fixture callback in $name"}
    [IO.File]::WriteAllText($path,$source.Replace($old,$new))
}
# NET13 B54. Adapt only the two retired wire producers in the private copy.
# Keep the death, registry and intervening state in their original FIFO order.
Update-ReviewFixture ReviewControls.cs 'string prefix=$"MOBEPOCH|{ticket.Run},{ticket.Epoch},{ticket.Generation},{ticket.Floor},{ConnectionNonce()}|";' 'string prefix=IndexedPrefix;'
Update-ReviewFixture ReviewControls.cs 'string state=MobWireCodec.BuildMobStatesLine(new[]{new NetNode.MobStateSnapshot(77,8,7,1,100,100,"","Zombie",generation:23)}).TrimEnd();' 'Want(MobWireBinary.TryBuildMobStatesLine(new[]{new NetNode.MobStateSnapshot(77,8,7,1,100,100,"","Zombie",generation:23)},out var packet),"v4 state"); string state=packet.TrimEnd();'
Update-ReviewFixture ReviewEdges.cs 'NativeProjection.WriteUser((_,_)=>{},u,null);' 'PairNativeFixture.WriteModded(); NativeProjection.WriteUser((_,_)=>{},u,null);'
# GIANT also inspects the owner's native part list and the completed death bit.
Update-ReviewFixture ReviewControls.cs 'Props(typeof(Mob),"type");' 'Props(typeof(Mob),"type"); Props(typeof(Level),"entitiesByClass"); Props(typeof(dc.Entity),"onDieDone");'
# The review sends EXITCOMMIT for "next" and expects a usable native exit.
Update-ReviewFixture ReviewControls.cs 'nativeExit=Blank<Exit>();' 'Props(typeof(Exit),"destLevel"); Props(typeof(dc.String),"length"); nativeExit=Blank<Exit>(); PairNativeFixture.Set(nativeExit,PairNativeFixture.Text("next"),"destLevel");'
Update-ReviewFixture ReviewSaveExchange.cs 'PairNativeFixture.Set(data,9,"curRunId");' 'PairNativeFixture.Set(data,9,"curRunId"); PairNativeFixture.Set(data,PairNativeFixture.Text(q.Summary.Level),"mainLevel");'
# NET13 PAIRB removed the door transfer window. The confirmed save now crosses inside a restart hold.
Update-ReviewFixture ReviewControls.cs 'Set(exit,"_pairDoor",new PairDoorWindow());' ''
Update-ReviewFixture ReviewSaveExchange.cs 'var door=new PairDoorWindow();door.Commit(3,level);' ''
Update-ReviewFixture ReviewSaveExchange.cs 'var window=door.Disposed(level,level);' ''
Update-ReviewFixture ReviewSaveExchange.cs 'var link=seat.Net.CapturePairDoorLink();' ''
Update-ReviewFixture ReviewSaveExchange.cs 'Want(window=="door-3" && link!=null,"no PAIR door owner");' ''
Update-ReviewFixture ReviewSaveExchange.cs 'seat.Net.PairOpenDoor(link,window);' 'seat.Net.PairBoundary("restart-3");'
Update-ReviewFixture ReviewPass.cs 'crossed=Blank<Hero>();' 'Props(typeof(Hero),"cells"); crossed=RoleHero(peer);'
Update-ReviewFixture ReviewDoorControls.cs 'crossed = Blank<Hero>();' 'Props(typeof(Hero),"cells"); crossed=RoleHero(peer);'
Update-ReviewFixture ReviewPass.cs 'actualCells+=v.value;KillAt(peer,v);' 'h.cells+=v.value; actualCells+=v.value;KillAt(peer,v);'
# Both the bound-contact replay and the later grant enter pickUp. Count the
# completed automatic native reward, independent of how many admission calls occurred.
Update-ReviewFixture ReviewPass.cs 'resumedCalls++;' ''
Update-ReviewFixture ReviewPass.cs 'actualCells+=v.value;' 'resumedCalls++; actualCells+=v.value;'
Update-ReviewFixture ReviewPass.cs 'for(int i=0;i<180;i++)SharedLootRun.Frame();' 'DeliverPickup(peer); for(int i=0;i<180;i++)SharedLootRun.Frame();'
Update-ReviewFixture ReviewDoorControls.cs 'for(int i=0;i<30;i++)SharedLootRun.Frame();' 'Want(beforeDoor==17 && exitEffects==1,"SL4 bound contact did not precede the door"); for(int i=0;i<30;i++)SharedLootRun.Frame();'
$cases=[ordered]@{
    BossInterposed=@('after exit intake death=0 transitions=0 retry=1','registryApplied=1 doorApplied=1 stalePacketsDrained=1 deaths=1 transitions=1 outstanding=0 queued=0 floorLoot=0')
    BossState=@('after exit intake death=0 transitions=0 retry=1','registryApplied=1 doorApplied=0 stalePacketsDrained=1 deaths=1 transitions=1 outstanding=0 queued=0 floorLoot=0')
    ColdWriterWireRecovered=@('hostFrames=60 physicalEpoch=False currentScope=False hostRestored=True','pre-epoch save deferred writes=0 captures=0','checkpointReady=True physical=4 waiting=True','hostEpochOpenedBeforeTransfer=True hostCutSettled=True liveSharedItems=3','PAIR request=True hero=True chunk=True clientNativeCapture=1 hostPending=False matchingDiskHEAD=True confirmedOrigins=3','third process physical=4 bindings=True,True,True,False actualClientEquipment=3')
    PassDoor=@('actualSpawnBeforeDoor=True clientBound=True heroMoved=False nativeFixedContacts=1 cellsBeforeDoor=17 automatic=1 transition=1 cellsAfterDoor=17 floor=0')
    PassClosed=@('firstTouch=0 actorKept=True automaticPickups=1 cellsAfter180=17 remainingBeforeDoor=0 acceptedExit=1 finalCells=17')
    ResetGold=@('CSF open=False cached enabled before native contact=True host ledger live=False immediateMoney=0 immediateCells=0 actorsAfterAuthoritativeEmptyCut=0')
    ResetGem=@('CSF open=False cached enabled before native contact=True host ledger live=False immediateMoney=0 immediateCells=0 actorsAfterAuthoritativeEmptyCut=0')
    HostDeparted=@('levelStillInstalled=True enabled=False sharedGoldPostExit=0 sharedGemPostExit=0 sharedCellPostExit=0')
    DepartedNew=@('acceptedExit=1 oldFloorInstalled=True newLateActors=3 lateMoney=0 lateCells=0')
    Vacuum=@('sameId=true nominal=43 hostGemField=43 clientGemField=43 unchangedClientGoldField=19')
    ClosedOverflow=@('forwarded genuine host OFF=True; after300 unbound=0 ids= touchMoney= hooks=0 ordinaryGold=11')
}
$exe=Join-Path $PSHOME 'pwsh.exe'
$driver=Join-Path $work 'Review-GameOrder.ps1'
# Extend only the disposable driver. Preserve the reference controls, PAIR
# transport, roles, cut gap, saved physical census and third-process oracle.
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/SharedLootColdWriter.cs" -Destination $work
$scriptText=[IO.File]::ReadAllText($driver)
$insert=@'
    $file=Join-Path $root 'SharedLootColdWriter.cs'
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file),$null,$file))
'@
$routes=[ordered]@{
    '    $opt=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]'=$insert+[Environment]::NewLine+'    $opt=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]'
    '$fixture::GameBoot()'='if($Case -eq "ColdWriterWireRecovered"){$fixture::ColdBoot()}else{$fixture::GameBoot()}'
    '$fixture::LoadReviewFloor()'='$fixture::LoadColdFloor()'
    '$fixture::BeginWireCheckpoint($right.Exchange,(-not $gap))'='$fixture::BeginColdCheckpoint()'
    '$fixture::AdmitDeferredPeer()'='$fixture::CompleteColdCheckpoint()
            $left.Exchange.GetType().GetMethod("Refresh",$instance).Invoke($left.Exchange,$null)
            Relay-PairExchange'
    '$fixture::ReviewCases($Case,$Generation,$fixtureRoot)'='if($Case -eq "ColdWriterWireRecovered"){$fixture::ColdProcess($Generation)}else{$fixture::ReviewCases($Case,$Generation,$fixtureRoot)}'
}
foreach($entry in $routes.GetEnumerator()){
    if(!$scriptText.Contains($entry.Key)){throw "missing fixture step $($entry.Key)"}
    $scriptText=$scriptText.Replace($entry.Key,$entry.Value)
}
[IO.File]::WriteAllText($driver,$scriptText)
$hash=(Get-FileHash -LiteralPath (Join-Path $module 'TwinCells.dll')).Hash
$failures=0
Push-Location $repo
try {
    & $exe -NoProfile -File $driver -Case Prepare
    if ($LASTEXITCODE) {throw 'Could not compile closure fixtures'}
    foreach ($case in $cases.Keys) {
        $generations=if ($case -eq 'ColdWriterWireRecovered'){1..3}else{@(0)}
        $observations=foreach ($g in $generations) {
            $lines=@(& $exe -NoProfile -File $driver -Case $case -Generation $g)
            $lines
            if ($LASTEXITCODE -or !($lines -like "VERIFIED candidate sha256=$hash PAIR menu*; $case generation=$g")) {break}
        }
        $observations
        $missing=@($cases[$case] | Where-Object { !$observations -or !($observations -cmatch [regex]::Escape($_)) })
        if ($missing.Count -or $LASTEXITCODE -or @($observations -like "VERIFIED candidate sha256=$hash PAIR menu*").Count -ne $generations.Count) {
            $failures++
            Write-Output "FAIL $case missing=[$($missing -join ' / ')]"
        } else {Write-Output "PASS $case"}
    }
} finally {Pop-Location}
& $exe -NoProfile -File (Join-Path $PSScriptRoot 'Test-SharedLootFix4.ps1') -Case SameFrameDoor -Build $Build -WorkDir (Join-Path $work 'same-frame')
if ($LASTEXITCODE) {$failures++}
"fix5 cases=$($cases.Count+1) failures=$failures"
exit [int]($failures -ne 0)
