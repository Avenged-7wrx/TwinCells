param(
  [Parameter(Mandatory)][string]$In,
  [Parameter(Mandatory)][string]$Out
)
# Compile-time helper. Writes a COPY of DCCM's runtime GameProxy.dll whose System.Private.CoreLib AssemblyRef row is
# overwritten with the bytes of its mscorlib AssemblyRef row. Without this, Roslyn reports ~940 errors (CS0012
# MulticastDelegate ...) against the runtime file. It is the same retarget DCCM's MDK applies to its GameProxy
# reference assembly (DCCM source: mdk/DCCMTool/Commands/Core/GenerateGamePersudoCommand.cs), done as a raw row copy
# because Mono.Cecil 0.11.6 cannot read this GameProxy ("Malformed name"). The input file is never modified.
# build.ps1 checks the input and output hashes against build/refs-manifest.tsv.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata
$inFull = [IO.Path]::GetFullPath($In); $outFull = [IO.Path]::GetFullPath($Out)
if ($inFull -eq $outFull) { throw 'retarget-gameproxy: -Out must differ from -In' }
$bytes = [IO.File]::ReadAllBytes($inFull)
$ms = [IO.MemoryStream]::new($bytes, $false)
$pe = [System.Reflection.PortableExecutable.PEReader]::new($ms)
try {
  $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
  $mdStart = $pe.PEHeaders.MetadataStartOffset
  $tbl = [System.Reflection.Metadata.Ecma335.TableIndex]::AssemblyRef
  $off = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableMetadataOffset($md, $tbl)
  $size = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableRowSize($md, $tbl)
  $rowOf = @{}; $i = 0
  foreach ($h in $md.AssemblyReferences) { $i++; $rowOf[$md.GetString($md.GetAssemblyReference($h).Name)] = $i }
} finally { $pe.Dispose(); $ms.Dispose() }
if (-not $rowOf.ContainsKey('mscorlib') -or -not $rowOf.ContainsKey('System.Private.CoreLib')) {
  throw 'retarget-gameproxy: expected both a mscorlib and a System.Private.CoreLib AssemblyRef'
}
$src = $mdStart + $off + ($rowOf['mscorlib'] - 1) * $size
$dst = $mdStart + $off + ($rowOf['System.Private.CoreLib'] - 1) * $size
[Array]::Copy($bytes, $src, $bytes, $dst, $size)
[IO.File]::WriteAllBytes($outFull, $bytes)
"retarget-gameproxy: row size=$size mscorlib row=$($rowOf['mscorlib']) corelib row=$($rowOf['System.Private.CoreLib'])"
