# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
#
# One builder for the compiler settings (migration design 1.8 item 5): build/build.ps1 and build/gates/Build-ParityRef.ps1
# dot-source this file, so the TwinCells options and the reference-build options can never drift apart.
#   . (Join-Path $BuildDir 'lib\CompileOptions.ps1')
# Defines no state except the constants below; every function returns a new object.
#
# TC options = the DeadCellsMultiplayerMod 0.5.1 release options that TwinCells.dll reproduces (Debug configuration with
# Optimize=true, so DEBUG is defined; DebugPlusMode; C# 14; x64; nullable enable; deterministic; paths mapped to /_/).
# R-dbg options = what `Add-Type -CompilerOptions '/nowarn:1701'` used for the Alpha2 pack and the Steam worker
# (unoptimised Debug, the parser's default language version = C# 14, no defines, AnyCPU, nullable off, warnings as
# errors). Spike S-IF1 (B1b, build/gates/Build-ParityRef.ps1 -SIF1) proves them against CoopPack 3D0A5880 and the worker
# 3D574B49; build.ps1 uses them for the (still absent) worker, Build-ParityRef.ps1 for R-dbg.

$TcMapPrefix = '/_/'
$TcLanguageVersion = '14.0'
$TcDefines = @('TRACE','DEBUG','NET','NET10_0','NETCOREAPP','NET5_0_OR_GREATER','NET6_0_OR_GREATER','NET7_0_OR_GREATER',
  'NET8_0_OR_GREATER','NET9_0_OR_GREATER','NET10_0_OR_GREATER','NETCOREAPP1_0_OR_GREATER','NETCOREAPP1_1_OR_GREATER',
  'NETCOREAPP2_0_OR_GREATER','NETCOREAPP2_1_OR_GREATER','NETCOREAPP2_2_OR_GREATER','NETCOREAPP3_0_OR_GREATER',
  'NETCOREAPP3_1_OR_GREATER')
$TcSuppressed = @('CA1416','CS0414','CS9107','CS1701','CS1702')
# M1 B1 review round 4 (finding "a non-part type that shadows a referenced framework type"): a source type or namespace
# that conflicts with an imported one makes the compiler bind to the source one silently (warnings CS0435/CS0436/CS0437/
# CS0438), and ILTool prints the same call text for both, so neither G-IL nor G-PARITY can see the re-binding. These
# conflicts are build errors. The release build and R-opt have none (R-opt diagnostics.txt: 0 of 3397 warnings).
$TcErrors = @('CS0435','CS0436','CS0437','CS0438')
# M1 B1 review round 5 (finding "the CS0436 build error can be switched off by a #pragma"; D-M1-30): Roslyn still honours
# `#pragma warning disable` for a diagnostic whose default severity is Warning even when the options raise it to Error.
# The options therefore report suppressed diagnostics too (WithReportSuppressedDiagnostics; they keep IsSuppressed = true
# and do not fail the emit), and build.ps1 and Build-ParityRef.ps1's R-opt child fail on any CS0435-CS0438, suppressed
# or not, and on any `#pragma warning disable` that is bare or names one of them (build/deny-list.tsv rows
# type-conflict-diagnostic and type-conflict-pragma; Get-TcTypeConflictHits below). Callers that count or print
# diagnostics skip the suppressed ones (diagnostics.txt is unchanged by this option).
# Source files that are never compiled (repo-relative, '/' separators, -like patterns): build/build.ps1 skips them and
# build/gates/G6.ps1 does not scan them (M1 B1 review finding: G6 kept its own copy of the defines and of this list).
$TcSourceExcludes = @('legacy/ProtocolReplay.Tests/*','legacy/API/*','legacy/obj/*','legacy/bin/*')
$TcRDbgCompilerOptions = @('/nowarn:1701')

function Get-TcSha256File([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }
function Get-TcSha256Text([string]$s) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($s))) }

