[CmdletBinding()]
param(
  # C# source files, compiled together (C# 14, nullable enable, the build's defines).
  [Parameter(Mandatory)][string[]]$Sources,
  # Extra reference assemblies (paths). The pwsh reference pack is always referenced.
  [string[]]$References = @(),
  [string]$AssemblyName = 'TwinCells.OfflineCheck',
  # A fresh fixture process can use the existing friend identity to exercise product internals.
  [switch]$AsPartsFixture
)
# Compiles sources with the pinned Roslyn of pwsh 7 into memory and loads the result into the current process.
# Returns the loaded System.Reflection.Assembly. Used by build/gates/G8.ps1 and tests/offline/Run-OfflineTests.ps1 to
# run the pure src/ functions without the game. Nothing is written to disk.
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$Defines = @('TRACE','DEBUG','NET','NET10_0','NETCOREAPP')
$lv = [Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Default
[void][Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts]::TryParse('14.0', [ref]$lv)
$po = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new($lv, [Microsoft.CodeAnalysis.DocumentationMode]::None,
  [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]$Defines)
$trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
foreach ($s in $Sources) {
  $full = [IO.Path]::GetFullPath($s)
  $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($full), $po, $full, [Text.Encoding]::UTF8))
}
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter *.dll -File | Sort-Object Name) { $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
foreach ($r in $References) { $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile([IO.Path]::GetFullPath($r))) }
$co = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).
  WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable).
  WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Debug)
$name = if ($AsPartsFixture) { 'TwinCells.Tests.Parts' } else { $AssemblyName + '.' + [Guid]::NewGuid().ToString('N') }
$comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($name, $trees, $refs, $co)
$ms = [IO.MemoryStream]::new()
$res = $comp.Emit($ms)
$errs = @($res.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error })
if (-not $res.Success) { $errs | Select-Object -First 20 | ForEach-Object { Write-Host $_.ToString() }; throw "in-memory compile failed ($($errs.Count) errors)" }
[Reflection.Assembly]::Load($ms.ToArray())
