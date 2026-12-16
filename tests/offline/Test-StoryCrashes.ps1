[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build,[string]$RefDir,[string]$WriterPoint,[string]$TestSlot)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$sources=@((Get-ChildItem "$repo/src/Story" -File -Filter '*.cs').FullName)+@("$repo/src/Identity/Product.cs","$PSScriptRoot/fixtures/StoryDiskFixture.cs")
$asm=& "$repo/build/gates/Compile-InMemory.ps1" -Sources $sources
$fixture=$asm.GetType('TwinCells.Tests.Offline.StoryDiskFixture',$true)
if($WriterPoint){
    $fixture::CrashWriter($TestSlot,$WriterPoint)
    throw 'Writer returned from its kill point'
}
$base=[IO.Directory]::CreateTempSubdirectory('story-process-kill-').FullName
foreach($point in 'BeforeReceipt','AfterReceipt','BeforeReplace','AfterReplace','AfterReopen'){
    $folder=[IO.Directory]::CreateDirectory((Join-Path $base "$point/MSave")).FullName
    & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -WriterPoint $point -TestSlot $folder
    if($LASTEXITCODE -eq 0){throw "Writer survived $point"}
    $fixture::ColdAfterKill($folder,$point)
    Write-Output "PASS killed child at $point, offline cold recovery and repeated read"
}
Write-Output 'PASS 5 process kills, 5 offline cold reopens'
