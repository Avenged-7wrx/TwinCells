[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$cases = 'firstload','firstload-deferred','firstload-creating','pt3r','rune','rune-title','queued','tcp','tcp-handshake','tcp-complete',
    'latejoin','latejoin-spawn','invites','steam','watermark','boss-fresh','boss-return','boss-before-hero','host','counts',
    'lan-stalled-id','lan-bad-id','steam-drop','steam-stays','steam-drop-fail','transfer-pt3r','transfer-before-begin'
$failed = @()
foreach ($case in $cases) {
    # Each process has its own native-boundary substitutes, game queue and static lobby.
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SessionTeardown.ps1" -Build $Build -RefDir $RefDir -Scenario $case
    if ($LASTEXITCODE) { $failed += $case }
}
if ($failed) { throw "Session exit replays failed ($($failed.Count)/$($cases.Count)): $($failed -join ', ')" }
"Session exit replays PASS $($cases.Count)/$($cases.Count)"
