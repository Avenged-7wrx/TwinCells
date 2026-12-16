[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Measure, [switch]$QaOnly, [string]$QaAssembly,
      [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-fix3-$PID"))
# Compile the QA add-on against the pinned VM without starting a mod loader.
$ErrorActionPreference='Stop'
if (!$QaOnly) {
    $child=@('-Build',$Build,'-WorkDir',$WorkDir,'-QaOnly')
    if ($RefDir) {$child+=@('-RefDir',$RefDir)}
    if ($QaAssembly) {$child+=@('-QaAssembly',$QaAssembly)}
    & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath @child
    if ($LASTEXITCODE) {exit $LASTEXITCODE}
    & "$PSScriptRoot/Test-SharedLootFix1.ps1" -Build $Build -RefDir $RefDir -WorkDir $WorkDir -Measure:$Measure -Fix3
    exit $LASTEXITCODE
}
$repo=[IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$RefDir) {$RefDir=(Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir}
$qaDir=[IO.Directory]::CreateDirectory("$WorkDir/qa").FullName
if (!$QaAssembly) {
    $QaAssembly="$qaDir/CoreQaExtras.dll"
    $proxy="$qaDir/GameProxy.dll"
    & "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
    Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
    Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
    $refs=[Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
    $hostRefs=foreach ($n in '0Harmony','Newtonsoft.Json','HashlinkSharp','HaxeProxy','ModCore.Common','ModCore','Serilog') {"$RefDir/$n.dll"}
    foreach ($r in (@((Get-ChildItem "$PSHOME/ref/*.dll").FullName)+$hostRefs+$proxy)) {
        $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r))
    }
    $source=[IO.File]::ReadAllText("$repo/tests/native/shared-loot/CoreQaExtras.cs")
    $syntax=[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
    $opt=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary).WithDeterministic($true)
    $comp=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('CoreQaExtras',@([Microsoft.CodeAnalysis.SyntaxTree]$syntax) -as [Microsoft.CodeAnalysis.SyntaxTree[]],$refs,$opt)
    $bytes=[IO.MemoryStream]::new()
    $result=$comp.Emit($bytes)
    if (!$result.Success) {throw (($result.Diagnostics.Where({$_.Severity -eq 'Error'})) -join [Environment]::NewLine)}
    [IO.File]::WriteAllBytes($QaAssembly,$bytes.ToArray());$bytes.Dispose()
}
$null=[Reflection.Assembly]::LoadFrom("$RefDir/Mono.Cecil.dll")
$qa=[Mono.Cecil.ModuleDefinition]::ReadModule($QaAssembly)
try {
    $ops=@($qa.GetTypes().Methods.Where({$_.HasBody}).Body.Instructions | ForEach-Object {[string]$_.Operand})
    $expected=@('get_createFromHeroAndHit','::addToLoot(','::canReceiveAffix(','::hasAffix(','loot-watch-contact','loot-exit-after-contact','CommitExit')
    $absent=@($expected.Where({$needle=$_;!($ops.Where({$_.Contains($needle)},'First'))}))
    if ($absent.Count) {throw "QA death/door regression: missing $($absent -join ', ')"}
    if ($ops -like '*dc.en.mob.Zombie::.ctor*') {throw 'QA fabricated a mob outside the generated floor'}
} finally {$qa.Dispose()}
$fixture=@(& "$PSScriptRoot/Test-SharedLootFix1.ps1" -Build $Build -RefDir $RefDir -WorkDir "$qaDir/vm" -Fix4Library)[-1]
$null=[Reflection.Assembly]::LoadFrom("$RefDir/Newtonsoft.Json.dll")
$req=[Newtonsoft.Json.Linq.JObject]::Parse('{"natural":true}')
try {$fixture::CheckQaActions([Reflection.Assembly]::LoadFrom($QaAssembly),$req)} catch {throw $_.Exception.ToString()}
"QA native actions PASS assembly=$((Get-FileHash $QaAssembly).Hash)"
exit 0
