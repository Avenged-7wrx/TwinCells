# Managed readers only. Supply ModuleHost with a real SwitchTable snapshot, without installing modules.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
. (Join-Path $PSScriptRoot 'fixtures/RestartFixture.ps1')
$perf = $assembly.GetType('TwinCells.Diagnostics.PerfCounters').GetMethod('TryFlush',$static)
$lines = [Collections.Generic.List[string]]::new()
$write = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
$hz = [Diagnostics.Stopwatch]::Frequency
# The production window is written on a pool thread. Keep it out of the windows read here.
$assembly.GetType('DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics').GetField('_lastFlushTicks',$static).SetValue($null,[long]4e18)
$window = [Diagnostics.Stopwatch]::GetTimestamp()
function Read-LinkWindow([string]$role='Client') {
    $lines.Clear()
    $script:window += 5 * $hz
    $null = $perf.Invoke($null,@($write,$role,$script:window))
    $lines | Where-Object { $_ -like '* g=LINK *' }
}

$history = $assembly.GetType('TwinCells.Presence.PositionHistory')
$track = [Activator]::CreateInstance($history,$true)
$add = $history.GetMethod('Add',$instance,$null,[type[]]@([long],[double],[double],[long],[long]),$null)
$observe = $add.CreateDelegate([Action[long,double,double,long,long]],$track)
foreach ($seq in 10,11,11,9,14) { $observe.Invoke(0,0,0,0,$seq) }
$history.GetMethod('Clear',$instance).Invoke($track,$null)
foreach ($seq in ([long]::MaxValue-1),[long]::MaxValue,2,3) { $observe.Invoke(0,0,0,0,$seq) }
$sample = Read-LinkWindow
Assert-Value ($sample -like '* poses=7 lost=3 holes=0 *') "gap, duplicate, reorder, cut or positive Int64 wrap [$sample]"
Assert-Value ($null -eq (Read-LinkWindow)) 'LINK leaked across windows'
Write-Host "PASS history $sample"

$dispatch = $nodeType.GetMethod('DispatchReceivedLine',$instance)
$apply = $nodeType.GetMethod('RunOneReceive',$instance)
$encode = $nodeType.GetMethod('BuildPosLine',$static)
$hostRun = $assembly.GetType('TwinCells.Platform.ModuleHost').GetField('s_run',$static)
$oldRun = $hostRun.GetValue($null)
$switchTable = $assembly.GetType('TwinCells.Platform.SwitchTable')
$run = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($hostRun.FieldType)
function Set-Drop([string]$probe,[string]$value) {
    $config = @{ COOP_PROBE=$probe; COOP_QA_RX_DROP=$value }
    $snapshot = $switchTable::Read([Func[string,string]]{ param($name) $config[$name] })
    $run.GetType().GetField('Switches',$instance).SetValue($run,$snapshot)
    $hostRun.SetValue($null,$run)
}
function Send-TestFrame([string]$line,[long]$ticks) {
    $task = $dispatch.Invoke($node,@($line,$ticks,1,$null))
    Assert-Value $task.IsCompletedSuccessfully "unexpected wait for $line"
}
function New-Link([bool]$steam) {
    $script:node = New-Client $steam
    Send-TestFrame 'RESTART|baseline|0|0|0' 0
    $null = Read-LinkWindow
}
function Send-TestPose([long]$seq,[long]$stamp,[long]$arrival,[string]$level='PrisonStart') {
    $pose = $encode.Invoke($null,@(1,10.0,25.0,-1,$level,$seq,0L,0L,0L,$stamp)).TrimEnd()
    Send-TestFrame $pose $arrival
    Assert-Value ($apply.Invoke($node,@($false)) -ceq $pose) "pose $seq missing"
}

Add-Type @'
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
public static class WireContention {
    public static void Check(object gate, Func<string,long,int?,object,ValueTask> send, string line, object counter) {
        var value = counter.GetType().GetField("_value", BindingFlags.NonPublic | BindingFlags.Instance);
        Task reader;
        lock (gate) {
            reader = Task.Run(async () => await send(line, 1, 1, null));
            // Wait for the failed immediate acquisition, then let the same reader proceed.
            if (!SpinWait.SpinUntil(() => (long)value.GetValue(counter) == 1 || reader.IsCompleted, 5000))
                throw new TimeoutException("no failed TryEnter on the reader");
            if (reader.IsCompleted) throw new Exception("reader skipped the held monitor", reader.Exception);
        }
        reader.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }
}
'@

