[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build,[string]$RefDir)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
# Compile the unchanged production bodies against a small recording HashLink heap.
# G8 separately resolves their real proxy calls against the pinned GameProxy.
$sources=@((Get-ChildItem "$repo/src/Story" -File -Recurse -Filter '*.cs').FullName)+@(
    "$repo/build/generated/TwinCells.GlobalUsings.g.cs","$repo/src/Identity/Product.cs",
    "$PSScriptRoot/fixtures/StoryDiskFixture.cs","$PSScriptRoot/fixtures/StoryNativeSubstitutes.cs","$PSScriptRoot/fixtures/StoryNativeChecks.cs")
$asm=& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources
$asm.GetType('TwinCells.Tests.Offline.StoryNativeChecks',$true)::Run([IO.Directory]::CreateTempSubdirectory('story-native-').FullName)
if (!$RefDir){$RefDir=(Get-Content -Raw -LiteralPath "$repo/build/local.json"|ConvertFrom-Json).RefDir}
$null=[Reflection.Assembly]::LoadFrom("$RefDir/Mono.Cecil.dll")
$mod=[Mono.Cecil.ModuleDefinition]::ReadModule("$Build/mod/TwinCells/TwinCells.dll")
function Body([string]$type,[string]$method) {
    $methods=@($mod.GetType($type).Methods | Where-Object Name -ceq $method)
    if ($methods.Count -ne 1){throw "Missing or ambiguous entry $type.$method"}
    $methods[0].Body.Instructions
}
$entry='DeadCellsMultiplayerMod.ModEntry'
$lobby='DeadCellsMultiplayerMod.LobbySession'
$wrapper=@(Body $entry 'Hook__Save_save')
$boundary=$mod.GetType($entry).Methods.Where({$_.Name -ceq 'Hook__Save_save'})[0].Body.ExceptionHandlers
$saveCall=@($wrapper | Where-Object { $_.Operand -like '*ModEntry::SaveWorld*' })
$report=@($wrapper | Where-Object { $_.Operand -like '*LobbySession::StorageFailure*' })
if ($boundary.Count -ne 1 -or $boundary[0].CatchType.FullName -ne 'System.Exception' -or
    $saveCall.Count -ne 1 -or $report.Count -ne 1 -or $saveCall[0].Offset -lt $boundary[0].TryStart.Offset -or
    $saveCall[0].Offset -ge $boundary[0].TryEnd.Offset -or $report[0].Offset -lt $boundary[0].HandlerStart.Offset -or
    $report[0].Offset -ge $boundary[0].HandlerEnd.Offset) { throw 'Save must contain every failure at its native entry' }
$guard=@(Body $entry 'SaveWorld')
$barrier=@($guard | Where-Object { $_.OpCode.Code -eq 'Call' -and $_.Operand -like '*ManualStoryRuntime::Barrier()*' })[0]
$earlyReturn=@($guard | Where-Object {$_.OpCode.Code -eq 'Ret'})[0]
$capture=@($guard | Where-Object { $_.Operand -like '*PairNativeIO::CaptureDepartingGuest(dc.User)' })
if($capture.Count -ne 1 -or $capture[0].Previous.OpCode.Code -ne 'Ldarg_2' -or
    $capture[0].Next.Offset -ne $barrier.Offset -or $barrier.Offset -ge $earlyReturn.Offset){
    throw 'The guest snapshot must use this user before the story barrier and early return'
}
# The client entry either arms a Shared Loot departure or captures its personal hero.
# Data-only, unbound, host and successfully armed exits must go straight to the barrier.
$captureArg=$capture[0].Previous
$conditions=@($guard | Where-Object { $_.Offset -lt $captureArg.Offset -and $_.OpCode.FlowControl -eq 'Cond_Branch'})
if($conditions.Count -ne 9){throw 'Unexpected branch in the client save guard'}
$dataOnly,$unbound,$isHost,$armed=$conditions[5..8]
$arm=@($guard | Where-Object { $_.OpCode.Code -eq 'Call' -and
    $_.Operand -like '*SharedLootRun::ArmDeparture(TwinCells.Pairs.PairSession,System.Int64)' })
