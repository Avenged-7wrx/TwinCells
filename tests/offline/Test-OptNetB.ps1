[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-netb-$PID"))
# No transport constructors or native runtime. Exercise the shipped Harmony entry points.
$ErrorActionPreference='Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$env:DCCM_OverridePath_CORE_ROOT = "$WorkDir/coremod"
$null = [IO.Directory]::CreateDirectory($WorkDir)
try {
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
        '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "OPT-NETB SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    & "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$WorkDir/GameProxy.dll"
    $fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/OptNetB.cs" -References ($refs + $dll + "$WorkDir/GameProxy.dll") -AsPartsFixture
    $failed = $fixture.GetType('OptNetB',$true)::Run()
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    $failed = 1
}
exit [int]($failed -ne 0)
