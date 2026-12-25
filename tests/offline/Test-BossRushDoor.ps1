# Dedicated process. NET13 BOSSRUSH: the entrance to Boss Rush and a join while one player is in another mode, on the built DLL.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-bossrush-')
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    $proxy = Join-Path $scratch.FullName 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json' |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -References ($refs + $assembly.Location + $proxy) -Sources @(
        "$PSScriptRoot/fixtures/SessionTeardown.cs", "$PSScriptRoot/fixtures/EagerChallengeJoin.cs", "$PSScriptRoot/fixtures/BossRushDoor.cs")
    "DLL $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    try { $failed = $fixture.GetType('BossRushDoorRows', $true)::Run() } catch { throw $_.Exception.ToString() }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq [IO.Path]::GetTempPath().TrimEnd('\','/') -and
        $scratch.Name -like 'tc-bossrush-*' -and !($scratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
exit [int]($failed -ne 0)
