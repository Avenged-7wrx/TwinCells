[CmdletBinding()]
param(
  # References to make (each cached by input hash under -CacheRoot):
  #   ropt     R-opt, the G-PARITY reference: SRC compiled with the TwinCells options of build/lib/CompileOptions.ps1
  #            (C# 14, release-debug-plus, x64, nullable enable, the TwinCells defines and suppressions, deterministic,
  #            /_/ paths) against the pwsh reference pack, the DCCM 35.13.5 set of refs-manifest.tsv (GameProxy
  #            retargeted, AD9421B0), the frozen M0 TwinCells.dll 2494E048 in the place of the base, and the worker
  #            3D574B49; no global usings. Also writes type-origin.tsv (type -> parts/NN-X | pack) and parts.tsv.
  #   rdbg     R-dbg, the anchor of spike S-IF1: SRC compiled through the Roslyn API with New-TcRDbgOptions (the options
  #            CSharpCommandLineParser.Default gives for Add-Type's '/nowarn:1701', warnings as errors as Add-Type does,
  #            deterministic) against Add-Type's effective reference list, then the Cecil rename of Build-Pack.
  #   addtype  S-IF1a: an Add-Type replica of Build-Pack's Invoke-Compile (Add-Type -Path <183> -ReferencedAssemblies
  #            <Build-Pack order> -CompilerOptions '/nowarn:1701', then the Cecil rename), in a fresh child pwsh.
  #   worker   S-IF1c: the two worker sources of 3D574B49 in their Build.ps1 order with New-TcRDbgOptions against the
  #            reference list its Build.ps1 gave Add-Type, then its Cecil rename (CoopSteamInviteWorker 0.1.0.0).
  # (pwsh -File passes 'a,b' as one string: a comma-separated list is accepted.)
  [string[]]$Make = @('ropt'),
  # Spike S-IF1: makes addtype, rdbg and worker (plus -Make) and compares them through the unchanged ILTool
  # (build/gates/ILCompare.psm1, raw dumps) with CoopPack 3D0A5880 and the worker 3D574B49. Needs -ReportDir.
  [switch]$SIF1,
  # Cache folder (outside the repo). Default: build/local.json ParityCache.
  [string]$CacheRoot,
  # The Alpha2 pack build folder (artifacts/build-becb85fd...: manifest.json, source/, CoopPack.dll,
  # CoopSteamInviteWorker.dll). Default: build/local.json ParityPackBuild.
  [string]$PackBuild,
  # The worker's own build sources (steam-invites Alpha2 verification files). Needed for 'worker'.
  # Default: build/local.json ParityWorkerSource.
  [string]$WorkerSource,
  # DCCM 35.13.5 host DLLs + runtime GameProxy.dll + Mono.Cecil.dll. Default: build/local.json RefDir.
  [string]$RefDir,
  # DeadCellsMultiplayerMod 0.5.1 release (378BE6B0). Default: build/local.json ReleaseDll.
  [string]$ReleaseDll,
  # The frozen M0 TwinCells.dll (m0b-fixes, 2494E048, read-only). Default: build/local.json ParityBase.
  [string]$BaseDll,
  # -SIF1: folder for the dumps and the report (must not exist or be empty).
  [string]$ReportDir,
  # Writes a JSON summary (paths, hashes, cache hits, S-IF1 verdicts) to this file.
  [string]$ResultJson,
  # Ignore cache hits (the new result replaces the cached one only if it is byte-identical; else the build fails).
  [switch]$Rebuild,
  # Internal: run one compilation in this (child) process from a spec file written by the parent.
  [string]$ChildSpec
)
# Build-ParityRef (migration design gate G-PARITY, infra.md 4.2; M1 B1b). Builds the parity references R-opt and R-dbg
# from the 183 sources compiled into CoopPack 3D0A5880 (the pack build's manifest.json compileOrder, every file
# SHA-256 checked against that manifest), and runs spike S-IF1. Re-implements Build-Pack's compile: it never calls
# Build-Pack.ps1 or its Assert-Toolchain (which resolve the audit pair through parts.json), and refuses any input path
# inside Fixture-Audit-Host or Fixture-Audit-Client. Every compilation runs in a fresh child pwsh (the pinned
# 7.6.9, build/toolchain.tsv); outputs go to <CacheRoot>/<kind>-<key>/, where key = SHA-256 of every input (script,
# CompileOptions.ps1, toolchain, each source, each reference, options, rename). Nothing is written to the repository.
# Offline: no game, no install, no save. Exit code 0 = done (and S-IF1 PASS with -SIF1), 1 = S-IF1 FAIL, 2 = error.
$ErrorActionPreference = 'Stop'
$GateDir = $PSScriptRoot
$BuildDir = Split-Path $GateDir -Parent
. (Join-Path $BuildDir 'lib\CompileOptions.ps1')

