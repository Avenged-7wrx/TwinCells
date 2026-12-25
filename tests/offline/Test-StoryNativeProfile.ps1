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
# The guard starts where it reads the role of the menu. Before that a save only lets go of a focus that cannot be saved.
$first=@($guard | Where-Object { $_.OpCode.Code -eq 'Call' -and $_.Operand -like '*LobbySession::get_CurrentRole()' })[0]
if(!$first -or $first.Next.OpCode.Code -notlike 'Stloc_[0-3]'){throw 'The save guard does not read the role of the menu first'}
$focus='dc.User::get_mainGame()','dc.pr.Game::get_hero()','dc.pr.Game::get_Class()','dc.pr._Game::get_ME()','dc.en.Hero::get_focused()',
    'TwinCells.Pairs.NativeHeroBody::FocusForSave(dc.Entity,System.Boolean)','dc.en.Hero::set_focused(dc.Entity)'
foreach($op in @($guard | Where-Object { $_.Offset -lt $first.Offset })){
    if($op.OpCode.FlowControl -in 'Return','Throw' -or $op.OpCode.Code -eq 'Ldarg_1' -or
        ($op.OpCode.FlowControl -eq 'Call' -and "$($op.Operand)".Split(' ')[-1] -cnotin $focus) -or
        ($op.Operand -is [Mono.Cecil.Cil.Instruction] -and $op.Operand.Offset -gt $first.Offset)){
        throw "Before the save guard only a focus may be let go: $op"
    }
}
$guard=@($guard | Where-Object { $_.Offset -ge $first.Offset })
$role="$($first.Next.OpCode.Code)".Replace('Stloc','Ldloc')
$barrier=@($guard | Where-Object { $_.OpCode.Code -eq 'Call' -and $_.Operand -like '*ManualStoryRuntime::Barrier()*' })[0]
$earlyReturn=@($guard | Where-Object {$_.OpCode.Code -eq 'Ret'})[0]
$capture=@($guard | Where-Object { $_.Operand -like '*PairNativeIO::CaptureDepartingGuest(dc.User)' })
if($capture.Count -ne 1 -or $capture[0].Previous.OpCode.Code -ne 'Ldarg_2' -or
    $capture[0].Next.Offset -ne $barrier.Offset -or $barrier.Offset -ge $earlyReturn.Offset){
    throw 'The guest snapshot must use this user before the story barrier and early return'
}
# A full guest save arms departure and captures a personal ending answer either way.
# Only data-only, unbound and host exits go straight to the barrier.
$captureArg=$capture[0].Previous
$conditions=@($guard | Where-Object { $_.Offset -lt $captureArg.Offset -and $_.OpCode.FlowControl -eq 'Cond_Branch'})
if($conditions.Count -ne 8){throw 'Unexpected branch in the client save guard'}
$dataOnly,$unbound,$isHost=$conditions[5..7]
$pair="$($unbound.Previous.OpCode.Code)"
$arm=@($guard | Where-Object { $_.OpCode.Code -eq 'Call' -and
    $_.Operand -like '*SharedLootRun::ArmDeparture(TwinCells.Pairs.PairSession,System.Int64)' })
if($dataOnly.Previous.OpCode.Code -ne 'Ldarg_3' -or $dataOnly.OpCode.Code -notlike 'Brtrue*' -or
    $dataOnly.Next.Operand -notlike '*PairMode::get_Bound()' -or $unbound.OpCode.Code -notlike 'Brfalse*' -or
    $dataOnly.Next.Next.OpCode.Code -ne $pair.Replace('Ldloc','Stloc') -or $unbound.Previous.OpCode.Code -ne $pair -or
    $unbound.Next.OpCode.Code -ne $pair -or $unbound.Next.Next.Offset -ne $isHost.Previous.Offset -or
    $isHost.Previous.Operand -notlike '*PairSession::Host' -or $isHost.OpCode.Code -notlike 'Brtrue*' -or
    @($dataOnly,$unbound,$isHost).Where({$_.Operand.Offset -ne $barrier.Offset}).Count){
    throw 'Only a full save by the bound PAIR guest may arm an exit and capture its hero'
}
if($arm.Count -ne 1 -or $isHost.Next.OpCode.Code -ne $pair -or
    $isHost.Next.Next.OpCode.Code -ne 'Ldsfld' -or $isHost.Next.Next.Operand -notlike '*ModEntry::_presenceFrameStamp' -or
    $isHost.Next.Next.Next.Offset -ne $arm[0].Offset -or $arm[0].Next.OpCode.Code -ne 'Pop' -or
    $arm[0].Next.Next.Offset -ne $captureArg.Offset){
    throw 'Arm the bound guest for this Boot frame and capture its hero regardless of the result'
}
Write-Output 'PASS built DLL: guest arm uses the bound pair and current frame, both results preserve capture'
$enter=$dataOnly.Previous
$branches=$conditions[0..4]
if($branches.Count -ne 5 -or $branches[0].Previous.OpCode.Code -ne 'Ldc_I4_2' -or
    $branches[0].Previous.Previous.Operand.Name -ne '_netRole' -or $branches[0].Operand.Offset -ne $enter.Offset -or
    $branches[1].Previous.OpCode.Code -ne 'Ldc_I4_2' -or $branches[1].Previous.Previous.OpCode.Code -ne $role -or
    $branches[1].Operand.Offset -ne $enter.Offset -or
    $branches[2].Previous.OpCode.Code -ne 'Ldsfld' -or $branches[2].Previous.Operand.Name -ne 'ClosingClientWorld' -or
    $branches[2].OpCode.Code -notlike 'Brtrue*' -or $branches[2].Operand.Offset -ne $enter.Offset -or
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
