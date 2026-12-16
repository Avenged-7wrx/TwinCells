[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

$receive = $nodeType.GetMethod('ReceiveTcpStreamAsync', $instance)
$apply = $nodeType.GetMethod('RunOneReceive', $instance)
foreach ($case in 'kick-and-eof','plain-eof','local-cancel','new-session') {
    $node = New-Client $false
    $cancel = [Threading.CancellationTokenSource]::new()
    $wire = if ($case -ceq 'plain-eof') { '' } else { "KICK`r`nKICK`r`n" }
    $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($wire))
    try {
        $done = $receive.Invoke($node, @($stream, 1, $null, $cancel.Token))
        if ($case -ceq 'plain-eof') {
            Assert-Value $done.IsCompletedSuccessfully 'plain EOF created a terminal control'
        } else {
            Assert-Value (!$done.IsCompleted) 'EOF retired a queued KICK'
            if ($case -ceq 'local-cancel') { $cancel.Cancel() }
            if ($case -ceq 'new-session') { $replacement = New-Client $false }
            if ($case -ceq 'kick-and-eof') {
                Assert-Value ($apply.Invoke($node, @($true)) -ceq 'KICK') 'terminal callback did not run'
            }
            $done.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult() | Out-Null
            Assert-Value ($null -eq $apply.Invoke($node, @($false))) 'duplicate or stale callback'
            if ($case -ceq 'new-session') {
                Assert-Value ($null -eq $apply.Invoke($replacement, @($false))) 'replacement inherited a KICK'
                Assert-Value ([object]::ReferenceEquals($current.GetValue($null), $replacement)) 'old KICK stopped replacement'
            }
        }
        Write-Host "PASS TCP $case"
    } finally {
        $cancel.Cancel()
        $current.SetValue($null, $null)
        $cancel.Dispose()
        $stream.Dispose()
    }
}