if($dataOnly.Previous.OpCode.Code -ne 'Ldarg_3' -or $dataOnly.OpCode.Code -notlike 'Brtrue*' -or
    $dataOnly.Next.Operand -notlike '*PairMode::get_Bound()' -or $unbound.OpCode.Code -notlike 'Brfalse*' -or
    $dataOnly.Next.Next.OpCode.Code -ne 'Stloc_1' -or $unbound.Previous.OpCode.Code -ne 'Ldloc_1' -or
    $unbound.Next.OpCode.Code -ne 'Ldloc_1' -or $unbound.Next.Next.Offset -ne $isHost.Previous.Offset -or
    $isHost.Previous.Operand -notlike '*PairSession::Host' -or $isHost.OpCode.Code -notlike 'Brtrue*' -or
    @($dataOnly,$unbound,$isHost,$armed).Where({$_.Operand.Offset -ne $barrier.Offset}).Count){
    throw 'Only a full save by the bound PAIR guest may arm an exit or capture its hero'
}
if($arm.Count -ne 1 -or $isHost.Next.OpCode.Code -ne 'Ldloc_1' -or
    $isHost.Next.Next.OpCode.Code -ne 'Ldsfld' -or $isHost.Next.Next.Operand -notlike '*ModEntry::_presenceFrameStamp' -or
    $isHost.Next.Next.Next.Offset -ne $arm[0].Offset -or $arm[0].Next.Offset -ne $armed.Offset -or
    $armed.OpCode.Code -notlike 'Brtrue*' -or $armed.Next.Offset -ne $captureArg.Offset){
    throw 'Arm the bound guest for this Boot frame and capture its hero only if not armed'
}
Write-Output 'PASS built DLL: guest arm uses the bound pair and current frame, success skips capture, refusal preserves capture'
$enter=$dataOnly.Previous
$branches=$conditions[0..4]
if($branches.Count -ne 5 -or $branches[0].Previous.OpCode.Code -ne 'Ldc_I4_2' -or
    $branches[0].Previous.Previous.Operand.Name -ne '_netRole' -or $branches[0].Operand.Offset -ne $enter.Offset -or
    $branches[1].Previous.OpCode.Code -ne 'Ldc_I4_2' -or $branches[1].Previous.Previous.OpCode.Code -ne 'Ldloc_0' -or
    $branches[1].Operand.Offset -ne $enter.Offset -or
    $branches[2].Previous.OpCode.Code -ne 'Ldsfld' -or $branches[2].Previous.Operand.Name -ne 'ClosingClientWorld' -or
    $branches[2].OpCode.Code -notlike 'Brtrue*' -or $branches[2].Operand.Offset -ne $enter.Offset -or
    $guard[0].Operand.Name -ne 'get_CurrentRole' -or $guard[1].OpCode.Code -ne 'Stloc_0' -or
    $branches[3].Previous.Operand -notlike '*PairMode::get_Enabled()*' -or
    $branches[3].OpCode.Code -notlike 'Brfalse*' -or $branches[3].Operand.Offset -le $earlyReturn.Offset -or
    $branches[4].Previous.Operand -notlike '*PairSession::Host' -or $branches[4].OpCode.Code -notlike 'Brtrue*' -or
    $branches[4].Operand.Offset -ne $branches[3].Operand.Offset -or $branches[4].Next.Offset -ne $enter.Offset){
    throw 'Either client role and the PAIR partner must return before serialization'
}
foreach($call in '::EnsureLocalSerializerForSave','::SaveAuthoritative','PairNativeIO::Save','orig_save::Invoke'){
    $hit=@($guard | Where-Object { $_.OpCode.FlowControl -eq 'Call' -and $_.Operand -like "*$call*" })
    if($hit.Count -ne 1 -or $hit[0].Offset -le $earlyReturn.Offset){throw "Client can enter $call"}
}
$pairSave=@($guard | Where-Object { $_.Operand -like '*PairNativeIO::Save*' })[0]
$manualSave=@($guard | Where-Object { $_.Operand -like '*ManualStoryRuntime::SaveAuthoritative*' })[0]
if ($pairSave.Next.OpCode.Code -ne 'Ret' -and
    ($pairSave.Next.OpCode.FlowControl -ne 'Branch' -or $pairSave.Next.Operand.Offset -le $manualSave.Offset)) {
    throw 'PAIR save can fall through to the manual story store'
}
foreach($check in @(
    @($lobby,'Hook__Save_fileName','ManualStoryRuntime::Cold','::EnsureMultiplayerSaveFolderExists'),
    @($lobby,'TryLaunchContinue','ManualStoryRuntime::CanContinue','::TryBeginContinueLaunch'),
    @($lobby,'OnMainLaunchGame','ManualStoryRuntime::Barrier','::LaunchAfterPairCheckpoint'),
    @('DeadCellsMultiplayerMod.GameDataSync','user_hook_new_game','ManualStoryRuntime::Barrier','::TryPeekSameRunRestartSeed'),
    @($entry,'Hook_Game_onDispose','ManualStoryRuntime::Barrier','orig_onDispose::Invoke'),
    @($entry,'Hook_User_unserialize','V35StoryUsers::get_Detached','::CaptureOriginalUserData'),
    @($lobby,'SetCurrentSaveSlot','ManualStoryRuntime::BeforeSwitch','::set_curSlot'),
    @($lobby,'CopyOriginalSaveIntoMultiplayerSlot','ManualStoryRuntime::Replaced','::get_saveBytes')
)){
    $il=@(Body $check[0] $check[1])
    $first=@($il | Where-Object {$_.OpCode.FlowControl -eq 'Call' -and $_.Operand -like "*$($check[2])*"})
    $second=@($il | Where-Object {$_.OpCode.FlowControl -eq 'Call' -and $_.Operand -like "*$($check[3])*"})
    if (!$first.Count -or !$second.Count -or $first[0].Offset -ge $second[0].Offset){throw "Missing storage barrier in $($check[1])"}
}
Write-Output 'PASS built DLL: either client role and PAIR partner return before native world serialization, PAIR save uses its own store, eight manual call orders'