# Checks the pinned toolchain (build/toolchain.tsv): pwsh version, the two Roslyn files, the pwsh reference pack; loads
# Roslyn. Returns pwshVersion, roslyn (file version and SHA-256 per file), refPackFiles, refPackHash. Throws on a mismatch.
function Assert-TcToolchain([Parameter(Mandatory)][string]$BuildDir) {
  $tool = @{}
  foreach ($l in [IO.File]::ReadAllLines((Join-Path $BuildDir 'toolchain.tsv'))) {
    if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }; $c = $l.Split("`t"); $tool[$c[0]] = $c[1]
  }
  $pwshVersion = $PSVersionTable.PSVersion.ToString()
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7 (Windows PowerShell 5.1 cannot load this Roslyn)' }
  if ($pwshVersion -ne $tool['pwsh.version']) { throw "pwsh $pwshVersion found, $($tool['pwsh.version']) required" }
  $roslyn = [ordered]@{}
  foreach ($n in 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll') {
    $p = Join-Path $PSHOME $n
    if (-not (Test-Path -LiteralPath $p)) { throw "missing $p" }
    $fv = [Diagnostics.FileVersionInfo]::GetVersionInfo($p).FileVersion; $h = Get-TcSha256File $p
    if ($fv -ne $tool["roslyn.$n.fileversion"]) { throw "$n file version $fv, $($tool["roslyn.$n.fileversion"]) required" }
    if ($h -ne $tool["roslyn.$n.sha256"]) { throw "$n SHA-256 $h does not match the pin" }
    $roslyn[$n] = [ordered]@{ fileVersion = $fv; sha256 = $h }
  }
  Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
  Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
  $loadedCs = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation].Assembly.Location
  if ((Get-TcSha256File $loadedCs) -ne $tool['roslyn.Microsoft.CodeAnalysis.CSharp.dll.sha256']) { throw "loaded Roslyn $loadedCs is not the pinned file" }
  $refPackFiles = @(Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter *.dll -File)
  $refPackLines = [string[]]@($refPackFiles | ForEach-Object { "$($_.Name.ToLowerInvariant())`t$(Get-TcSha256File $_.FullName)" })
  [Array]::Sort($refPackLines, [StringComparer]::Ordinal)
  $refPackHash = Get-TcSha256Text (($refPackLines -join "`n") + "`n")
  if ($refPackFiles.Count -ne [int]$tool['pwsh.ref.count'] -or $refPackHash -ne $tool['pwsh.ref.sha256']) {
    throw "pwsh reference pack differs from the pin (count $($refPackFiles.Count), hash $refPackHash)"
  }
  [ordered]@{ pwshVersion = $pwshVersion; roslyn = $roslyn; refPackFiles = $refPackFiles; refPackHash = $refPackHash }
}

# TC parse options: C# 14, no documentation mode, the release defines.
function New-TcParseOptions {
  $parse = [Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Default
  if (-not [Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts]::TryParse($TcLanguageVersion, [ref]$parse)) { throw "C# $TcLanguageVersion not supported by this Roslyn" }
  [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new($parse, [Microsoft.CodeAnalysis.DocumentationMode]::None,
    [Microsoft.CodeAnalysis.SourceCodeKind]::Regular, [string[]]$TcDefines)
}

# TC compilation options: DLL, Release + DebugPlusMode (release-debug-plus), x64, nullable enable, the release's
# suppressed diagnostics, deterministic, no unsafe code.
function New-TcCompilationOptions {
  $diagOpts = New-Object 'System.Collections.Generic.Dictionary[string,Microsoft.CodeAnalysis.ReportDiagnostic]'
  foreach ($id in $TcSuppressed) { $diagOpts[$id] = [Microsoft.CodeAnalysis.ReportDiagnostic]::Suppress }
  foreach ($id in $TcErrors) { $diagOpts[$id] = [Microsoft.CodeAnalysis.ReportDiagnostic]::Error }
  $co = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
  $co = $co.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithPlatform([Microsoft.CodeAnalysis.Platform]::X64).
    WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable).WithSpecificDiagnosticOptions($diagOpts).
    WithDeterministic($true).WithAllowUnsafe($false).WithReportSuppressedDiagnostics($true)
  # The release PDB records optimization=release-debug-plus (Debug configuration with Optimize=true). DebugPlusMode is an
  # internal Roslyn option; set it through reflection so the IL matches that mode.
  $bf = [Reflection.BindingFlags]'Instance,NonPublic,Public'
  $wdp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions].GetMethod('WithDebugPlusMode', $bf)
  if (-not $wdp) { throw 'WithDebugPlusMode not found in this Roslyn' }
  $co = $wdp.Invoke($co, @($true))
  if (-not $co.GetType().GetProperty('DebugPlusMode', $bf).GetValue($co)) { throw 'DebugPlusMode did not take effect' }
  $co
}

