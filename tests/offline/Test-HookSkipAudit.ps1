# Dedicated process. Exercise the shipped skip/alter hooks from the Beta 1 engineering review without starting HashLink.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-hookskip-').FullName
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch 'coremod'
    $refs = foreach ($name in '0Harmony','Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy') {
        $path = (Resolve-Path -LiteralPath (Join-Path $RefDir "$name.dll")).Path
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    Write-Output "hook skip DLL SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
    $proxy = Join-Path $scratch 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $fixture = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/MenuScene.cs", "$PSScriptRoot/fixtures/HookSkipAudit.cs" -References ($refs + $proxy + $dll)
    $suite = $fixture.GetType('HookSkipAudit', $true)
    try { $suite::Run() } catch { throw $_.Exception.ToString() }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $dir = Get-Item -LiteralPath $scratch
    if ($dir.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -or
        !$dir.Name.StartsWith('tc-hookskip-') -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected scratch $scratch"
    }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
