[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$StoryRoot,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Python
)
$ErrorActionPreference = 'Stop'
$out = [IO.Path]::GetFullPath($OutputDir)
$review = "$StoryRoot/review-giant-fix15"
$stage = "$out/fixtures"
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_gcServer = '0'
$env:GIANT15_PIN = "$review/logs/native"
& $Python "$PSScriptRoot/Prepare-Fix16.py" $review $stage
if ($LASTEXITCODE) { throw 'Could not bind the review native callbacks' }
Copy-Item -LiteralPath "$PSScriptRoot/Fix19StoryLedger.cs" -Destination "$stage/controls"

$failed = 0
foreach ($order in 'native-order', 'world-first') {
    $env:GIANT15_ALT = if ($order -eq 'world-first') { '1' } else { $null }
    $dir = "$out/$order"
    $null = New-Item -ItemType Directory -Force -Path $dir
    $options = @('-Build', $Build, '-RefDir', $RefDir, '-StoryRoot', $StoryRoot,
        '-OutputDir', $dir, '-Python', $Python, '-Review14Controls')
    foreach ($case in 'DoubleDropCredits', 'StoryAwardAddressReuse', 'SoloSideModeAwards') {
        & "$PSHOME/pwsh.exe" -NoLogo -NoProfile -File "$stage/Test-ReviewOrder.ps1" @options -Case $case *> "$dir/$case.log"
        $code = $LASTEXITCODE
        "$order $case exit=$code"
        if ($code) { $failed++ }
    }
}
exit [int]($failed -ne 0)
