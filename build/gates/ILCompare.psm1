# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
#
# IL comparison module (migration design 1.1, infra.md 4.6): the dump readers, normalisation, difference and list matching of
# gate G-IL, moved here unchanged in behaviour from build/gates/G-IL.ps1 (M1 B1b) so that G-IL.ps1, G-PARITY.ps1 and
# Build-ParityRef.ps1 (spike S-IF1) share one implementation. Works on the text dumps of ILTool.cs (Dump: types.tsv,
# methods.tsv, il.txt; DumpMeta: meta.tsv). Read-only.
#   Import-Module (Join-Path $GateDir 'ILCompare.psm1') -DisableNameChecking
# New in B1b (used only by G-IL -Scope legacy and the parity tooling; the M0 paths do not call them): Initialize-ILTool,
# Invoke-ILDumps, Read-ILDumpTables + Complete-ILDump (the two halves of Read-ILDump), Read-TypeOrigin,
# Get-TypeScope and Select-ILScope.
$ErrorActionPreference = 'Stop'

# Loads build/gates/ILTool.cs once per session (as G-IL.ps1 did). A stale ILTool without DumpMeta is refused.
function Initialize-ILTool([Parameter(Mandatory)][string]$GateDir) {
  if (-not ('ILTool' -as [type])) { Add-Type -Path (Join-Path $GateDir 'ILTool.cs') -CompilerOptions '/nowarn:1701' }
  if (-not ([ILTool].GetMethod('DumpMeta'))) { throw 'a stale ILTool without DumpMeta is loaded in this session; run in a fresh pwsh' }
}
# Dump + DumpMeta of one assembly to <prefix>.*; returns @{ bodies; meta }.
function Invoke-ILDumps([Parameter(Mandatory)][string]$Dll, [Parameter(Mandatory)][string]$Prefix) {
  $full = [IO.Path]::GetFullPath($Dll)
  @{ bodies = [ILTool]::Dump($full, $Prefix); meta = [ILTool]::DumpMeta($full, $Prefix) }
}

# ---------------------------------------------------------------------------------------------------------------------
# Moved from G-IL.ps1 (M0), unchanged.

# Compare Twin Cells builds with either form of the informational version stamp.
# NoCommitStamp leaves the complete product version in the same assembly metadata.
function StampNorm([string]$s) {
  $version = '(AssemblyInformationalVersionAttribute::\.ctor\|Void\(String\)\(String:"[^"+]*)'
  $suffix = '\+[^"]*'
  if ($s.StartsWith('name=TwinCells;', [StringComparison]::Ordinal)) { $suffix = "(?:$suffix)?" }
  [regex]::Replace($s, ($version + $suffix + '"'), '${1}+<stamp>"')
}
# Normalisation (allowlist mode). Only the compiler ordinals that depend on the position of a method in its type are
# replaced by '#': renumbering after an edit elsewhere is then not a difference. The ordinals that identify a closure,
# lambda, delegate cache slot or local function inside its method are kept (review R1-4), so swapping which lambda a
# delegate binds to is still a difference.
#   DisplayClass12_3 -> DisplayClass#_3      <M>b__12_3 -> <M>b__#_3      <>9__12_3 -> <>9__#_3
#   <M>d__409 -> <M>d__#    <>o__12 -> <>o__#    <M>g__Local|12_3 -> <M>g__Local|#_3    <>O::<7>__M -> <>O::<#>__M
# Display-class lambdas (<M>b__3), hoisted locals (<x>5__2), awaiters (<>u__1) and dynamic sites (<>p__0) carry
# per-method ordinals only and stay as they are.
function Norm([string]$s) {
  $s = [regex]::Replace($s, 'DisplayClass\d+_(\d+)', 'DisplayClass#_${1}')
  $s = [regex]::Replace($s, '(<[^<>]*>b__)\d+_(\d+)', '${1}#_${2}')
  $s = [regex]::Replace($s, '<>9__\d+_(\d+)', '<>9__#_${1}')
  $s = [regex]::Replace($s, '(<[^<>]*>d__)\d+', '${1}#')
  $s = [regex]::Replace($s, '<>o__\d+', '<>o__#')
  $s = [regex]::Replace($s, '(>g__[^|<>]*)\|\d+_(\d+)', '${1}|#_${2}')
  $s = [regex]::Replace($s, '<>O(::|/)<\d+>__', '<>O${1}<#>__')
  return $s
}
function JoinSorted($list) { $arr = $list.ToArray(); [Array]::Sort($arr, [StringComparer]::Ordinal); $arr -join "`n#`n" }
function AddTo($map, [string]$k, [string]$v) { if (-not $map.ContainsKey($k)) { $map[$k] = [Collections.Generic.List[string]]::new() }; $map[$k].Add($v) }
function TypeOf([string]$memberKey) { $memberKey.Substring(0, $memberKey.IndexOf('::')) }

