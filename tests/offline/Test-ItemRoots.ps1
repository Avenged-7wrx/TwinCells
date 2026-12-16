[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$WorkDir)
# SL5 batch 1 controls C3/C4: PAIR inventory restore order and shared-loot equipment images on the PAIR fixture heap.
# The transcript lines (C3 ..., C4 ...) are compared across builds by the caller; the round-trip checks run here.
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$config=Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json
if (!$RefDir){$RefDir=$config.RefDir}
if (!$WorkDir){$WorkDir=[IO.Directory]::CreateTempSubdirectory('item-roots-').FullName}
$private=(New-Item -ItemType Directory -Force $WorkDir).FullName
$env:DCCM_OverridePath_CORE_ROOT=Join-Path $private 'dccm/coremod'
$refs=foreach($name in '0Harmony','HashlinkNET.Bytecode','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','Serilog','Steamworks.NET','GameProxy'){
    $p=[IO.Path]::GetFullPath((Join-Path $RefDir "$name.dll"))
    $null=[Reflection.Assembly]::LoadFrom($p)
    $p
}
$dll=(Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
$null=[Reflection.Assembly]::LoadFrom($dll)
$proxy=Join-Path $private 'GameProxy.dll'
& (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$refs=@($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $proxy + $dll
$metadata=[Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach($p in (@(Get-ChildItem (Join-Path $PSHOME 'ref') -Filter '*.dll' | ForEach-Object FullName)+$refs)){
    $metadata.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($p))
}
$trees=[Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
foreach($name in 'PairNativeFixture.cs','PairDropFixture.cs','PairPinnedGraph.cs','PairPinnedWriter.cs','PairShapeChecks.cs','PairProcessFixture.cs','PairSteamFixture.cs','PairItemRootsFixture.cs'){
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $PSScriptRoot "fixtures/$name"))))
}
$options=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compiler=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('TwinCells.Tests.Parts',$trees,$metadata,$options)
$buffer=[IO.MemoryStream]::new(); $result=$compiler.Emit($buffer)
if(!$result.Success){throw (($result.Diagnostics | Where-Object Severity -eq Error) -join [Environment]::NewLine)}
$fixture=[Reflection.Assembly]::Load($buffer.ToArray())
try { $fixture.GetType('PairNativeFixture')::ItemRootsTranscript() }
catch { Write-Output $_.Exception.GetBaseException().ToString(); exit 1 }
exit 0
