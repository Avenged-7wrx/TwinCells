# Fresh pwsh 7. Pure probe state machines, no ModCore, sockets, Steam, native heap or game processes.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot/B11Actions.cs","$PSScriptRoot/B11Checks.cs"
[B11Checks]::Run()
