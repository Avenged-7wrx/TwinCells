[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)

. "$PSScriptRoot/fixtures/RestartFixture.ps1"

# Compile under the exact existing friend identity to run the shipped worker.
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach ($refFile in @((Get-ChildItem "$PSHOME/ref/*.dll").FullName) + $assembly.Location) {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($refFile))
}
$tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$PSScriptRoot/fixtures/LevelLoadPreparation.cs"))
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts', [Microsoft.CodeAnalysis.SyntaxTree[]]@($tree), $refs, $options)
$image = [IO.MemoryStream]::new()
try {
    $emit = $compiler.Emit($image)
    if (!$emit.Success) { throw (($emit.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine) }
    $test = [Reflection.Assembly]::Load($image.ToArray())
} finally { $image.Dispose() }
$file = Join-Path ([IO.Path]::GetTempPath()) "tc-loadsync-$PID.pak"
try {
    $stream = [IO.File]::Open($file, [IO.FileMode]::CreateNew)
    try { $stream.SetLength(16MB) } finally { $stream.Dispose() }
    $hash = (Get-FileHash -LiteralPath $file).Hash
    $test.GetType('LevelLoadPreparationFixture', $true)::Run($file)
    Assert-Value ((Get-FileHash -LiteralPath $file).Hash -eq $hash) 'asset read-ahead changed the input PAK'

    $peer = New-Client $false
    $before = [Environment]::TickCount64
    $dispatch = $nodeType.GetMethod('HandleLine', $instance)
    Assert-Value ($dispatch.Invoke($peer, @('EXITCOMMIT|17|217|194|PrisonStart|T_SewerShort', 1, $null))) `
        'ordinary EXITCOMMIT did not reach the reliable control handler'
    $take = $nodeType.GetMethod('TryConsumeExitTransitionCommits', $instance)
    $consumed = [object[]]@($null)
    Assert-Value ($take.Invoke($peer, $consumed)) 'did not receive ordinary EXITCOMMIT'
    $commit = $consumed[0][0]
    $tick = $commit.GetType().GetProperty('ReceivedAtTick', $instance).GetValue($commit)
    Assert-Value ($commit.Sequence -eq 17 -and $commit.FromLevelId -ceq 'PrisonStart' -and
        $commit.DestinationLevelId -ceq 'T_SewerShort' -and $tick -ge $before -and $tick -le [Environment]::TickCount64) `
        'accepted EXITCOMMIT lost its target, sequence or receipt time'
    'PASS ordinary EXITCOMMIT wire shape, accepted destination and local receipt timestamp'

    $allow = $nodeType.GetField('LevelAssetReadAheadAllowed', $instance)
    $csf = $assembly.GetType('CoopSyncFixes', $true)
    $readContext = $csf.GetMethod('ReadConnectionId', $static)
    $entry = $assembly.GetType('DeadCellsMultiplayerMod.ModEntry', $true)
    $protected = $entry.GetMethod('IsProtectedLevelLoad', $static)
    Assert-Value ($protected.Invoke($null, @($peer))) 'unclassified connection could prepare level assets'
    foreach ($late in $false, $true) {
        $peer = New-Client $false
        $context = @{v=1; nonce='f02c70da-02ae-43f9-ae8f-05c6d6efc02c'; late=$late;
            session='2e832ea4-41bc-4e56-9b3b-b19f0e345cd3'; run=1; seq=1} | ConvertTo-Json -Compress
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($context))
        $line = [object[]]@($peer, "ID|2|CSFJOIN1|$encoded", $false, $null)
        Assert-Value ($readContext.Invoke($null, $line) -and $line[1] -ceq 'ID|2') 'valid join context was rejected'
        Assert-Value ($allow.GetValue($peer) -eq !$late -and $protected.Invoke($null, @($peer)) -eq $late) `
            'fresh and late client preparation gates disagree with the authoritative join context'
    }
    'PASS unknown and late-join clients hold preparation, fresh client opens preparation at admission'
} finally {
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
}
