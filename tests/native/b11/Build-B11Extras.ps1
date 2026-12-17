# Compile only. No game paths, staging or launch. Use the same candidate as the
# other two QA mods. -OverlayDir selects the final smoke harness's extra commands.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RefDir,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][string]$TemplateDir,
    [string]$OverlayDir
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Use pwsh 7' }
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../../..")
if (Test-Path -LiteralPath $OutDir) { throw 'Use a fresh output directory' }
$dest = [IO.Directory]::CreateDirectory($OutDir).FullName
$tmp = [IO.Directory]::CreateDirectory("$dest/obj").FullName
$source = @("$PSScriptRoot/B11Actions.cs", "$PSScriptRoot/B11Native.cs",
    "$PSScriptRoot/B11Door.cs", "$PSScriptRoot/B11Boss.cs")
if (!$OverlayDir) {
    $source += "$PSScriptRoot/../shared-loot/CoreQaExtras.cs"
} else {
    # Never edit the evidence harness. Apply just the same three integration
    # points as ../shared-loot/CoreQaExtras.cs to its pinned, extended mailbox.
    $pins = @{
        'CoreQaExtras.cs' = 'DCAAC87EA3B2A7064E413F4DB1CF123EEE104FFD1CA8E8074FD73990F47B9657'
        'ProbeMovement.cs' = '1F1A1A3E79BE900B57B8761A3C4FD0CC164CA86BCD5BC5C430867F1B5B689EC2'
        'ProbeExit.cs' = '59F98506066172A7B42018BFE997FEACBFAD06F5856014CA7FED44EFA39B48E5'
    }
    foreach ($file in $pins.Keys) {
        if ((Get-FileHash -LiteralPath "$OverlayDir/$file").Hash -cne $pins[$file]) { throw "Changed overlay $file" }
    }
    $text = [IO.File]::ReadAllText("$OverlayDir/CoreQaExtras.cs")
    $text = $text.Replace('public sealed class CoreQaExtras', 'public sealed partial class CoreQaExtras').
        Replace('    public CoreQaExtras(ModInfo info)', "    partial void TickB11();`n    partial void RequestB11(JObject request, JObject result);`n    public CoreQaExtras(ModInfo info)").
        Replace('TickDoor(now);', 'TickDoor(now); TickB11();').
        Replace('default: throw new InvalidOperationException("Unknown CoreQaExtras action");',
            'default: RequestB11(request, result); if (result["fixture"] == null) throw new InvalidOperationException("Unknown CoreQaExtras action"); break;')
    [IO.File]::WriteAllText("$tmp/CoreQaExtras.cs", $text)
    $source += "$tmp/CoreQaExtras.cs", "$OverlayDir/ProbeMovement.cs", "$OverlayDir/ProbeExit.cs"
}
$proxy = "$tmp/GameProxy.dll"
& "$repo/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out $proxy
$refs = foreach ($line in Get-Content -LiteralPath "$repo/build/refs-manifest.tsv") {
    $name,$role,$size,$hash = $line.Split([char]9)
    if ($role -ne 'compile' -and !($role -eq 'runtime-source' -and $name -eq 'GameProxy.dll')) { continue }
    $path = if ($role -eq 'compile' -and $name -eq 'GameProxy.dll') { $proxy } else { Join-Path $RefDir $name }
    if ((Get-FileHash -LiteralPath $path).Hash -cne $hash) { throw "Reference pin mismatch $name" }
    if ($role -eq 'compile') { $path }
}
$refs += @(Get-ChildItem "$PSHOME/ref" -Filter '*.dll' | ForEach-Object FullName)
$refs += (Resolve-Path -LiteralPath $Candidate).ProviderPath
"candidate SHA256=$((Get-FileHash -LiteralPath $Candidate).Hash)"
Add-Type -Path $source -ReferencedAssemblies $refs -OutputAssembly "$tmp/extras.dll" -CompilerOptions '/nowarn:1701'
Add-Type -Path "$RefDir/Mono.Cecil.dll"
$mod = [Mono.Cecil.AssemblyDefinition]::ReadAssembly("$tmp/extras.dll")
$identity = [Mono.Cecil.AssemblyDefinition]::ReadAssembly("$TemplateDir/CoreQaExtras.dll")
try {
    $mod.Name.Name = $identity.Name.Name
    $mod.Name.Version = $identity.Name.Version
    $mod.MainModule.Name = 'CoreQaExtras.dll'
    $mod.Write("$dest/CoreQaExtras.dll")
} finally { $mod.Dispose(); $identity.Dispose() }
Copy-Item -LiteralPath "$TemplateDir/modinfo.json" -Destination $dest
foreach ($file in 'extras.dll','GameProxy.dll','CoreQaExtras.cs') {
    $path = Join-Path $tmp $file
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
}
[IO.Directory]::Delete($tmp)
"CoreQaExtras SHA256=$((Get-FileHash -LiteralPath "$dest/CoreQaExtras.dll").Hash) overlay=$([bool]$OverlayDir)"
