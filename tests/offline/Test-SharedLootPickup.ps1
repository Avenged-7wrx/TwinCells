[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-pickup-$PID"),
    [string]$HlbootDat=(Join-Path $PSScriptRoot '../../../TwinCells-verification-inputs/hlboot.dat'))
$ErrorActionPreference='Stop'
# These are the review's own native-prefix interpreter, physical link retirement,
# two launch acknowledgements, epoch reset and pinned enemy cache callback.
$cases=[ordered]@{
    R6CellDivergent='nativeAwards=1 totalCells=17 nullMagnetAtNativeCredit=0 faulted=False'
    R6HostLinkLoss='pickedGold=37 pickedGem=43 destroyed=True,True ledgerAfter=False,False untouched19Live=True hostNotificationCompleted=False'
    R6HostNotification='pickedGold=37 pickedGem=43 destroyed=True,True ledgerAfter=False,False untouched19Live=True hostNotificationCompleted=True'
    R6FirstScope='authoritative=29 secondPaid=29 total=29 expected=29 oneHostId=True'
    R6GorgerReset='collector=reset cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerExit='collector=exit cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerOff='collector=off cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerLive='collector=live cacheBefore=10 after=57 gem=47 enemyNativeCalls=1 enemyActorGone=True matchedHero=47'
}
$failed=0
foreach($name in $cases.Keys){
    $lines=@(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -Case $name -HlbootDat $HlbootDat -WorkDir (Join-Path $WorkDir $name))
    $lines
    if($LASTEXITCODE -or !($lines -like "VERIFIED menu Ready*; both actual run receivers case=$name *") -or
        !($lines -cmatch [regex]::Escape($cases[$name]))){$failed++; "FAIL $name expected $($cases[$name])"}
}
"pickup review cases=$($cases.Count) failures=$failed"
exit [int]($failed -ne 0)
