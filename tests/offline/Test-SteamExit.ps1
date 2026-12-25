[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('static','host-run','guest-run','host-lobby','guest-lobby','guest-load','host-alone','title','refused','hung','busy','slow-close','no-close',
        'stalled-host','stalled-guest','stalled-short','stalled-late','title-stalled','title-quit','title-quit-late','slow-log',
        'fallback-stalled-host','fallback-stalled-guest','fallback-title-stalled','fallback-title-quit',
        'late','storm','joining','untaken','untaken-hung','pair-host','pair-guest','lan-host','lan-guest','fallback-host','fallback-guest')][string]$Case)
# The normal quit shuts Steam down before the process exits. The session has to be over by then, and nothing may call the
# SDK of this process afterwards. A stand-in for the SDK fails on any later call. Each case is a fresh process.
$ErrorActionPreference = 'Stop'
if (!$Case) {
    $cases = $MyInvocation.MyCommand.Parameters['Case'].Attributes.Where({ $_ -is [ValidateSet] }).ValidValues
    $Build = (Resolve-Path -LiteralPath $Build).Path
    $file = $PSCommandPath
    $results = $cases | ForEach-Object -ThrottleLimit 4 -Parallel {
        $output = @(& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $using:file -Build $using:Build -RefDir $using:RefDir -Case $_ 2>&1)
        [pscustomobject]@{ Case = $_; Code = $LASTEXITCODE; Output = $output }
    }
    $failed = @()
    foreach ($name in $cases) {
        $result = $results | Where-Object Case -eq $name
        $result.Output | ForEach-Object { Write-Host $_ }
        if ($result.Code) { $failed += $name }
    }
    if ($failed) { throw "Steam exit failed $($failed.Count)/$($cases.Count): $($failed -join ', ')" }
    Write-Host "PASS Steam exit, all $($cases.Count) cases"
    exit 0
}
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$mod = Join-Path (Resolve-Path -LiteralPath $Build).Path 'mod/TwinCells'
if ($Case -eq 'static') {
    "candidate=$((Get-FileHash -LiteralPath "$mod/TwinCells.dll").Hash) case=$Case"
    $cecil = (Resolve-Path -LiteralPath "$RefDir/Mono.Cecil.dll").Path
    $null = [Reflection.Assembly]::LoadFrom($cecil)
    $calls = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/SteamExitCalls.cs" -References $cecil
    exit [int]($calls.GetType('SteamExitCalls', $true)::Run("$mod/TwinCells.dll", "$mod/TwinCells.SteamWorker.dll") -ne 0)
}
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-steam-exit-')
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
    # A library of that name, so that the pad worker finds a module. Nothing in it is called.
    $env:TC_TEST_STEAM_API = Join-Path $scratch.FullName 'steam_api64.dll'
    Copy-Item -LiteralPath "$env:SystemRoot/System32/version.dll" -Destination $env:TC_TEST_STEAM_API
    $env:TC_TEST_STEAM_WORKER = "$mod/TwinCells.SteamWorker.dll"
    . (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
    $proxy = Join-Path $scratch.FullName 'GameProxy.dll'
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    $refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
    $paths = @(Get-ChildItem "$PSHOME/ref/*.dll" | ForEach-Object FullName)
    foreach ($name in '0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json') {
        $paths += Join-Path $RefDir "$name.dll"
    }
    foreach ($path in ($paths + $assembly.Location + $proxy)) {
        $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($path))
    }
    $trees = foreach ($name in 'SessionTeardown','SteamExit') {
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$PSScriptRoot/fixtures/$name.cs"))
    }
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
    $compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]@($trees), $refs, $options)
    $buffer = [IO.MemoryStream]::new()
    $result = $compiler.Emit($buffer)
    if (!$result.Success) { throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    "candidate=$((Get-FileHash -LiteralPath $assembly.Location).Hash) case=$Case"
    $failed = [Reflection.Assembly]::Load($buffer.ToArray()).GetType('SteamExit', $true)::Run($scratch.FullName, $Case)
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq $tempRoot.TrimEnd('\','/') -and $scratch.Name -like 'tc-steam-exit-*') {
        # A library that this process has loaded cannot be deleted. The runner clears its whole temporary folder.
        Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue
    }
}
exit [int]($failed -ne 0)
