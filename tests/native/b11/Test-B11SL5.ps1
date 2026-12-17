# Fresh pwsh 7. Compile the actual SL5 rules with the probe driver, offline.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$src = @(Get-ChildItem "$PSScriptRoot/../../../src/Modes/SharedLoot/Rules" -Filter '*.cs' | ForEach-Object FullName)
$src += "$PSScriptRoot/B11Actions.cs","$PSScriptRoot/B11Paired.cs"
Add-Type -Path $src -CompilerOptions '/nullable:annotations','/nowarn:0649'
[B11Paired]::Run()
