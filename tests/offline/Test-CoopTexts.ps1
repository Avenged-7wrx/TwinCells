# NET13 UIA. C52: every message that a player reads has a Russian text. The sources give the messages, the built DLL and the
# packaged ru.po the translations. Fresh pwsh. No game, VM or transport.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "COOP-TEXTS SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$env:DCCM_OverridePath_CORE_ROOT = "$([IO.Directory]::CreateTempSubdirectory('tc-texts-').FullName)/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
$roslyn = 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll' | ForEach-Object { Join-Path $PSHOME $_ }
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/CoopTextsChecks.cs" `
    -References ($refs + $dll + $roslyn) -AsPartsFixture
$failed = $fixture.GetType('CoopTextsChecks', $true)::Run($root, "$root/legacy/Resourcefile/lang/main.ru.po")
if ($failed) { throw "CoopTexts: $failed failed" }
