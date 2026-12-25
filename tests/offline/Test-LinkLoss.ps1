[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir,
    [ValidateSet('stranger','stale-kick','returned','hello-retry','late-id','outage-host','outage-guest','controls','slow-host','slow-host-guest',
        'reasons','menu','worker-lobby','worker-run','invite-host','invite-guest','member','returned-outage','pair-stall','host-page',
        'worker-closed-lobby','worker-closed-run','worker-closed-partner','worker-closed-pair','worker-died-pair','chooser-host','chooser-guest',
        'invite-scene-host','invite-scene-guest')][string]$Case)
# A lost, dropped or replaced connection is noticed, explained and recoverable. Each case is a fresh process:
# the session, the menu queue and the Harmony hooks are process-wide. The slow cases run side by side.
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
    if ($failed) { throw "Link loss failed $($failed.Count)/$($cases.Count): $($failed -join ', ')" }
    Write-Host "PASS link loss, all $($cases.Count) cases"
    exit 0
}
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-link-')
try {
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
    $trees = foreach ($name in 'SessionTeardown','LinkLoss') {
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$PSScriptRoot/fixtures/$name.cs"))
    }
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
    $compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]@($trees), $refs, $options)
    $buffer = [IO.MemoryStream]::new()
    $result = $compiler.Emit($buffer)
    if (!$result.Success) { throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    "candidate=$((Get-FileHash -LiteralPath $assembly.Location).Hash) case=$Case"
    $failed = [Reflection.Assembly]::Load($buffer.ToArray()).GetType('LinkLoss', $true)::Run($scratch.FullName, $Case)
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $target = [IO.Path]::GetFullPath($scratch.FullName)
    if ([IO.Path]::GetDirectoryName($target) -eq $tempRoot.TrimEnd('\','/') -and $scratch.Name -like 'tc-link-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
exit [int]($failed -ne 0)