# Loads one dump. Keys and values optionally normalised; several items under one normalised key are sorted and joined.
#   types:   type -> 1          fields: field key -> owner type          methods: method key -> IL text ('nobody')
#   meta:    "KIND<TAB>key" -> metadata text (ILTool.DumpMeta)
#   members: type -> sorted member lines (fields, methods with body and metadata, properties, events) for type hashes
# Read-ILDump = Complete-ILDump (Read-ILDumpTables ...): split in B1b so that a scope filter (Select-ILScope) can run
# between the two halves; the result of Read-ILDump is the same as before the split.
function Read-ILDump([string]$prefix, [bool]$normalise) { Complete-ILDump (Read-ILDumpTables $prefix $normalise) }
function Read-ILDumpTables([string]$prefix, [bool]$normalise) {
  $f = { param($s) if ($normalise) { Norm (StampNorm $s) } else { StampNorm $s } }
  $types = @{}; $fields = @{}; $methods = @{}; $meta = @{}
  foreach ($l in [IO.File]::ReadLines("$prefix.types.tsv")) { $types[(& $f ($l.Split("`t")[0]))] = 1 }
  $bodies = @{}
  foreach ($l in [IO.File]::ReadLines("$prefix.methods.tsv")) {
    $c = $l.Split("`t")
    if ($c[0] -eq 'F') { $fields[(& $f "$($c[1])::$($c[2])")] = (& $f $c[1]); continue }
    $k = & $f "$($c[1])::$($c[2])"
    if ($c[5] -eq 'nobody') { AddTo $bodies $k 'nobody' }
  }
  $key = $null; $sb = $null
  $flush = { if ($key) { AddTo $bodies $key $sb.ToString() } }
  foreach ($l in [IO.File]::ReadLines("$prefix.il.txt")) {
    if ($l.StartsWith('== ')) {
      . $flush
      $hdr = $l.Substring(3); $hdr = $hdr.Substring(0, $hdr.LastIndexOf('  il=')); $key = & $f $hdr; $sb = [Text.StringBuilder]::new()
    } else { [void]$sb.Append((& $f $l)).Append("`n") }
  }
  . $flush
  foreach ($k in $bodies.Keys) { $methods[$k] = JoinSorted $bodies[$k] }
  $metaLists = @{}
  foreach ($l in [IO.File]::ReadLines("$prefix.meta.tsv")) {
    $c = $l.Split("`t", 3)
    AddTo $metaLists ("$($c[0])`t" + (& $f $c[1])) (& $f $c[2])
  }
  foreach ($k in $metaLists.Keys) { $meta[$k] = JoinSorted $metaLists[$k] }
  @{ types = $types; fields = $fields; methods = $methods; meta = $meta }
}
function Complete-ILDump($d) {
  $members = @{}
  foreach ($k in $d.fields.Keys) { AddTo $members $d.fields[$k] ("F $k`n" + (FieldContent $d $k)) }
  foreach ($k in $d.methods.Keys) { AddTo $members (TypeOf $k) ("M $k`n" + (MethodContent $d $k)) }
  foreach ($mk in $d.meta.Keys) {
    $c = $mk.Split("`t", 2)
    if ($c[0] -eq 'P' -or $c[0] -eq 'E') { AddTo $members (TypeOf $c[1]) ("$($c[0]) $($c[1])`n" + $d.meta[$mk]) }
  }
  $d.members = @{}; foreach ($t in $members.Keys) { $d.members[$t] = JoinSorted $members[$t] }
  $d
}
function MetaOf($d, [string]$kind, [string]$k) { $v = $d.meta["$kind`t$k"]; if ($null -eq $v) { '' } else { $v } }
function MethodContent($d, [string]$k) { $d.methods[$k] + "`n@meta`n" + (MetaOf $d 'M' $k) }
function FieldContent($d, [string]$k) { MetaOf $d 'F' $k }
function TypeFullContent($d, [string]$t) { "T $t`n" + (MetaOf $d 'T' $t) + "`n@members`n" + $(if ($d.members.ContainsKey($t)) { $d.members[$t] } else { '' }) }
function Hash([string]$s) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($s))).Substring(0, 16) }

