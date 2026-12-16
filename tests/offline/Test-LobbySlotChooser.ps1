[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

# Use the same transportless sessions as SessionExitRaces, in a fresh pwsh process.
$ErrorActionPreference = 'Stop'
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-slot-')
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    $proxy = Join-Path $scratch.FullName 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json' |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -AsPartsFixture -References ($refs + $assembly.Location + $proxy) -Sources @(
        "$PSScriptRoot/fixtures/SessionTeardown.cs", "$PSScriptRoot/fixtures/LobbySlotChooser.cs")
    "DLL $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    $fixture.GetType('LobbySlotChooser', $true)::Run($scratch.FullName)
} finally {
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq [IO.Path]::GetTempPath().TrimEnd('\','/') -and $scratch.Name -like 'tc-slot-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
