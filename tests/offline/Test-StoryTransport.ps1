[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [switch]$Shipped)
# Dedicated offline process. Select the feature identity before loading the DLL.
if ($Shipped) { Remove-Item Env:TC_STORY_PREVIEW -ErrorAction SilentlyContinue }
else { $env:TC_STORY_PREVIEW='1' }
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$refs=@('0Harmony.dll','Steamworks.NET.dll') | ForEach-Object {Join-Path $RefDir $_}
$probe = & "$repo/build/gates/Compile-InMemory.ps1" -Sources @("$PSScriptRoot/fixtures/StoryTransportProbe.cs","$PSScriptRoot/fixtures/StoryTransportCrossings.cs") -References $refs
$type=$probe.GetType('StoryTransportProbe',$true)
$type::Install($assembly)
$shippedBuild='TwinCells-0.5.3-beta.1'
$previewBuild=$shippedBuild+'+story1r5'
# INT8 merge 5 (c76d48c): protocol 108 with the Alpha 4 version, plain and with the same story preview capability.
$int8Build='TwinCells-0.4.0-alpha'
$identity=if($Shipped){$shippedBuild}else{$previewBuild}
$other=if($Shipped){$previewBuild}else{$shippedBuild}
foreach ($tag in 'HELLO','WELCOME') {
    $method=if ($tag -eq 'HELLO') {'BuildHelloLine'} else {'BuildWelcomeLine'}
    $line=$nodeType.GetMethod($method,$static).Invoke($null,$null).TrimEnd()
    Assert-Value ($line -ceq "$tag|113|$identity") "$tag selected identity"
    foreach ($case in @(@(113,$identity,$true),@(19,$identity,$false),@(113,$other,$false),
        @(101,$identity,$false),@(103,$identity,$false),@(107,$identity,$false),@(108,$identity,$false),@(109,$identity,$false),
        @(110,$identity,$false),@(110,'TwinCells-0.5.0-beta.1',$false),@(110,'TwinCells-0.5.0-beta.1+story1r5',$false),
        @(111,$identity,$false),@(111,'TwinCells-0.5.1-beta.1',$false),@(111,'TwinCells-0.5.1-beta.1+story1r5',$false),
        @(112,$identity,$false),@(112,$other,$false),
        @(113,'TwinCells-0.5.1-beta.1',$false),@(113,'TwinCells-0.5.0-beta.1',$false),@(113,'TwinCells-other+story1r3',$false),
        @(113,($shippedBuild+'+story1r2'),$false),@(113,($shippedBuild+'+story1r3'),$false),
        @(113,($shippedBuild+'+story1r1'),$false),@(113,($shippedBuild+'+story1r4'),$false),
        @(101,'TwinCells-0.3.0-alpha.1+story1r2',$false),@(108,$int8Build,$false),@(108,($int8Build+'+story1r5'),$false))) {
        $arguments=@("$tag|$($case[0])|$($case[1])",$tag,0,'','')
        $actual=$nodeType.GetMethod('TryValidateHandshakeLine',$static).Invoke($null,$arguments)
        Assert-Value ($actual -eq $case[2]) "$tag $($case[0]) $($case[1])"
    }
}
$type::Lobby($assembly,$identity,$other)
if ($Shipped) {
    foreach ($backend in 'tcp','in-process','worker') { $type::DefaultBuild((New-TestServer),(New-Client ($backend -ne 'tcp')),$backend) }
    Write-Host 'PASS default build drops STORY on both roles on TCP, in-process Steam and worker'
    Write-Host "PASS shipped identity 113 $identity, 52 HELLO/WELCOME cases and both lobby key pairs"
    exit 0
}
foreach ($backend in 'tcp','in-process','worker') { $type::Run((New-Client ($backend -ne 'tcp')),$backend) }
$type::Host((New-TestServer))
$errorsFound=0
function Case([string]$name,[scriptblock]$body) {
    try { & $body; Write-Host "PASS $name" }
    catch { $script:errorsFound++; Write-Host "FAIL $name $($_.Exception.GetBaseException().Message)"; Write-Verbose $_.Exception.ToString() }
}
Case 'pre-bind replay' { $type::PreBind((New-TestServer),(New-Client $false)) }
Case 'successor FIFO fence and fresh live receipt' { $type::RestartFence((New-TestServer),(New-Client $false),$false) }
Case 'successor misses the client fence when BEGIN floors differ' { $type::RestartFence((New-TestServer),(New-Client $false),$true) }
Case 'framed RUNCOMMIT retires queued story and replay before launch apply' { $type::RunScope((New-TestServer),(New-Client $false)) }
foreach ($mixed in $false,$true) {
    Case "credits consensus and personal disk receipts hostSkipped=$mixed" { $type::CreditsOutcome((New-TestServer),(New-Client $false),$mixed) }
}
Case 'overflow sends one host abort and releases the reservation' { $type::OverflowAndSettlement((New-TestServer),(New-Client $false),$false) }
Case 'crossed consumed award cannot be re-permitted' { $type::OverflowAndSettlement((New-TestServer),(New-Client $false),$true) }
foreach ($evicted in $false,$true) {
    Case "bounded resend evicted=$evicted" { $type::ReplayWindow((New-TestServer),(New-Client $false),$evicted) }
}
foreach ($backend in 'tcp','in-process','worker') {
    Case "$backend successful writes and host-side crossing" { $type::SendAndHostIngress((New-TestServer),(New-Client ($backend -ne 'tcp')),$backend) }
    Case "$backend PAIR admits only the current world and retires queued story and replay" { $type::PairScope((New-TestServer),(New-Client ($backend -ne 'tcp')),$backend) }
}
& "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Shipped
if ($LASTEXITCODE -ne 0 -or $errorsFound) { exit 1 }
Write-Host 'PASS 52 HELLO/WELCOME cases, both lobby key pairs, both roles and three transports, idle STORY1 writes=0'
Write-Host "PASS preview identity 113 $identity"