# M1 B1 review round 5 (D-M1-30): the scope-"all" rows of build/deny-list.tsv on a compilation's syntax trees and its
# emit diagnostics (build/lib/PartsPass.cs DenyList.TypeConflicts must be loaded). Returns the hit lines (none = clean).
# The rows themselves are checked by DenyList.Validate (build.ps1 reads build/deny-list.tsv on every build).
function Get-TcTypeConflictHits($Trees, $Diagnostics) {
  , [string[]]@([TwinCells.Build.DenyList]::TypeConflicts([Microsoft.CodeAnalysis.SyntaxTree[]]@($Trees), [Microsoft.CodeAnalysis.Diagnostic[]]@($Diagnostics)))
}

# TC emit options: portable PDB named <PdbName>, high-entropy VA.
function New-TcEmitOptions([Parameter(Mandatory)][string]$PdbName) {
  [Microsoft.CodeAnalysis.Emit.EmitOptions]::new().WithDebugInformationFormat([Microsoft.CodeAnalysis.Emit.DebugInformationFormat]::PortablePdb).
    WithPdbFilePath($PdbName).WithHighEntropyVirtualAddressSpace($true)
}

# Metadata references in the build's order: the pwsh reference pack sorted by name, then the given paths in order, then
# the given in-memory images (byte[]) in order. Returns the List itself (not enumerated).
function New-TcReferences($RefPackFiles, [string[]]$Paths = @(), [object[]]$Images = @()) {
  $mrefs = New-Object System.Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]
  foreach ($f in ($RefPackFiles | Sort-Object Name)) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)) }
  foreach ($p in $Paths) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($p)) }
  foreach ($b in $Images) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromImage([byte[]]$b)) }
  , $mrefs
}

# R-dbg options (VERIFIED by spike S-IF1, M1 B1b: with them the 183 Alpha2 sources give CoopPack 3D0A5880 and the two
# worker sources give 3D574B49, method by method through ILTool). What Add-Type -CompilerOptions '/nowarn:1701' does
# (Microsoft.PowerShell.Commands.Utility 7.6.9 AddTypeCommand.SourceCodeProcessing/ParseCompilerOption, read with
# ILTool): CSharpCommandLineParser.Default.Parse(options, <current location>, $PSHOME, null); its ParseOptions (C# 14,
# the parser's Default), its CompilationOptions as a DLL with GeneralDiagnosticOption Error (Add-Type without
# -IgnoreWarnings), its EmitOptions; parser errors CS2008/CS1562 ignored. Plus deterministic output (Add-Type itself is
# not deterministic; MVID and time stamp are not part of the IL comparison). Returns @{ Parse; Compilation; Emit;
# LanguageVersion }.
function New-TcRDbgOptions([Parameter(Mandatory)][string]$BaseDirectory) {
  $parser = [Microsoft.CodeAnalysis.CSharp.CSharpCommandLineParser]::Default
  $m = $parser.GetType().GetMethod('Parse', [Type[]]@([Collections.Generic.IEnumerable[string]], [string], [string], [string]))
  if (-not $m) { throw 'CSharpCommandLineParser.Parse(IEnumerable<string>, string, string, string) not found' }
  $a = $m.Invoke($parser, @([Collections.Generic.IEnumerable[string]][string[]]$TcRDbgCompilerOptions, $BaseDirectory, $PSHOME, $null))
  # Like Add-Type, ignore the two parser complaints about the missing source and output files (CS2008, CS1562).
  $errs = @($a.Errors | Where-Object { $_.Id -ne 'CS2008' -and $_.Id -ne 'CS1562' -and $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error })
  if ($errs.Count -gt 0) { throw "R-dbg options: $($errs -join '; ')" }
  $co = $a.CompilationOptions.WithOutputKind([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).
    WithGeneralDiagnosticOption([Microsoft.CodeAnalysis.ReportDiagnostic]::Error).WithDeterministic($true)
  [ordered]@{ Parse = $a.ParseOptions; Compilation = $co; Emit = $a.EmitOptions; LanguageVersion = [string]$a.ParseOptions.LanguageVersion }
}
