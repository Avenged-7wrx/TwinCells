[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$Scenario, [string]$BossHostBuild)
$ErrorActionPreference = 'Stop'
$Build = (Resolve-Path -LiteralPath $Build).Path
if ($RefDir) { $RefDir = (Resolve-Path -LiteralPath $RefDir).Path }
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-session-')
$previousDirectory = [Environment]::CurrentDirectory
try {
    # The door replays write relative MSave metadata.
    [Environment]::CurrentDirectory = $scratch.FullName
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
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
    $sources = @('SessionTeardown')
    if ($Scenario) { $sources += 'SessionExitRaces' }
    $trees = foreach ($name in $sources) {
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$PSScriptRoot/fixtures/$name.cs"))
    }
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
    $compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]@($trees), $refs, $options)
    $buffer = [IO.MemoryStream]::new()
    $result = $compiler.Emit($buffer)
    if (!$result.Success) { throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    $probe = [Reflection.Assembly]::Load($buffer.ToArray()).GetType($sources[-1], $true)
    "DLL $((Get-FileHash -LiteralPath $assembly.Location).Hash)"
    if ($Scenario -in 'boss-fresh','boss-return','boss-before-hero') {
        $env:TC_TEST_DOOR = $scratch.FullName
        if (!$BossHostBuild) { $BossHostBuild = $Build }
        $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($arg in '-NoProfile','-File',$PSCommandPath,'-Build',$BossHostBuild,'-RefDir',$RefDir,'-Scenario','boss-host') {
            $start.ArgumentList.Add($arg)
        }
        $hostReplay = [Diagnostics.Process]::Start($start)
        $hostOutput = $hostReplay.StandardOutput.ReadToEndAsync()
        $hostErrors = $hostReplay.StandardError.ReadToEndAsync()
    }
    try {
        if ($Scenario) { $probe::Run($scratch.FullName, $Scenario) } else { $probe::Run($scratch.FullName) }
    } catch { $replayError = $_.Exception.ToString() }
    finally {
        if ($hostReplay) {
            if (!$hostReplay.WaitForExit(60000)) { $hostReplay.Kill(); throw 'Boss Rush host replay timed out' }
            $hostOutput.GetAwaiter().GetResult()
            $hostErrors.GetAwaiter().GetResult()
            if ($hostReplay.ExitCode -and !$replayError) { $replayError = "Boss Rush host replay exit $($hostReplay.ExitCode)" }
            $hostReplay.Dispose()
        }
    }
    if ($replayError) { throw $replayError }
} finally {
    [Environment]::CurrentDirectory = $previousDirectory
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq $tempRoot.TrimEnd('\','/') -and $scratch.Name -like 'tc-session-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
