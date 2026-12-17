[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
# Transportless sessions and managed proxy fields only. W07 runs in Test-EagerChallengeJoin.ps1.
$ErrorActionPreference = 'Stop'
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-b11-world-')
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    $proxy = Join-Path $scratch.FullName 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json' |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -References ($refs + $assembly.Location + $proxy) -Sources @(
        "$PSScriptRoot/fixtures/SessionTeardown.cs", "$PSScriptRoot/fixtures/EagerChallengeJoin.cs", "$PSScriptRoot/fixtures/B11World.cs")
    "DLL $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    $failed = $fixture.GetType('B11World', $true)::Run($scratch.FullName)
} finally {
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq [IO.Path]::GetTempPath().TrimEnd('\','/') -and
        $scratch.Name -like 'tc-b11-world-*' -and !($scratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
exit [int]($failed -ne 0)
