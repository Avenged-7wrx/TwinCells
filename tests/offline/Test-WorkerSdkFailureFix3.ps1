[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')

# Replace the managed SDK entry point before invoking the isolated worker's command handler.
Add-Type -TypeDefinition @'
public static class WorkerSdkRejection
{
    public static bool Throw;
    public static int Calls;
    public static bool Reject(ref bool __result)
    {
        Calls++;
        if (Throw) throw new System.IO.IOException("injected SDK exception");
        __result = false;
        return false;
    }
}
'@
$harmony = [HarmonyLib.Harmony]::new('TwinCells.Offline.WorkerSdkRejection')
$prefix = [HarmonyLib.HarmonyMethod]::new([WorkerSdkRejection].GetMethod('Reject'))
$target = [Steamworks.SteamNetworking].GetMethod('SendP2PPacket')
$null = $harmony.Patch($target, $prefix)
$worker = $assembly.GetType('DeadCellsMultiplayerMod.SteamP2PWorker', $true)
$handle = $worker.GetMethod('HandleCommand', $static)
$command = [Activator]::CreateInstance($assembly.GetType('DeadCellsMultiplayerMod.WorkerCommand', $true), $true)
$command.Type = 'send'
$command.SteamId = 202
$command.Channel = 1
$command.Payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('MOBDIE|fixture'))
$failures = @()
foreach ($reliable in $true,$false) {
    $command.SendType = if ($reliable) { 'k_EP2PSendReliable' } else { 'k_EP2PSendUnreliable' }
    foreach ($throw in $false,$true) {
        [WorkerSdkRejection]::Throw = $throw
        $callsBefore = [WorkerSdkRejection]::Calls
        $memory = [IO.MemoryStream]::new()
        $writer = [IO.StreamWriter]::new($memory, [Text.UTF8Encoding]::new($false))
        try {
            $handled = $handle.Invoke($null, @($command, $writer, 'host', [uint64]0, [uint64]0, $true))
            $event = [Text.Encoding]::UTF8.GetString($memory.ToArray()) | ConvertFrom-Json
            $expected = if ($reliable) { 'reliableWriteFailed' } else { 'warn' }
            Write-Host "reliable=$reliable exception=$throw event=$($event.Type) account=$($event.SteamId) error=$($event.Error)"
            $calls = [WorkerSdkRejection]::Calls - $callsBefore
            $expectedCalls = if ($reliable -and !$throw) { 3 } else { 1 }
            if ($calls -ne $expectedCalls -or $handled -eq $reliable -or $event.Type -cne $expected -or ($reliable -and $event.SteamId -ne 202) -or
                !$event.Error -or ($throw -and $event.Error -notmatch 'injected SDK exception')) {
                $failures += "$($command.SendType)/exception=$throw"
            }
        } finally {
            $writer.Dispose()
            $memory.Dispose()
        }
    }
}
Assert-Value (!$failures.Count) "worker SDK rejection did not reach the correct failure channel ($($failures -join ', '))"
Write-Host 'PASS worker SDK reliable false/exception identified the peer in both events; transient failures remained warnings'
