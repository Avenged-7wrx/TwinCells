[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Run the installed import postfix and both loader paths in the supplied DLL. The
# fixture provides the HashLink field/array operations in this disposable CLR.
$ErrorActionPreference = 'Stop'
$scratch = [IO.Directory]::CreateTempSubdirectory('tc-castle-')
$env:DCCM_OverridePath_CORE_ROOT = Join-Path $scratch.FullName 'dccm/coremod'
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
try {
    $runtimeProxy = Join-Path $RefDir 'GameProxy.dll'
    $compileProxy = Join-Path $scratch.FullName 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In $runtimeProxy -Out $compileProxy
    $refs = @('0Harmony','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp','Steamworks.NET','Newtonsoft.Json') |
        ForEach-Object { Join-Path $RefDir "$_.dll" }
    $dll = $assembly.Location
    # Compile as the existing friend assembly so this exercises the shipped internal DTOs and loaders.
    Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
    Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
    $metadata = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
    foreach ($path in (@(Get-ChildItem "$PSHOME/ref/*.dll" | ForEach-Object FullName) + $refs + $dll + $compileProxy)) {
        $metadata.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($path))
    }
    $trees = foreach ($name in 'CastleGraphFixture.cs', 'CastleGraphProfileFixture.cs', 'CastleGraphProfileBranches.cs', 'CastleTransitionFixture.cs') {
        $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "fixtures/$name"))
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source, $null, $name)
    }
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
    $compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]$trees, $metadata, $options)
    $buffer = [IO.MemoryStream]::new()
    $result = $compiler.Emit($buffer)
    if (!$result.Success) { throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    $fixture = [Reflection.Assembly]::Load($buffer.ToArray())
    "Castle graph replay sha256=$((Get-FileHash -LiteralPath $dll).Hash)"
    try { $fixture.GetType('CastleGraphFixture', $true)::Run((New-TestServer), (New-Client $true)) }
    catch { throw $_.Exception.ToString() }
} finally {
    # The only file produced by this fixture.
    if ($compileProxy -and (Test-Path -LiteralPath $compileProxy)) { Remove-Item -LiteralPath $compileProxy }
}