# Differences as objects (kind, key, built-content hash, detail). Members of an added/removed type are folded into
# that type's entry; the hash of a type-added entry covers the type's metadata and all its members.
$OtherKinds = [ordered]@{ P = 'property'; E = 'event'; ASM = 'assembly'; MOD = 'module'; PE = 'pe'; AREF = 'asmref'; MREF = 'moduleref'; RES = 'resource'; XTYPE = 'exportedtype'; MIMPL = 'methodimpl' }
function Get-ILDiff($a, $b) {
  $out = [Collections.Generic.List[object]]::new()
  function D([string]$kind, [string]$key, [string]$hash, [string]$detail) { $out.Add([pscustomobject]@{ Kind = $kind; Key = $key; Hash = $hash; Detail = $detail }) }
  $tRemoved = @{}; $tAdded = @{}
  foreach ($t in $a.types.Keys) { if (-not $b.types.ContainsKey($t)) { $tRemoved[$t] = 1; D 'type-removed' $t '-' '' } }
  foreach ($t in $b.types.Keys) {
    if (-not $a.types.ContainsKey($t)) { $tAdded[$t] = 1; D 'type-added' $t (Hash (TypeFullContent $b $t)) '' }
    elseif ((MetaOf $a 'T' $t) -cne (MetaOf $b 'T' $t)) { D 'type-changed' $t (Hash (MetaOf $b 'T' $t)) 'meta' }
  }
  foreach ($k in $a.fields.Keys) { if (-not $b.fields.ContainsKey($k) -and -not $tRemoved.ContainsKey($a.fields[$k])) { D 'field-removed' $k '-' '' } }
  foreach ($k in $b.fields.Keys) {
    if (-not $a.fields.ContainsKey($k)) { if (-not $tAdded.ContainsKey($b.fields[$k])) { D 'field-added' $k (Hash (FieldContent $b $k)) '' } }
    elseif ((FieldContent $a $k) -cne (FieldContent $b $k)) { D 'field-changed' $k (Hash (FieldContent $b $k)) 'meta' }
  }
  $same = 0; $changed = 0
  foreach ($k in $a.methods.Keys) {
    if (-not $b.methods.ContainsKey($k)) { if (-not $tRemoved.ContainsKey((TypeOf $k))) { D 'method-removed' $k '-' '' }; continue }
    $bodySame = $a.methods[$k] -ceq $b.methods[$k]; $metaSame = (MetaOf $a 'M' $k) -ceq (MetaOf $b 'M' $k)
    if ($bodySame -and $metaSame) { $same++ } else {
      $changed++
      D 'method-changed' $k (Hash (MethodContent $b $k)) $(if (-not $bodySame -and -not $metaSame) { 'body+meta' } elseif ($bodySame) { 'meta' } else { 'body' })
    }
  }
  foreach ($k in $b.methods.Keys) { if (-not $a.methods.ContainsKey($k) -and -not $tAdded.ContainsKey((TypeOf $k))) { D 'method-added' $k (Hash (MethodContent $b $k)) '' } }
  foreach ($kind in $OtherKinds.Keys) {
    $name = $OtherKinds[$kind]; $member = ($kind -eq 'P' -or $kind -eq 'E')
    foreach ($mk in $a.meta.Keys) {
      $c = $mk.Split("`t", 2); if ($c[0] -ne $kind) { continue }
      if (-not $b.meta.ContainsKey($mk)) { if (-not ($member -and $tRemoved.ContainsKey((TypeOf $c[1])))) { D "$name-removed" $c[1] '-' '' } }
      elseif ($a.meta[$mk] -cne $b.meta[$mk]) { D "$name-changed" $c[1] (Hash $b.meta[$mk]) 'meta' }
    }
    foreach ($mk in $b.meta.Keys) {
      $c = $mk.Split("`t", 2); if ($c[0] -ne $kind) { continue }
      if (-not $a.meta.ContainsKey($mk) -and -not ($member -and $tAdded.ContainsKey((TypeOf $c[1])))) { D "$name-added" $c[1] (Hash $b.meta[$mk]) '' }
    }
  }
  $arr = $out.ToArray()
  $sorted = @($arr | Sort-Object -Property @{ Expression = { "$($_.Kind)`t$($_.Key)" } } -CaseSensitive)
  @{ entries = $sorted; same = $same; changed = $changed }
}
# Allowlist / known list: kind<TAB>key[<TAB>hash]; '#' lines are comments.
function Read-List([string]$p) {
  $list = [Collections.Generic.List[object]]::new()
  foreach ($l in [IO.File]::ReadAllLines($p)) {
    if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
    $c = $l.TrimEnd().Split("`t")
    if ($c.Count -lt 2 -or $c.Count -gt 3) { throw "malformed list line: $l" }
    $list.Add([pscustomobject]@{ Kind = $c[0]; Key = $c[1]; Hash = $(if ($c.Count -eq 3) { $c[2] } else { $null }) })
  }
  $list
}
function Count-Methods([string]$prefix) { @([IO.File]::ReadLines("$prefix.methods.tsv") | Where-Object { $_.StartsWith("M`t") }).Count }
function Show($e) { "$($e.Kind)`t$($e.Key)`t$($e.Hash)" + $(if ($e.Detail) { "`t($($e.Detail))" } else { '' }) }
# Matches differences against a list (case-sensitive). requireHash: entries without a hash only match *-removed.
function Compare-List($entries, $list, [bool]$requireHash) {
  $byKey = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
  $dups = [Collections.Generic.List[string]]::new()
  foreach ($e in $list) { $k = "$($e.Kind)`t$($e.Key)"; if ($byKey.ContainsKey($k)) { $dups.Add($k) } else { $byKey[$k] = $e } }
  $used = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  $offList = [Collections.Generic.List[string]]::new(); $mismatch = [Collections.Generic.List[string]]::new(); $noHash = [Collections.Generic.List[string]]::new()
  foreach ($d in $entries) {
    $k = "$($d.Kind)`t$($d.Key)"
    if (-not $byKey.ContainsKey($k)) { $offList.Add((Show $d)); continue }
    [void]$used.Add($k); $e = $byKey[$k]
    if ($null -eq $e.Hash -or $e.Hash -eq '') {
      if ($requireHash -and -not $d.Kind.EndsWith('-removed')) { $noHash.Add((Show $d)) }
    } elseif ($e.Hash -cne $d.Hash) { $mismatch.Add("$(Show $d)`texpected $($e.Hash)") }
  }
  $unused = @($list | Where-Object { -not $used.Contains("$($_.Kind)`t$($_.Key)") } | ForEach-Object { "$($_.Kind)`t$($_.Key)" })
  @{ offList = $offList; mismatch = $mismatch; noHash = $noHash; unused = $unused; dups = $dups }
}