# Install the same classifier prefixes as WireEpoch, so wrapped MOBMOVE and reliable
# MOBSTATE2 exercise the actual sender rules. No transport constructor is invoked.
$wire = $assembly.GetType('CoopSyncFixes')
$harmony = [HarmonyLib.Harmony]::new('tests.offline.link-quality')
$sub = 0
foreach ($name in 'IsDroppableTcpRealtimeLine','IsRealtimeSteamLine','ResolveSteamSendType') {
    # PartsPass emits one entry per target in patch-methods.tsv order.
    $sub++
    $classify = [HarmonyLib.HarmonyMethod]::new($wire.GetMethod("__tcCounter_ClassifyWireInner_$sub",$static))
    $null = $harmony.Patch($nodeType.GetMethod($name,$static),$classify)
}
$envelope = 'MOBEPOCH|0000000000000007|'
$support = & "$repo/build/gates/Compile-InMemory.ps1" -Sources "$PSScriptRoot/fixtures/ReceiveProbeSink.cs" -References @("$RefDir/Serilog.dll","$RefDir/0Harmony.dll")
$reader = $support.GetType('ReceiveProbeSink')
try {
    $core = $nodeType.GetMethod('TryHandleMobTrafficLineCore',$instance)
    $before = [HarmonyLib.HarmonyMethod]::new($wire.GetMethod('ValidateWireReceive',$static))
    $after = [HarmonyLib.HarmonyMethod]::new($wire.GetMethod('ReleaseWireReceive',$static))
    $null = $harmony.Patch($core,$before,$null,$null,$after)
    Set-Drop '' ''
    New-Link $false
    $gate = $nodeType.GetField('_sync',$instance).GetValue($node)
    $send = $dispatch.CreateDelegate([Func[string,long,Nullable[int],object,Threading.Tasks.ValueTask]],$node)
    $contention = $assembly.GetType('TwinCells.Network.ReceiveLog').GetField('Contention',$static).GetValue($null)
    [WireContention]::Check($gate,$send,"${envelope}MOBMOVE|test",$contention)
    Assert-Value ([Threading.Monitor]::TryEnter($gate,1000)) 'WireEpoch finalizer retained the monitor'
    [Threading.Monitor]::Exit($gate)
    Send-TestFrame "${envelope}MOBMOVE|test" 2
    $null = Read-LinkWindow
    $rx = $lines | Where-Object { $_ -like '* g=RX *' }
    Assert-Value ($rx -like '* rxcontention=1') "contended then free monitor [$rx]"
    Write-Host "PASS WireEpoch $rx"

    $holeFailures = 0
    foreach ($steam in $false,$true) {
        Set-Drop '' ''
        $kind = if ($steam) { 2 } else { 1 }
        foreach ($fps in 60,30) {
            New-Link $steam
            foreach ($t in 3,6) { Send-TestFrame PING ($t * $hz) }
            Send-TestPose 1 8000 (7 * $hz)
            # A level change cuts history even if the first new pose is late.
            Send-TestPose 2 10000 (10 * $hz) 'Promenade'
            # First frame at or after 120 ms, with a two-frame sender hitch in the middle.
            $frame = 0
            foreach ($i in 3..10) {
                $frame += [Math]::Ceiling(.12 * $fps)
                if ($i -eq 6) { $frame += 2 }
                Send-TestPose $i (10000 + [Math]::Floor(1000 * $frame / $fps)) (10 * $hz + $frame * $hz / $fps) 'Promenade'
            }
            $sample = Read-LinkWindow
            $ok = $sample -like "*transport=$kind transportMax=$kind poses=10 lost=0 holes=0 *"
            if (!$ok) { $holeFailures++ }
            Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) lobby, load, idle fps=$fps $sample"
        }
        New-Link $steam
        # Two 20 ms sender steps. Exactly 150 ms excess, then one tick over.
        # Interleaved traffic masks both delays from a raw inter-line gap counter.
        Send-TestPose 1 0 ($hz * .01)
        Send-TestFrame PING ($hz * .11)
        Send-TestPose 2 20 ($hz * .18)
        Send-TestFrame PING ($hz * .28)
        Send-TestPose 3 40 ($hz * .35 + 1)
        $sample = Read-LinkWindow
        $ok = $sample -like "*transport=$kind transportMax=$kind poses=3 lost=0 holes=1 *"
        if (!$ok) { $holeFailures++ }
        Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) delivery stall $sample"

        foreach ($probe in '','0','true','01') {
            Set-Drop $probe '100'
            Send-TestFrame 'MOTIONEDGE|1|2|0|1|0|1' $hz
            Assert-Value ($apply.Invoke($node,@($false)) -ceq 'MOTIONEDGE|1|2|0|1|0|1') "drop active with probe=[$probe]"
        }
        foreach ($bad in '0','-1','101','3.5','Burst',' 3') {
            Set-Drop '1' $bad
            Send-TestFrame 'MOTIONEDGE|1|2|0|1|0|1' $hz
            Assert-Value ($apply.Invoke($node,@($false)) -ceq 'MOTIONEDGE|1|2|0|1|0|1') "armed malformed [$bad]"
        }
        Set-Drop '1' '100'
        New-Link $steam
        $reader::Feed($node,$steam,"MOTIONEDGE|1|2|0|1|0|1`nATK|1|sword`n1|10|20|1|PrisonStart|1`n",$null,1)
        Assert-Value ($apply.Invoke($node,@($false)) -ceq 'ATK|1|sword' -and $null -eq $apply.Invoke($node,@($false))) "adapter steam=$steam dropped or reordered reliable traffic"
        Assert-Value ((Read-LinkWindow) -like '* qaDrop=2 rttN=0 *') 'adapter did not drop pose and motion edge'
        foreach ($line in 'ATK|1|sword','ANIM|1|roll','HEADANIM|1|roll','MOBDRAW|1','MOBDIE|1|2','MOBREG|1|2','MOBEVENT|1|2','MOBSTATE|1','MOBSTATE2|1',
            "${envelope}MOBSTATE2|1",'HP|1|2','INTERDOOR|1|x','LOOT_SPAWN|x','PING','EXITCOMMIT|x') {
            Send-TestFrame $line 1
        }
        $reliable = Read-LinkWindow
        Assert-Value ($reliable -like '* qaDrop=0 rttN=0 *' -and $apply.Invoke($node,@($false)) -ceq 'ATK|1|sword') "reliable line dropped [$reliable]"
        foreach ($line in 'MOTIONEDGE|1|2|0|1|0|1','MOBMOVE|1',"${envelope}MOBMOVE|1",'INTERELEVSTATE|1') {
            Send-TestFrame $line 2
        }
        $realtime = Read-LinkWindow
        Assert-Value ($realtime -like "* transport=$kind * qaDrop=4 rttN=0 *") "all-drop transport or realtime classification [$realtime]"
        Write-Host "PASS steam=$steam exact probe, invalid values and reliable exemption"

        foreach ($mode in '1','3','burst') {
            Set-Drop '1' $mode
            New-Link $steam
            $missing = [Collections.Generic.List[int]]::new()
            for ($i=1; $i -le 101; ++$i) {
                $pose = $encode.Invoke($null,@(1,[double]$i,25.0,-1,'PrisonStart',[long]$i,0L,0L,0L,[long]$i)).TrimEnd()
                Send-TestFrame $pose ($i * $hz / 100)
                if ($null -eq $apply.Invoke($node,@($false))) { $missing.Add($i) }
                Send-TestFrame 'MOTIONEDGE|1|2|0|1|0|1' ($i * $hz / 100)
                $null = $apply.Invoke($node,@($false))
            }
            $sample = Read-LinkWindow
            $expected = switch ($mode) { '1' { '100' } '3' { '34,67,100' } 'burst' { '50,51,52' } }
            $n = $missing.Count
            Assert-Value (($missing -join ',') -ceq $expected -and
                $sample -like "* poses=$(101-$n) lost=$n holes=0 txRefused=0 qaDrop=$(2*$n) rttN=0 *") "mode=$mode missing=$missing [$sample]"
            Write-Host "PASS mode=$mode $sample"
        }
    }
    Assert-Value ($holeFailures -eq 0) "$holeFailures/6 pose timing cases failed"
    Set-Drop '1' '100'
    $server = New-TestServer
    $peer = New-TestPeer 401 2
    $nodeType.GetField('_steamClients',$instance).GetValue($server).Add(2,$peer)
    $reader::Feed($server,$true,"MOTIONEDGE|2|2|0|1|0|1`nMOBHIT|2|1|4|5|6`n",$peer,2)
    Assert-Value ($apply.Invoke($server,@($false)) -ceq 'MOBHIT|2|1|4|5|6') 'host missed reliable hit'
    $hostLine = Read-LinkWindow Host
    Assert-Value ($hostLine -like '* g=LINK role=Host transport=2 * qaDrop=1 rttN=0 *' -and
        ($lines -like '* g=RX role=Host * rxbacklogMax=1 *')) 'host counter windows'
    Write-Host "PASS host $hostLine"
} finally {
    $hostRun.SetValue($null,$oldRun)
    $current.SetValue($null,$null)
}

# Bind once, then measure managed writer allocations without PowerShell or reflection in the loop.
Add-Type @'
using System;
public static class LinkAllocations {
    public static long Measure(Action<long,double,double,long,long> add) {
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (long i = 1; i <= 100000; ++i) {
            add(i*System.Diagnostics.Stopwatch.Frequency, 1, 1, i, 2*i);
        }
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
}
'@
$null = [LinkAllocations]::Measure($observe)
$history.GetMethod('Clear',$instance).Invoke($track,$null)
$bytes = [LinkAllocations]::Measure($observe)
Assert-Value ($bytes -eq 0) "LINK writers allocated $bytes bytes"
Write-Host "PASS LINK hot writers bytes=$bytes"
