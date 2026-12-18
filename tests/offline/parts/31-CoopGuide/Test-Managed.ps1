# Managed rule and placement checks for part 31. PowerShell 7, no game assemblies.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Test-Managed.ps1 requires PowerShell 7' }

$sourcePaths = @(
    'parts/31-CoopGuide/CoopGuideRules.cs'
    'parts/31-CoopGuide/CoopGuidePlacement.cs'
    'src/Modes/SharedLoot/Rules/LootMode.cs'
    'src/Compat/PeerCompat.cs'
    'src/Compat/LegacyNames.cs'
    'src/Identity/Product.cs'
    'src/Story/StoryContract.cs'
    'src/Story/StoryRoutes.cs'
    'src/Story/StoryWire.cs'
)
function Find-Source([string]$path) {
    $staged = Join-Path $PSScriptRoot ('source/' + (Split-Path -Leaf $path))
    if (Test-Path -LiteralPath $staged -PathType Leaf) { $staged }
    else { Join-Path $PSScriptRoot "../../../../$path" }
}
$sources = foreach ($path in $sourcePaths) { Find-Source $path }

Add-Type -Path @($sources + (Join-Path $PSScriptRoot 'CoopGuideChecks.cs')) -CompilerOptions '/nullable:enable'
$total = 0
$failed = @([CoopGuideChecks]::Run([ref]$total))

# The game proxy returns a raw HashlinkEnum for createEnumIndex; the CLR cast compiles and only fails in game.
$adapter = Get-Content -LiteralPath (Find-Source 'parts/31-CoopGuide/CoopGuide.cs') -Raw
$total++
if ($adapter -cnotmatch ':\s*base\(\s*level\s*,\s*new\s+(?:dc\.)?NpcId\.Sign\(\s*\)\s*\)' -or
    $adapter -cmatch '\bcreateEnumIndex\b') {
    $failed += 'NpcId.Sign must reach the native NPC constructor through its typed proxy constructor'
}
if ($failed.Count -gt 0) {
    "RESULT: FAIL $($total - $failed.Count)/$total failed: $($failed -join ', ')"
    exit 1
}
"RESULT: PASS $total/$total"