$Pins = [ordered]@{
  PackManifest = 'C3DD0D0146A0875028AC08B48386ED7F5B0A690E13419A29BAEE010087B4CA75'
  PackDll = '3D0A58807946E01A8E68683905EF96A7757185470476AFA5550FB09F6F58C2D1'
  PackRefSet = '956CFC07425B0BAA9AEB5F98FDAF8BC3E1A289C65F61E04195CB9A381F87B78A'
  Worker = '3D574B4977FD91F2DE7CC3292254678CAABA874BC0A646A5CC05C7BD16DF2C8B'
  Release = '378BE6B0B8517A2C2F50A7A95DD240A4F9026F34AE0FDE1A40576D0E77520D28'
  Base = '2494E048895EEEE632BB2C5B8935BD8DBBEADB1C7C7EC1C481242659A082554A'
}
# The worker's two sources in its Build.ps1 order (steam-invites build-29b14, Build.ps1:11), with their SHA-256.
$WorkerSources = [ordered]@{
  'SteamPresenceReliability.cs' = '9DD783DA26E27D99785FFE5F337E3F55AE9C08AA87FB1D881E054A99CD9287CF'
  'SteamInviteRuntime.cs' = '4C6632FEE888B5B4FD4FD68B8D0E44B10B86A6117211EEE6DD02313211F62A0B'
}
$PackRename = [ordered]@{ name = 'CoopPack'; version = '0.1.0.0'; module = 'CoopPack.dll' }
$WorkerRename = [ordered]@{ name = 'CoopSteamInviteWorker'; version = '0.1.0.0'; module = 'CoopSteamInviteWorker.dll' }
# M1 B1 review round 3 (finding "Build-ParityRef reports R-dbg options from its own constant"): the one option list of
# build/lib/CompileOptions.ps1 ($TcRDbgCompilerOptions, which New-TcRDbgOptions parses), so the addtype replica, the
# result.json text, the manifest check and the S-IF1 line show what R-dbg and the worker were compiled with
$AddTypeOptions = [string]::Join(' ', [string[]]$TcRDbgCompilerOptions)
if (-not $AddTypeOptions) { throw 'Build-ParityRef: $TcRDbgCompilerOptions (build/lib/CompileOptions.ps1) is empty' }

function Fail([string]$m) { throw "Build-ParityRef: $m" }
function ShaFile([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }
function ShaText([string]$s) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.UTF8Encoding]::new($false).GetBytes($s))) }
function ShaTextFile([string]$p) { ShaText (([IO.File]::ReadAllText($p)) -replace "`r`n", "`n") }
function Assert-NotAudit([string]$p) { if ($p -match '-Audit-(Host|Client)') { Fail "audit pair path refused: $p" } }
function Write-Json($obj, [string]$path) { [IO.File]::WriteAllText($path, ($obj | ConvertTo-Json -Depth 8) + "`n", [Text.UTF8Encoding]::new($false)) }

