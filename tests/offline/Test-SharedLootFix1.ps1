[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Measure, [switch]$Fix2, [switch]$Fix3, [switch]$Fix4Library, [switch]$GatewayLibrary, [switch]$PickupReview, [switch]$TransactionLibrary,
    [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-fix1-$PID"))
$ErrorActionPreference='Stop'
$Repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$private=(New-Item -ItemType Directory -Force $WorkDir).FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $private 'dccm/coremod'
. (Join-Path $Repo 'tests/offline/fixtures/RestartFixture.ps1')
$refs=foreach($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET') {
    $p=Join-Path $RefDir "$name.dll"
    $null=[Reflection.Assembly]::LoadFrom($p)
    $p
}
$proxy=Join-Path $private 'GameProxy.dll'
& (Join-Path $Repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$refs+=@($proxy,$assembly.Location)
$metadata=[Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach($p in (@(Get-ChildItem (Join-Path $PSHOME 'ref') -Filter '*.dll'|ForEach-Object FullName)+$refs)){
    $metadata.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($p))
}
$trees=[Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
foreach($name in 'PairNativeFixture.cs','PairDropFixture.cs','PairPinnedGraph.cs','PairPinnedWriter.cs','PairShapeChecks.cs','PairProcessFixture.cs','PairSteamFixture.cs','SharedLootFix1.cs'){
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $Repo "tests/offline/fixtures/$name"))))
}
$options=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
if ($GatewayLibrary) { $Fix4Library=$true }
if ($Fix2 -or $Fix3 -or $Fix4Library) {
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $Repo 'tests/offline/fixtures/SharedLootFix2.cs'))))
}
if ($Fix3 -or $Fix4Library) {
    foreach ($name in 'SharedLootFix3','SharedLootFix3Costs') {
        $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $Repo "tests/offline/fixtures/$name.cs"))))
    }
}
if ($Fix4Library) {
    foreach ($file in Get-ChildItem (Join-Path $Repo 'tests/offline/fixtures') -Filter 'SharedLootFix4*.cs') {
        $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName)))
    }
}
if ($GatewayLibrary) {
    foreach ($file in Get-ChildItem (Join-Path $Repo 'tests/offline/fixtures') -Filter 'SharedLootGateway*.cs') {
        $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName)))
    }
}
if ($PickupReview) {
    $file=Join-Path $Repo 'tests/offline/fixtures/SharedLootPickupReview.cs'
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file),$null,$file))
}
if ($TransactionLibrary) {
    foreach ($name in 'SharedLootTransactions.cs','SharedLootWallet.cs','SharedLootDeparture.cs','SharedLootAlone.cs','SharedLootRooms.cs','SharedLootQuit.cs','SharedLootMoney.cs','SharedLootScene.cs','PairFloorItems.cs') {
        $file=Join-Path $Repo "tests/offline/fixtures/$name"
        $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file),$null,$file))
    }
}
$options=$options.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release)
$compiler=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts',$trees,$metadata,$options)
$buffer=[IO.MemoryStream]::new()
$result=$compiler.Emit($buffer)
if(!$result.Success){throw (($result.Diagnostics|Where-Object Severity -eq Error) -join [Environment]::NewLine)}
$fixture=[Reflection.Assembly]::Load($buffer.ToArray())
if ($Fix4Library) { return $fixture.GetType('SharedLootFix1') }
$h=New-TestServer
$c=New-Client $false
try {
    if ($Fix3) { $fixture.GetType("SharedLootFix1")::RunFix3($h,$c,[bool]$Measure) }
    elseif ($Fix2) { $fixture.GetType("SharedLootFix1")::RunFix2($h,$c,$private,[bool]$Measure) }
    elseif ($Measure) { $fixture.GetType("SharedLootFix1")::Measure($h,$c) }
    else { $fixture.GetType("SharedLootFix1")::Run($h,$c) }
}
catch { Write-Output $_.Exception.ToString(); exit 1 }
exit 0