# ---------------------------------------------------------------------------------------------------------------------
# Scope (M1 B1b): G-IL -Scope legacy and G-PARITY filter the built side by the build's type-origin.tsv.

# type-origin.tsv (build.ps1): "type<TAB>origin" per declared type (ILTool names); origin legacy | parts/NN-X | src |
# worker | generated, several joined by '+'. Returns a case-sensitive Dictionary type -> origin.
function Read-TypeOrigin([Parameter(Mandatory)][string]$Path) {
  $map = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
  foreach ($l in [IO.File]::ReadAllLines($Path)) {
    if ($l.Trim().Length -eq 0 -or $l.StartsWith('#')) { continue }
    $c = $l.Split("`t")
    if ($c.Count -ne 2 -or $c[0].Length -eq 0 -or $c[1].Length -eq 0) { throw "type-origin: malformed line: $l" }
    if ($map.ContainsKey($c[0])) { throw "type-origin: duplicate type $($c[0])" }
    $map[$c[0]] = $c[1]
  }
  , $map
}
# Scope of a dumped type name (ILTool form, Outer/Nested) under the rules of migration design / B1b:
#   'module'  <Module> (compared like the assembly rows: in full);
#   origin    the origin of the OUTERMOST declared type (compiler-made nested types such as <>c, <>c__DisplayClass#_0,
#             <M>d__#, <>O inherit it; a declared nested type has the same outermost type);
#   'synth'   a top-level type that no source declares and the compiler makes: name starting with '<'
#             (<PrivateImplementationDetails>, <>y__InlineArrayN`1, <>z__*, <>f__AnonymousType*, <>A{..}, ...) or carrying
#             Microsoft.CodeAnalysis.EmbeddedAttribute (Nullable*, RefSafetyRules, IsReadOnly, ... attributes);
#   'unknown' anything else (the caller fails: a type that is neither declared nor compiler-made).
function Get-TypeScope([string]$TypeName, $Origins, $Dump) {
  $top = $TypeName.Split('/')[0]
  if ($top -ceq '<Module>') { return 'module' }
  if ($Origins.ContainsKey($top)) { return $Origins[$top] }
  if ($top.StartsWith('<')) { return 'synth' }
  $tm = MetaOf $Dump 'T' $top
  if ($tm.Contains('Microsoft.CodeAnalysis.EmbeddedAttribute::.ctor')) { return 'synth' }
  'unknown'
}
# Filters the TABLES of a dump (Read-ILDumpTables, before Complete-ILDump) to the types whose scope satisfies
# $InScope (a scriptblock: param($origin, $typeName) -> bool, for origins as in type-origin.tsv and the dumped type name;
# 'module' is always kept).
# Compiler-made top-level types ('synth') are kept only as far as $Reference (the other side's tables) has them: the
# type row if $Reference has the type, each member only if $Reference has the same key; additions are dropped, members
# only on the reference side then show as removed. Assembly-level rows (ASM, MOD, PE, AREF, MREF, RES, XTYPE) are kept.
# Returns @{ tables; unknown (type names); kept; dropped; synthKept; synthDropped }.
function Select-ILScope($Tables, $Origins, [scriptblock]$InScope, $Reference) {
  $cache = @{}
  $unknown = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  $counts = @{ kept = 0; dropped = 0; synthKept = 0; synthDropped = 0 }
  $decide = {
    param([string]$typeName, [string]$refKind, [string]$refKey)
    if (-not $cache.ContainsKey($typeName)) {
      $s = Get-TypeScope $typeName $Origins $Tables
      $cache[$typeName] = $s
      if ($s -eq 'unknown') { [void]$unknown.Add($typeName.Split('/')[0]) }
    }
    $s = $cache[$typeName]
    if ($s -eq 'module') { return $true }
    if ($s -eq 'unknown') { return $false }
    if ($s -eq 'synth') {
      $has = switch ($refKind) { 'type' { $Reference.types.ContainsKey($refKey) } 'field' { $Reference.fields.ContainsKey($refKey) }
        'method' { $Reference.methods.ContainsKey($refKey) } default { $Reference.meta.ContainsKey($refKey) } }
      if ($has) { $counts.synthKept++ } else { $counts.synthDropped++ }
      return [bool]$has
    }
    $in = [bool](& $InScope $s $typeName)
    if ($in) { $counts.kept++ } else { $counts.dropped++ }
    $in
  }
  $out = @{ types = @{}; fields = @{}; methods = @{}; meta = @{} }
  foreach ($t in $Tables.types.Keys) { if (& $decide $t 'type' $t) { $out.types[$t] = $Tables.types[$t] } }
  foreach ($k in $Tables.fields.Keys) { if (& $decide $Tables.fields[$k] 'field' $k) { $out.fields[$k] = $Tables.fields[$k] } }
  foreach ($k in $Tables.methods.Keys) { if (& $decide (TypeOf $k) 'method' $k) { $out.methods[$k] = $Tables.methods[$k] } }
  foreach ($mk in $Tables.meta.Keys) {
    $c = $mk.Split("`t", 2)
    $owner = switch ($c[0]) { 'T' { $c[1] } 'MIMPL' { $c[1] } 'F' { TypeOf $c[1] } 'M' { TypeOf $c[1] } 'P' { TypeOf $c[1] } 'E' { TypeOf $c[1] } default { $null } }
    if ($null -eq $owner -or (& $decide $owner 'meta' $mk)) { $out.meta[$mk] = $Tables.meta[$mk] }
  }
  @{ tables = $out; unknown = @($unknown); kept = $counts.kept; dropped = $counts.dropped; synthKept = $counts.synthKept; synthDropped = $counts.synthDropped }
}

Export-ModuleMember -Function * -Variable OtherKinds