# =====================================================================================================================
# Child: one compilation (fresh process).
# =====================================================================================================================
if ($ChildSpec) {
  try {
    $spec = Get-Content -Raw -LiteralPath $ChildSpec | ConvertFrom-Json
    $tc = Assert-TcToolchain -BuildDir $BuildDir
    $out = [string]$spec.outDir
    $result = [ordered]@{ kind = $spec.kind }
    function Invoke-CecilRename([string]$compiled, $rename, [string]$cecil) {
      if (-not ('Mono.Cecil.AssemblyDefinition' -as [type])) { Add-Type -Path $cecil }
      $dll = Join-Path $out $rename.module
      $a = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($compiled)
      try { $a.Name.Name = $rename.name; $a.Name.Version = [Version]$rename.version; $a.MainModule.Name = $rename.module; $a.Write($dll) } finally { $a.Dispose() }
      Remove-Item -LiteralPath $compiled -Force
      $dll
    }
    # Add-Type's effective reference list for -ReferencedAssemblies (Microsoft.PowerShell.Commands.Utility 7.6.9,
    # AddTypeCommand.GetPortableExecutableReferences, read with ILTool): first its two auto references, then every
    # given path in order except the file names it ignores. Read from the cmdlet by reflection, not assumed.
    function Get-AddTypeEffectiveRefs([string[]]$given) {
      $t = [Microsoft.PowerShell.Commands.AddTypeCommand]; $bf = [Reflection.BindingFlags]'Static,NonPublic'
      $autoM = $t.GetMethod('InitAutoIncludedRefAssemblies', $bf); $ignM = $t.GetMethod('InitRefAssemblyNamesToIgnore', $bf)
      if (-not $autoM -or -not $ignM) { throw 'AddTypeCommand.InitAutoIncludedRefAssemblies / InitRefAssemblyNamesToIgnore not found' }
      $auto = @($autoM.Invoke($null, @()) | ForEach-Object { $_.FilePath })
      $ign = $ignM.Invoke($null, @())
      $list = [Collections.Generic.List[string]]::new(); foreach ($a in $auto) { $list.Add($a) }
      $skipped = [Collections.Generic.List[string]]::new()
      foreach ($g in $given) { if ($ign.Contains([IO.Path]::GetFileName($g))) { $skipped.Add([IO.Path]::GetFileName($g)) } else { $list.Add($g) } }
      @{ refs = $list.ToArray(); auto = $auto; ignored = @($ign); skipped = $skipped.ToArray() }
    }
    function Read-SourceTree([string]$path, [string]$treePath, $parseOptions, [int]$checksum) {
      $fs = [IO.File]::OpenRead($path)
      try { $txt = [Microsoft.CodeAnalysis.Text.SourceText]::From($fs, $null, [Microsoft.CodeAnalysis.Text.SourceHashAlgorithm]$checksum, $false, $false) } finally { $fs.Dispose() }
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($txt, $parseOptions, $treePath, [Threading.CancellationToken]::None)
    }
    function Get-Errors($diags) { @($diags | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error }) }

    switch ($spec.kind) {
      'addtype' {
        # Build-Pack.ps1 Invoke-Compile, verbatim apart from the paths: Add-Type of every source with the reference list
        # and the compiler options, output to a file, then the Cecil rename.
        Set-Location -LiteralPath $out
        $compiled = Join-Path $out 'CoopPack.compiled.dll'
        Add-Type -Path ([string[]]$spec.sources.path) -ReferencedAssemblies ([string[]]$spec.refs) -OutputAssembly $compiled -CompilerOptions $AddTypeOptions
        $eff = Get-AddTypeEffectiveRefs ([string[]]$spec.refs)
        $result.addTypeAutoRefs = $eff.auto; $result.addTypeIgnored = $eff.ignored; $result.addTypeSkipped = $eff.skipped
        $dll = Invoke-CecilRename $compiled $spec.rename ([string]$spec.cecil)
      }
      { $_ -eq 'rdbg' -or $_ -eq 'worker' } {
        $rd = New-TcRDbgOptions -BaseDirectory $out
        $co = $rd.Compilation
        $trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
        # Add-Type reads each file with SourceText.From(stream, null, Sha1, false, false) and the resolved path.
        foreach ($s in $spec.sources) { $trees.Add((Read-SourceTree ([string]$s.path) ([string]$s.path) $rd.Parse 1)) }
        $eff = Get-AddTypeEffectiveRefs ([string[]]$spec.refs)
        $mrefs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
        foreach ($r in $eff.refs) { $mrefs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r)) }
        $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($spec.rename.name, $trees, $mrefs, $co)
        $compiled = Join-Path $out ($spec.rename.name + '.compiled.dll')
        $fs = [IO.File]::Create($compiled)
        try { $er = $comp.Emit($fs, $null, $null, $null, $null, $rd.Emit, $null, $null, $null, $null, [Threading.CancellationToken]::None) } finally { $fs.Dispose() }
        $errs = Get-Errors $er.Diagnostics
        $result.diagnostics = @($er.Diagnostics | Where-Object { $_.Severity -ne [Microsoft.CodeAnalysis.DiagnosticSeverity]::Hidden } | Select-Object -First 50 | ForEach-Object { $_.ToString() })
        if (-not $er.Success) { throw "compile failed ($($errs.Count) errors): $(($errs | Select-Object -First 5 | ForEach-Object { $_.ToString() }) -join ' | ')" }
        $result.languageVersion = [string]$rd.Parse.LanguageVersion
        $result.specifiedLanguageVersion = [string]$rd.Parse.SpecifiedLanguageVersion
        $result.options = "CSharpCommandLineParser.Default.Parse('$AddTypeOptions'): optimization=$($co.OptimizationLevel) platform=$($co.Platform) nullable=$($co.NullableContextOptions) unsafe=$($co.AllowUnsafe) checked=$($co.CheckOverflow) warningLevel=$($co.WarningLevel) general=$($co.GeneralDiagnosticOption) deterministic=$($co.Deterministic) defines=[$($rd.Parse.PreprocessorSymbolNames -join ',')] highEntropyVA=$($rd.Emit.HighEntropyVirtualAddressSpace)"
        $result.addTypeAutoRefs = $eff.auto; $result.addTypeIgnored = $eff.ignored; $result.addTypeSkipped = $eff.skipped
        $result.references = $eff.refs.Count
        $dll = Invoke-CecilRename $compiled $spec.rename ([string]$spec.cecil)
      }
      'ropt' {
        $po = New-TcParseOptions; $co = New-TcCompilationOptions; $eo = New-TcEmitOptions -PdbName 'CoopPack.pdb'
        $trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
        # As build.ps1 reads its sources (SourceText.From(stream, null, Sha256, true, true)), under the TwinCells layout.
        foreach ($s in $spec.sources) { $trees.Add((Read-SourceTree ([string]$s.path) ($TcMapPrefix + [string]$s.mapped) $po 2)) }
        $gp = Join-Path $out 'GameProxy.dll'
        & (Join-Path $BuildDir 'retarget-gameproxy.ps1') -In ([string]$spec.gameProxyRuntime) -Out $gp | Out-Null
        if ((ShaFile $gp) -ne [string]$spec.gameProxyCompileSha256) { throw "retargeted GameProxy is $(ShaFile $gp), expected $($spec.gameProxyCompileSha256)" }
        $paths = @($spec.refs | ForEach-Object { if ($_ -ceq '<GameProxy>') { $gp } else { [string]$_ } })
        $mrefs = New-TcReferences $tc.refPackFiles ([string[]]$paths)
        $comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('CoopPack', $trees, $mrefs, $co)
        $peMs = [IO.MemoryStream]::new(); $pdbMs = [IO.MemoryStream]::new()
        $er = $comp.Emit($peMs, $pdbMs, $null, $null, $null, $eo, $null, $null, $null, $null, [Threading.CancellationToken]::None)
        # M1 B1 review round 5 (D-M1-30; build/deny-list.tsv rows type-conflict-diagnostic and type-conflict-pragma): a
        # CS0435-CS0438, reported or suppressed, or a bare `#pragma warning disable` or one naming them fails R-opt (and every
        # end-to-end mutant compiled through this child); SRC has none
        $ppPath0 = Join-Path $BuildDir 'lib\PartsPass.cs'
        if (-not ('TwinCells.Build.DenyList' -as [type])) {
          Add-Type -Path $ppPath0 -CompilerOptions '/nowarn:1701' -ReferencedAssemblies @(
            (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'),
            'netstandard', 'System.Runtime', 'System.Collections', 'System.Collections.Immutable', 'System.Linq', 'System.Security.Cryptography')
        }
        $tcHits = Get-TcTypeConflictHits $trees $er.Diagnostics
        if ($tcHits.Count -gt 0) { throw "R-opt deny list: $($tcHits.Count) type-conflict hit(s): $(($tcHits | Select-Object -First 5) -join ' | ')" }
        $errs = @(Get-Errors $er.Diagnostics | Where-Object { -not $_.IsSuppressed })
        $warns = @($er.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Warning -and -not $_.IsSuppressed })
        # sorted (ordinal): the concurrent compile reports diagnostics in a varying order (M1 B1 review round 3); suppressed
        # diagnostics (reported since review round 5, checked above) are not listed
        $diagLines = [Collections.Generic.List[string]]::new()
        foreach ($d in $er.Diagnostics) { if ($d.Severity -ne [Microsoft.CodeAnalysis.DiagnosticSeverity]::Hidden -and -not $d.IsSuppressed) { $diagLines.Add($d.ToString()) } }
        $diagLines.Sort([StringComparer]::Ordinal)
        [IO.File]::WriteAllLines((Join-Path $out 'diagnostics.txt'), [string[]](@($diagLines) + "end: errors=$($errs.Count) warnings=$($warns.Count)"))
        if (-not $er.Success) { throw "R-opt compile failed ($($errs.Count) errors): $(($errs | Select-Object -First 5 | ForEach-Object { $_.ToString() }) -join ' | ')" }
        $dll = Join-Path $out 'CoopPack.ropt.dll'
        [IO.File]::WriteAllBytes($dll, $peMs.ToArray())
        Remove-Item -LiteralPath $gp -Force
        # type-origin.tsv of R-opt, with the build's own type naming (build/lib/PartsPass.cs BuildFacts.TypeOrigins).
        $ppPath = Join-Path $BuildDir 'lib\PartsPass.cs'
        if (-not ('TwinCells.Build.BuildFacts' -as [type])) {
          Add-Type -Path $ppPath -CompilerOptions '/nowarn:1701' -ReferencedAssemblies @(
            (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'),
            'netstandard', 'System.Runtime', 'System.Collections', 'System.Collections.Immutable', 'System.Linq', 'System.Security.Cryptography')
        }
        $tl = @([TwinCells.Build.BuildFacts]::TypeOrigins($comp, $TcMapPrefix) | ForEach-Object { $c = $_.Split("`t"); $o = if ($c[1] -ceq 'generated') { 'pack' } else { $c[1] }; "$($c[0])`t$o" })
        [IO.File]::WriteAllText((Join-Path $out 'type-origin.tsv'), ((@('# type<TAB>origin of R-opt (parts/NN-X = an Alpha2 part, pack = the pack runtime and its generated tables). Build-ParityRef.ps1.') + $tl) -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
        # type-files.tsv: declared type -> its source files (mapped paths, '+'-joined), for G-PARITY's DROP check against
        # the 'deleted' rows of parts/order.tsv. Same type naming (PartsPass TypeKey, read by reflection).
        $tk = [TwinCells.Build.BuildFacts].Assembly.GetType('TwinCells.Build.Pass', $true).GetMethod('TypeKey', [Reflection.BindingFlags]'Static,NonPublic,Public')
        $tf = [Collections.Generic.List[string]]::new()
        # Roslyn's public model implements these interface members explicitly: call them through the interfaces.
        $getNs = [Microsoft.CodeAnalysis.INamespaceSymbol].GetMethod('GetNamespaceMembers', [Type[]]@())
        $getTypes = [Microsoft.CodeAnalysis.INamespaceOrTypeSymbol].GetMethod('GetTypeMembers', [Type[]]@())
        $declRefs = [Microsoft.CodeAnalysis.ISymbol].GetProperty('DeclaringSyntaxReferences')
        $stack = [Collections.Generic.Stack[object]]::new(); $stack.Push($comp.Assembly.GlobalNamespace)
        while ($stack.Count -gt 0) {
          $ns = $stack.Pop()
          if ($ns -is [Microsoft.CodeAnalysis.INamespaceSymbol]) { foreach ($c in $getNs.Invoke($ns, @())) { $stack.Push($c) } }
          foreach ($t in $getTypes.Invoke($ns, @())) {
            $files = @($declRefs.GetValue($t) | ForEach-Object { $_.SyntaxTree.FilePath.Substring($TcMapPrefix.Length) } | Sort-Object -Unique)
            $tf.Add("$($tk.Invoke($null, @($t)))`t$($files -join '+')"); $stack.Push($t)
          }
        }
        $tfa = $tf.ToArray(); [Array]::Sort($tfa, [StringComparer]::Ordinal)
        [IO.File]::WriteAllText((Join-Path $out 'type-files.tsv'), ((@('# type<TAB>declaring files of R-opt (mapped paths). Build-ParityRef.ps1.') + $tfa) -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $out 'parts.tsv'), ((@('# folder<TAB>Alpha2 part name (parts.json order). Build-ParityRef.ps1.') + @($spec.parts | ForEach-Object { "$($_.folder)`t$($_.name)" })) -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
        # review round 2: G-PARITY reads these three files from the cache; their hashes are checked on every cache hit
        $result.files = [ordered]@{}
        foreach ($f in 'type-origin.tsv', 'type-files.tsv', 'parts.tsv') { $result.files[$f] = ShaFile (Join-Path $out $f) }
        $result.languageVersion = [string]$po.LanguageVersion
        $result.options = "TwinCells (CompileOptions.ps1): optimization=$($co.OptimizationLevel) debugPlus=true platform=$($co.Platform) nullable=$($co.NullableContextOptions) deterministic=$($co.Deterministic) defines=$($TcDefines.Count) suppressed=[$($TcSuppressed -join ',')] pathMap=$TcMapPrefix globalUsings=none"
        $result.references = $mrefs.Count; $result.errors = $errs.Count; $result.warnings = $warns.Count
        $result.types = $tl.Count
      }
      default { throw "unknown kind $($spec.kind)" }
    }
    $result.dll = [IO.Path]::GetFileName($dll); $result.sha256 = ShaFile $dll
    Write-Json $result (Join-Path $out 'result.json')
    exit 0
  } catch { Write-Host "Build-ParityRef child ERROR: $($_.Exception.Message)"; exit 2 }
}

# =====================================================================================================================
# Parent
# =====================================================================================================================
try {
  if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'run with pwsh 7' }
  $tc = Assert-TcToolchain -BuildDir $BuildDir
  $local = @{}
  $lj = Join-Path $BuildDir 'local.json'
  if (Test-Path -LiteralPath $lj) { (Get-Content -Raw -LiteralPath $lj | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $local[$_.Name] = [string]$_.Value } }
  function Pick([string]$v, [string]$key) { if ($v) { return $v }; if ($local.ContainsKey($key) -and $local[$key]) { return $local[$key] }; return $null }
  $CacheRoot = Pick $CacheRoot 'ParityCache'; $PackBuild = Pick $PackBuild 'ParityPackBuild'; $WorkerSource = Pick $WorkerSource 'ParityWorkerSource'
  $RefDir = Pick $RefDir 'RefDir'; $ReleaseDll = Pick $ReleaseDll 'ReleaseDll'; $BaseDll = Pick $BaseDll 'ParityBase'
  $Make = @($Make | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
  foreach ($k in $Make) { if (@('ropt', 'rdbg', 'addtype', 'worker') -cnotcontains $k) { throw "-Make: unknown reference '$k' (ropt, rdbg, addtype, worker)" } }
  if ($SIF1) { $Make = @(@($Make) + @('addtype', 'rdbg', 'worker') | Select-Object -Unique) }
  foreach ($n in 'CacheRoot', 'PackBuild', 'RefDir', 'ReleaseDll') { if (-not (Get-Variable -Name $n -ValueOnly)) { throw "-$n (or its build/local.json key) is required" } }
  if ($Make -contains 'ropt' -and -not $BaseDll) { throw '-BaseDll (or build/local.json ParityBase) is required for ropt' }
  if ($Make -contains 'worker' -and -not $WorkerSource) { throw '-WorkerSource (or build/local.json ParityWorkerSource) is required for worker' }
  if ($SIF1 -and -not $ReportDir) { throw '-SIF1 needs -ReportDir' }
  $CacheRoot = [IO.Path]::GetFullPath($CacheRoot); $PackBuild = [IO.Path]::GetFullPath($PackBuild); $RefDir = [IO.Path]::GetFullPath($RefDir)
  $ReleaseDll = [IO.Path]::GetFullPath($ReleaseDll)
  if ($BaseDll) { $BaseDll = [IO.Path]::GetFullPath($BaseDll) }
  if ($WorkerSource) { $WorkerSource = [IO.Path]::GetFullPath($WorkerSource) }
  foreach ($p in @($CacheRoot, $PackBuild, $RefDir, $ReleaseDll, $BaseDll, $WorkerSource, $ReportDir, $ResultJson)) { if ($p) { Assert-NotAudit $p } }
  $repoRoot = [IO.Path]::GetFullPath((Join-Path $BuildDir '..')).TrimEnd('\') + '\'
  if (($CacheRoot.TrimEnd('\') + '\').StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "the cache must be outside the repository: $CacheRoot" }

  # ---------- pinned inputs ----------
  $manifestPath = Join-Path $PackBuild 'manifest.json'
  if ((ShaFile $manifestPath) -ne $Pins.PackManifest) { throw "pack manifest.json SHA-256 is $(ShaFile $manifestPath), expected $($Pins.PackManifest)" }
  $man = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
  if ($man.sha256 -ne $Pins.PackDll -or $man.workerSha256 -ne $Pins.Worker -or $man.references.base -ne $Pins.Release -or $man.compilerOptions -cne $AddTypeOptions) { throw 'pack manifest.json does not describe CoopPack 3D0A5880' }
  $packDll = Join-Path $PackBuild 'CoopPack.dll'; if ((ShaFile $packDll) -ne $Pins.PackDll) { throw "CoopPack.dll is not 3D0A5880" }
  $workerDll = Join-Path $PackBuild 'CoopSteamInviteWorker.dll'; if ((ShaFile $workerDll) -ne $Pins.Worker) { throw 'CoopSteamInviteWorker.dll is not 3D574B49' }
  if ((ShaFile $ReleaseDll) -ne $Pins.Release) { throw "release DLL is $(ShaFile $ReleaseDll), expected 378BE6B0" }
  if ($BaseDll -and (ShaFile $BaseDll) -ne $Pins.Base) { throw "base TwinCells.dll is $(ShaFile $BaseDll), expected the frozen M0 m0b-fixes build $($Pins.Base)" }
  # The pack's own pin of the pwsh reference pack (parts.json compiler.refSetSha256, Build-Pack format).
  $rn = [string[]]@(Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll' | ForEach-Object Name); [Array]::Sort($rn, [StringComparer]::Ordinal)
  $rs = [Text.StringBuilder]::new(); foreach ($n in $rn) { [void]$rs.Append("${n}:$(ShaFile (Join-Path $PSHOME "ref\$n"))`n") }
  if ((ShaText $rs.ToString()) -ne $Pins.PackRefSet -or $man.refSetSha256 -ne $Pins.PackRefSet) { throw 'pwsh reference pack differs from the pack pin 956CFC07' }
  if ($man.psVersion -ne $tc.pwshVersion -or $man.codeAnalysisFileVersion -ne $tc.roslyn['Microsoft.CodeAnalysis.CSharp.dll'].fileVersion) { throw 'the pack was compiled by another pwsh/Roslyn than the pinned toolchain' }
  # Host references: the 39 DLLs named in the manifest, from RefDir by name (RefDir also holds GameProxy.dll), pinned.
  $hostRefs = @(foreach ($h in $man.references.host) { $p = Join-Path $RefDir $h.name; if ((ShaFile $p) -ne $h.sha256) { throw "host reference $($h.name) differs from the pack pin" }; [ordered]@{ name = $h.name; path = $p; sha256 = $h.sha256 } })
  if ($hostRefs.Count -ne 39) { throw "expected 39 host references, the manifest names $($hostRefs.Count)" }
  $gpRuntime = Join-Path $RefDir 'GameProxy.dll'; if ((ShaFile $gpRuntime) -ne $man.references.gameProxy) { throw 'RefDir GameProxy.dll is not the pack pin 2A1803BA' }
  $cecil = Join-Path $RefDir 'Mono.Cecil.dll'; $cecilSha = ShaFile $cecil
  if ($cecilSha -ne (@($man.references.host | Where-Object name -eq 'Mono.Cecil.dll')[0].sha256)) { throw 'Mono.Cecil.dll differs from the pack pin' }
  $refPackOrder = @(Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll' | ForEach-Object FullName)   # Build-Pack's order
  # SRC: the 183 files of compileOrder, each checked against the manifest (patched hash where a pack edit applied).
  $expect = @{}
  foreach ($p in $man.parts) { foreach ($s in $p.sources) { $expect["source/$($p.name)/$($s.name)"] = $(if ($s.patchedSha256) { $s.patchedSha256 } else { $s.sha256 }) } }
  foreach ($s in $man.packRuntime) { $expect["source/pack/$($s.name)"] = $s.sha256 }
  foreach ($s in $man.generated) { $expect["source/pack/$($s.name)"] = $s.sha256 }
  if (-not ('TwinCells.Build.PartsOrder' -as [type])) {
    Add-Type -Path (Join-Path $BuildDir 'lib\PartsPass.cs') -CompilerOptions '/nowarn:1701' -ReferencedAssemblies @(
      (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'),
      'netstandard', 'System.Runtime', 'System.Collections', 'System.Collections.Immutable', 'System.Linq', 'System.Security.Cryptography')
  }
  $folders = [TwinCells.Build.PartsOrder]::Folders
  $partNames = @($man.parts.name)
  if ($partNames.Count -ne 30) { throw "the pack has $($partNames.Count) parts, expected 30" }
  $src = [Collections.Generic.List[object]]::new()
  foreach ($rel in $man.compileOrder) {
    $full = Join-Path $PackBuild $rel
    if (-not $expect.ContainsKey($rel)) { throw "compileOrder entry $rel is not described by the manifest" }
    $h = ShaFile $full; if ($h -ne $expect[$rel]) { throw "SRC $rel is $h, the manifest says $($expect[$rel])" }
    $seg = $rel.Split('/')
    $mapped = if ($seg[1] -ceq 'pack') { "pack/$($seg[2])" } else { $i = [Array]::IndexOf($partNames, $seg[1]); if ($i -lt 0) { throw "unknown part $($seg[1])" }; "parts/$($folders[$i])/$($seg[2])" }
    $src.Add([ordered]@{ rel = $rel; path = $full; sha256 = $h; mapped = $mapped })
  }
  if ($src.Count -ne 183) { throw "compileOrder has $($src.Count) entries, expected 183" }
} catch { Write-Host "Build-ParityRef ERROR: $($_.Exception.Message)"; exit 2 }

# ---------- one reference: spec, cache key, child run ----------
$scriptSha = ShaTextFile $PSCommandPath
$optionsSha = ShaTextFile (Join-Path $BuildDir 'lib\CompileOptions.ps1')
$toolKey = "pwsh=$($tc.pwshVersion)`nroslyn=$($tc.roslyn['Microsoft.CodeAnalysis.dll'].sha256),$($tc.roslyn['Microsoft.CodeAnalysis.CSharp.dll'].sha256)`nrefpack=$($tc.refPackHash)"
function Get-Spec([string]$kind) {
  $spec = [ordered]@{ kind = $kind; cecil = $cecil }
  $keyLines = [Collections.Generic.List[string]]::new()
  $keyLines.Add("kind=$kind"); $keyLines.Add("script=$scriptSha"); $keyLines.Add("compileOptions=$optionsSha"); $keyLines.Add($toolKey)
  switch ($kind) {
    { $_ -eq 'addtype' -or $_ -eq 'rdbg' } {
      # Build-Pack.ps1:86 order: host DLLs, GameProxy, base, $PSHOME\ref\*.dll, worker.
      $refs = @($hostRefs.path) + @($gpRuntime, $ReleaseDll) + $refPackOrder + @($workerDll)
      $spec.sources = @($src | ForEach-Object { [ordered]@{ path = $_.path } }); $spec.refs = $refs; $spec.rename = $PackRename
      foreach ($s in $src) { $keyLines.Add("src $($s.rel) $($s.sha256)") }
      $keyLines.Add("cecil $cecilSha")
    }
    'worker' {
      $wsrc = @(foreach ($n in $WorkerSources.Keys) { $p = Join-Path $WorkerSource $n; if ((ShaFile $p) -ne $WorkerSources[$n]) { throw "worker source $n differs from its pin" }; [ordered]@{ path = $p } })
      # Its Build.ps1:8: the host folder's DLLs (the 39), then $PSHOME\ref\*.dll.
      $refs = @($hostRefs.path) + $refPackOrder
      $spec.sources = $wsrc; $spec.refs = $refs; $spec.rename = $WorkerRename
      foreach ($n in $WorkerSources.Keys) { $keyLines.Add("src $n $($WorkerSources[$n])") }
      $keyLines.Add("cecil $cecilSha")
    }
    'ropt' {
      $rows = @(foreach ($l in [IO.File]::ReadAllLines((Join-Path $BuildDir 'refs-manifest.tsv'))) { if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }; , ($l.Split("`t")) })
      $paths = [Collections.Generic.List[string]]::new()
      # The TwinCells compile rows, then the DCCM host rows (SRC also binds HashlinkNET.Compiler, a host row), in
      # refs-manifest order; GameProxy is the retargeted compile file; then the frozen M0 TwinCells.dll; then the worker.
      foreach ($role in 'compile', 'host') {
        foreach ($r in $rows | Where-Object { $_[1] -eq $role }) {
          if ($r[0] -eq 'GameProxy.dll') { $paths.Add('<GameProxy>'); $keyLines.Add("ref GameProxy.dll $($r[3])"); continue }
          $p = Join-Path $RefDir $r[0]; if ((ShaFile $p) -ne $r[3]) { throw "reference $($r[0]) differs from refs-manifest.tsv" }
          $paths.Add($p); $keyLines.Add("ref $($r[0]) $($r[3])")
        }
      }
      $paths.Add($BaseDll); $keyLines.Add("ref base $($Pins.Base)")
      $paths.Add($workerDll); $keyLines.Add("ref worker $($Pins.Worker)")
      $gpc = @($rows | Where-Object { $_[0] -eq 'GameProxy.dll' -and $_[1] -eq 'compile' })[0][3]
      $spec.sources = @($src | ForEach-Object { [ordered]@{ path = $_.path; mapped = $_.mapped } }); $spec.refs = $paths.ToArray()
      $spec.gameProxyRuntime = $gpRuntime; $spec.gameProxyCompileSha256 = $gpc
      $spec.parts = @(for ($i = 0; $i -lt 30; $i++) { [ordered]@{ folder = $folders[$i]; name = $partNames[$i] } })
      foreach ($p in $spec.parts) { $keyLines.Add("part $($p.folder) $($p.name)") }
      foreach ($s in $src) { $keyLines.Add("src $($s.mapped) $($s.sha256)") }
      foreach ($f in 'lib\PartsPass.cs', 'retarget-gameproxy.ps1', 'refs-manifest.tsv') { $keyLines.Add("file $f $(ShaTextFile (Join-Path $BuildDir $f))") }
      $keyLines.Add("runtime GameProxy $(ShaFile $gpRuntime)")
    }
  }
  if ($kind -ne 'ropt') { foreach ($r in $spec.refs) { $keyLines.Add("ref $([IO.Path]::GetFileName($r)) $(ShaFile $r)") } }
  $keyText = ($keyLines -join "`n") + "`n"
  @{ spec = $spec; keyText = $keyText; key = (ShaText $keyText) }
}
$pw = Join-Path $PSHOME 'pwsh.exe'
# The data files a result.json pins by SHA-256 (R-opt: type-origin.tsv, type-files.tsv, parts.tsv; review round 2), all
# present and equal; R-opt must pin all three. $null = good, else the reason.
function Test-ResultFiles([string]$dir, $r, [string]$kind) {
  $need = if ($kind -eq 'ropt') { @('type-origin.tsv', 'type-files.tsv', 'parts.tsv') } else { @() }
  $have = @(); if ($r.files) { $have = @($r.files.PSObject.Properties | ForEach-Object Name) }
  foreach ($n in $need) { if ($have -cnotcontains $n) { return "result.json does not pin $n" } }
  foreach ($n in $have) {
    $p = Join-Path $dir $n
    if (-not (Test-Path -LiteralPath $p)) { return "$n is missing" }
    if ((ShaFile $p) -ne [string]$r.files.$n) { return "$n differs from its result.json pin" }
  }
  $null
}
function Get-Reference([string]$kind) {
  $s = Get-Spec $kind
  $final = Join-Path $CacheRoot "$kind-$($s.key.Substring(0, 16))"
  $hit = $false
  if ((Test-Path -LiteralPath (Join-Path $final 'result.json')) -and -not $Rebuild) {
    $r = Get-Content -Raw -LiteralPath (Join-Path $final 'result.json') | ConvertFrom-Json
    $dll = Join-Path $final $r.dll
    $bad = Test-ResultFiles $final $r $kind
    if ((Test-Path -LiteralPath $dll) -and (ShaFile $dll) -eq $r.sha256 -and ([IO.File]::ReadAllText((Join-Path $final 'key.txt')) -ceq $s.keyText) -and $null -eq $bad) { $hit = $true }
    else { throw "cache entry $final is damaged (DLL, key or data file differs$(if ($bad) { ": $bad" })); delete it" }
  }
  if (-not $hit) {
    New-Item -ItemType Directory -Force -Path $CacheRoot | Out-Null
    $tmp = Join-Path $CacheRoot ("tmp-$kind-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    $s.spec.outDir = $tmp
    $specPath = Join-Path $CacheRoot ("spec-$kind-" + [guid]::NewGuid().ToString('N') + '.json')
    Write-Json $s.spec $specPath
    $log = & $pw -NoProfile -NonInteractive -File $PSCommandPath -ChildSpec $specPath 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    Remove-Item -LiteralPath $specPath -Force
    if ($code -ne 0) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue; throw "$kind child failed (exit $code): $(($log | Select-Object -Last 5) -join ' / ')" }
    [IO.File]::WriteAllText((Join-Path $tmp 'key.txt'), $s.keyText, [Text.UTF8Encoding]::new($false))
    $r = Get-Content -Raw -LiteralPath (Join-Path $tmp 'result.json') | ConvertFrom-Json
    if ((ShaFile (Join-Path $tmp $r.dll)) -ne $r.sha256) { throw "$kind child result does not match its DLL" }
    $bad = Test-ResultFiles $tmp $r $kind
    if ($bad) { throw "$kind child result: $bad" }
    $cacheState = 'built'
    if (Test-Path -LiteralPath $final) {
      $old = Get-Content -Raw -LiteralPath (Join-Path $final 'result.json') | ConvertFrom-Json
      if ($kind -eq 'addtype') {
        # Add-Type is not deterministic (MVID, time stamp): the fresh replica replaces the cached one.
        Remove-Item -LiteralPath $final -Recurse -Force; Move-Item -LiteralPath $tmp -Destination $final; $cacheState = 'rebuilt (replaced)'
      } else {
        Remove-Item -LiteralPath $tmp -Recurse -Force
        if ($old.sha256 -ne $r.sha256) { throw "$kind rebuild differs from the cached build $final ($($r.sha256) vs $($old.sha256)): the compile is not deterministic" }
        $r = $old; $cacheState = 'rebuilt (byte-identical to the cache)'
      }
    } else { Move-Item -LiteralPath $tmp -Destination $final }
  }
  [ordered]@{ kind = $kind; dir = $final; dll = (Join-Path $final $r.dll); sha256 = $r.sha256; key = $s.key; cache = $(if ($hit) { 'hit' } else { $cacheState }); result = $r }
}

$summary = [ordered]@{ tool = 'Build-ParityRef.ps1'; scriptSha256 = $scriptSha; compileOptionsSha256 = $optionsSha; refs = [ordered]@{} }
$lines = [Collections.Generic.List[string]]::new()
try {
  foreach ($k in $Make) {
    $g = Get-Reference $k
    $summary.refs[$k] = $g
    $lines.Add("ParityRef ${k}: $($g.dll) sha256=$($g.sha256) cache=$($g.cache) key=$($g.key.Substring(0,16))")
  }
} catch { $lines | ForEach-Object { Write-Host $_ }; Write-Host "Build-ParityRef ERROR: $($_.Exception.Message)"; exit 2 }

# ---------- spike S-IF1 ----------
$exit = 0
if ($SIF1) {
  try {
    $ReportDir = [IO.Path]::GetFullPath($ReportDir)
    if ((Test-Path -LiteralPath $ReportDir) -and @(Get-ChildItem -LiteralPath $ReportDir -Force).Count -gt 0) { throw "report folder is not empty: $ReportDir" }
    New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
    Import-Module (Join-Path $GateDir 'ILCompare.psm1') -DisableNameChecking -Force
    Initialize-ILTool $GateDir
    function Compare-Anchor([string]$name, [string]$refDll, [string]$builtDll) {
      $pa = Join-Path $ReportDir "$name-anchor"; $pb = Join-Path $ReportDir "$name-built"
      $da = Invoke-ILDumps $refDll $pa; $db = Invoke-ILDumps $builtDll $pb
      $a = Read-ILDump $pa $false; $b = Read-ILDump $pb $false
      $d = Get-ILDiff $a $b
      $byKind = [ordered]@{}; foreach ($e in $d.entries) { if (-not $byKind.Contains($e.Kind)) { $byKind[$e.Kind] = 0 }; $byKind[$e.Kind]++ }
      [IO.File]::WriteAllLines((Join-Path $ReportDir "$name-differences.txt"), [string[]](@($d.entries | ForEach-Object { Show $_ })))
      [ordered]@{ name = $name; anchor = $refDll; anchorSha256 = (ShaFile $refDll); built = $builtDll; builtSha256 = (ShaFile $builtDll)
        entries = $d.entries.Count; byKind = $byKind; identical = $d.same; changed = $d.changed
        types = "$($a.types.Count)/$($b.types.Count)"; methods = "$($a.methods.Count)/$($b.methods.Count)"; bodies = "$($da.bodies)/$($db.bodies)"; meta = "$($da.meta)/$($db.meta)"
        equal = ($d.entries.Count -eq 0 -and $a.types.Count -eq $b.types.Count -and $a.methods.Count -eq $b.methods.Count -and $da.bodies -eq $db.bodies -and $da.meta -eq $db.meta) }
    }
    $s1 = [ordered]@{}
    $s1.a = Compare-Anchor 'S-IF1a-addtype' $packDll $summary.refs.addtype.dll
    $s1.b = Compare-Anchor 'S-IF1b-rdbg' $packDll $summary.refs.rdbg.dll
    $s1.b2 = Compare-Anchor 'S-IF1b-rdbg-vs-addtype' $summary.refs.addtype.dll $summary.refs.rdbg.dll
    $s1.c = Compare-Anchor 'S-IF1c-worker' $workerDll $summary.refs.worker.dll
    $rr = $summary.refs.rdbg.result
    foreach ($x in $s1.Values) {
      $lines.Add(("{0}: {1} entries={2} types={3} methods={4} bodies={5} meta={6} identical={7}{8}" -f $x.name, $(if ($x.equal) { 'EQUAL' } else { 'DIFFERENT' }),
        $x.entries, $x.types, $x.methods, $x.bodies, $x.meta, $x.identical, $(if ($x.entries) { ' (' + (($x.byKind.Keys | ForEach-Object { "$_=$($x.byKind[$_])" }) -join ' ') + ')' } else { '' })))
    }
    $pass = $s1.a.equal -and $s1.b.equal -and $s1.b2.equal -and $s1.c.equal
    $s1.languageVersion = $rr.languageVersion; $s1.specifiedLanguageVersion = $rr.specifiedLanguageVersion; $s1.options = $rr.options
    $s1.addTypeAutoRefs = $rr.addTypeAutoRefs; $s1.addTypeIgnored = $rr.addTypeIgnored; $s1.addTypeSkipped = $rr.addTypeSkipped
    $lines.Add("R-dbg options: $($rr.options); languageVersion=$($rr.languageVersion) (specified $($rr.specifiedLanguageVersion)); roslyn=$($tc.roslyn['Microsoft.CodeAnalysis.CSharp.dll'].fileVersion) pwsh=$($tc.pwshVersion)")
    $lines.Add("Add-Type references: auto [$(($rr.addTypeAutoRefs | ForEach-Object { [IO.Path]::GetFileName($_) }) -join ', ')] first; ignored names [$($rr.addTypeIgnored -join ', ')] skipped [$($rr.addTypeSkipped -join ', ')]; $($rr.references) references in all")
    $verdict = "S-IF1: $(if ($pass) { 'PASS' } else { 'FAIL' }) rdbg=$(if ($s1.b.equal) { 'equal' } else { 'different' })(3D0A5880 methods=$($s1.b.methods)) addtype=$(if ($s1.a.equal) { 'equal' } else { 'different' }) worker=$(if ($s1.c.equal) { 'equal' } else { 'different' })(3D574B49 methods=$($s1.c.methods)) languageVersion=$($rr.languageVersion) options='$AddTypeOptions'+deterministic"
    $lines.Add($verdict)
    $s1.verdict = $verdict; $s1.pass = $pass
    $summary.sif1 = $s1
    [IO.File]::WriteAllLines((Join-Path $ReportDir 'S-IF1.txt'), [string[]]$lines)
    Write-Json $summary (Join-Path $ReportDir 'S-IF1.json')
    if (-not $pass) { $exit = 1 }
  } catch { $lines | ForEach-Object { Write-Host $_ }; Write-Host "Build-ParityRef ERROR (S-IF1): $($_.Exception.Message)"; exit 2 }
}
if ($ResultJson) { Write-Json $summary $ResultJson }
$lines | ForEach-Object { Write-Host $_ }
exit $exit
