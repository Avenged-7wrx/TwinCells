[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
# Compiled Boot hook and real move queue, with PetDamage's two managed peers and native field doubles.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-early-move-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $product = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
    $source = Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs'
    $probe = Join-Path $private 'EarlyMoveProbe.cs'
    @'
using System;
using System.Runtime.CompilerServices;
using DeadCellsMultiplayerMod;
using HarmonyLib;

public static class EarlyMoveProbe
{
    static readonly ModEntry Entry = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
    static readonly Action<dc.Hook_Boot.orig_update, dc.Boot, double> Update =
        AccessTools.Method(typeof(ModEntry), "hook_boot_update")
            .CreateDelegate<Action<dc.Hook_Boot.orig_update, dc.Boot, double>>(Entry);
    public static int Takes, Applies;
    public static bool Fault, Cinematic, Slow;
    public static int Warnings, Activations;
    sealed class Capture : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent entry)
        {
            if (entry.Level == Serilog.Events.LogEventLevel.Warning &&
                entry.Exception?.Message == "test move failure" &&
                entry.MessageTemplate.Text.StartsWith("[MobSync] early", StringComparison.Ordinal))
                Warnings++;
        }
    }
    static bool ReadCinematic(ref bool __result) { __result = Cinematic; return false; }
    static bool Activation() { Activations++; return false; }
    static void Take() => Takes++;
    static void Apply()
    {
        Applies++;
        if (Fault) throw new InvalidOperationException("test move failure");
        if (Slow) for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < 20;) { }
    }
    public static void Install(Type sync, NetNode net)
    {
        var h = new Harmony("TwinCells.Offline.EarlyMoveConsume");
        var log = new Serilog.LoggerConfiguration().WriteTo.Sink(new Capture()).CreateLogger();
        AccessTools.Field(typeof(NetNode), "_log").SetValue(net, log);
        h.Patch(AccessTools.Method(typeof(CoopSyncFixes), "HoldConsumeForCinematic"),
            new HarmonyMethod(typeof(EarlyMoveProbe), nameof(ReadCinematic)));
        h.Patch(AccessTools.Method(typeof(CoopSyncFixes), "EnsureClientActivation"),
            new HarmonyMethod(typeof(EarlyMoveProbe), nameof(Activation)));
        h.Patch(AccessTools.Method(typeof(NetNode), "TryConsumeMobMoves"),
            new HarmonyMethod(typeof(EarlyMoveProbe), nameof(Take)));
        h.Patch(AccessTools.Method(sync, "ApplyIncomingHostMobMoves"),
            new HarmonyMethod(typeof(EarlyMoveProbe), nameof(Apply)));
    }
    public static long EmptyBytes(Type sync, NetNode net)
    {
        var owner = sync.Assembly.GetType(sync.Namespace + ".EarlyMoveConsume");
        if (owner == null) return -1;
        var method = AccessTools.Method(owner, "ConsumeEarlyHostMobMoves");
        var consume = method.CreateDelegate<Action<NetNode>>();
        for (int i = 0; i < 256; i++) consume(net);
        Takes = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++) consume(net);
        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
    // Stop at the native boundary. No clipboard, input, camera or game code.
    sealed class NativeBoundary : Exception { }
    public static void Boot(NetNode net)
    {
        AccessTools.Field(typeof(ModEntry), "_netRole").SetValue(Entry,
            AccessTools.Field(typeof(NetNode), "_role").GetValue(net));
        Takes = Applies = 0;
        try { Update((self, dt) => throw new NativeBoundary(), null, 0.016); }
        catch (NativeBoundary) { return; }
        throw new Exception("native update skipped or its exception swallowed");
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
    $trace = $checks.GetType('EarlyMoveProbe',$true)
    $peer = $checks.GetType('PetDamageChecks',$true)
    $sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
    $static = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $inst = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $incoming = [NetNode].GetMethod('ApplyMobTraffic',$inst)
    $reader = [NetNode].GetMethod('TryHandleFastPathLine',$inst)
    $script:passed = $script:failed = 0
    function Assert-Move([bool]$ok, [string]$name) {
        if (!$ok) { $script:failed++; Write-Host "FAIL $name"; return }
        $script:passed++
        Write-Host "PASS $name"
    }
    function Send-Move([int]$time, [string]$anim='', [int]$generation=$gen) {
        $line = "MOBMOVE|$id,$(250+$time),168,-1,$generation,$anim,$time,2,1"
        if (!$reader.Invoke($net,@($line,$null))) { throw "Missed fast path $line" }
    }
    function Send-State([int]$life, [int]$time) {
        $line = "MOBSTATE|$id,252,168,1,$life,100,$gen,old,,,$time,0,0"
        if (!$incoming.Invoke($net,@($line,1,$false,$null,$null))) { throw "Rejected $line" }
    }
    function Read-Late { $peer.GetMethod('Frame',$static).Invoke($null,@($world.Client)) }
    function Get-Rows([string]$name) {
        $q = [NetNode].GetField('_pendingMob'+$name,$inst).GetValue($net)
        return ,$q.GetType().GetField('_items',$inst).GetValue($q)
    }
    function Test-Hold($field,$owner,$value,[string]$label,[int]$takes=0) {
        $saved = $field.GetValue($owner)
        try {
            $field.SetValue($owner,$value)
            $trace::Boot($net)
            Assert-Move ($trace::Takes -eq $takes -and !$trace::Applies -and (Get-Rows Moves).Count -eq 1) $label
        } finally { $field.SetValue($owner,$saved) }
    }
    function Start-Guest {
        $script:world = $peer.GetMethod('NewWorld',$static).Invoke($null,@($null,$null))
        $script:net = $world.Client.Net
        $script:mob = $world.Replica
        $script:id = $world.NetId
        $script:gen = $sync.GetField('s_levelIdentityToken',$static).GetValue($null)
        $script:targets = $sync.GetField('clientMobTargets',$static).GetValue($null)
        $script:inbox = [NetNode].GetProperty('ClientReceive',$inst).GetValue($net)
        $net.ClearMobSyncQueues()
    }
    # Production framing handoff, including the MOVE bypass, followed by B15's FIFO callback.
    $dispatch = [NetNode].GetMethod('DispatchTransportLine',$inst)
    $drain = [NetNode].GetMethod('RunOneReceive',$inst)
    function Send-Wire([string]$line) {
        $dispatch.Invoke($net,@($line,1,$null)).GetAwaiter().GetResult() | Out-Null
    }
    function Read-Wire([string]$line) {
        $actual = $drain.Invoke($net,@($false))
        if ($actual -cne $line) { throw "Expected $line at FIFO head, got $actual" }
    }
    function Get-MobCount($queue=$inbox) {
        $property = $queue.GetType().GetProperty('OrderedMobCount',$inst)
        if (!$property) { return -1 } # original B20
        return $property.GetValue($queue)
    }
    function Get-Depth($queue=$inbox) { $queue.GetType().GetProperty('Count',$inst).GetValue($queue) }
    function Get-Line($item) { $item.GetType().GetField('Line',$inst).GetValue($item) }
    function Read-Rx {
        $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
        $lines = [Collections.Generic.List[string]]::new()
        $sink = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
        $now = [Math]::Max([Diagnostics.Stopwatch]::GetTimestamp(),$perf.GetField('_lastFlush',$static).GetValue($null))
        $null = $perf.GetMethod('TryFlush',$static).Invoke($null,@($sink,'Client',($now + 6L * [Diagnostics.Stopwatch]::Frequency)))
        return ($lines -like '* g=RX *') -join ' '
    }
    # What FRAME reports after a frame whose own mob consumer took 1 ms.
    function Read-ConsumeMs {
        $counters = $product.GetType('DeadCellsMultiplayerMod.Tools.FrameCounters',$true)
        $null = $counters.GetMethod('MobSync',$static).Invoke($null,@(1.0,0.0))
        $perf = $product.GetType('TwinCells.Diagnostics.PerfCounters',$true)
        $lines = [Collections.Generic.List[string]]::new()
        $sink = $lines.GetType().GetMethod('Add').CreateDelegate([Action[string]],$lines)
        $now = [Math]::Max([Diagnostics.Stopwatch]::GetTimestamp(),$perf.GetField('_lastFlush',$static).GetValue($null))
        $null = $perf.GetMethod('TryFlush',$static).Invoke($null,@($sink,'Client',($now + 6L * [Diagnostics.Stopwatch]::Frequency)))
        if (($lines -join ' ') -notmatch ' g=FRAME .*?\bconsumeMsMax=([\d.]+)') { throw "No consumeMsMax in $lines" }
        return [double]::Parse($Matches[1],[cultureinfo]::InvariantCulture)
    }
    $peer.GetMethod('Install',$static).Invoke($null,$null)
    Start-Guest
    Send-State 90 10
    Read-Late
    Assert-Move ($targets[$mob].Time -eq 10 -and $mob.life -eq 90) 'real registry binding and initial state'
    $trace::Install($sync,$net)
    $bytes = $trace::EmptyBytes($sync,$net)
    Assert-Move ($trace::Takes -eq 4096 -and $bytes -eq 0) "empty guest takes=$($trace::Takes) bytes=$bytes"

    Send-Move 19 run
    Send-Move 20
    Assert-Move ((Get-Rows Moves).Count -eq 1) 'reader folded both moves'
    Test-Hold ([NetNode].GetField('_role',$inst)) $net ([NetNode].GetField('_role',$inst).GetValue($world.Host.Net)) 'host leaves queue untouched'
    Test-Hold ([NetNode].GetField('_cts',$inst)) $net $null 'disconnected guest'
    Test-Hold ([NetNode].GetField('HostMobSyncDisabled',$inst)) $net $true 'mob sync disabled'
    Test-Hold ($sync.GetField('s_levelIdentityReady',$static)) $null $false 'identity unavailable'
    Test-Hold ($sync.GetField('s_syncQuiescedUntilTicks',$static)) $null ([long]::MaxValue) 'transition holds queue'
    Test-Hold ([NetNode].GetField('_restartBarrierPending',$inst)) $net $true 'restart held inside existing consumer' 1

    Send-State 73 15
    $trace::Boot($net)
    Assert-Move ($trace::Takes -eq 1 -and $trace::Applies -eq 1) 'one take and one apply before native update'
    Assert-Move ($targets[$mob].X -eq 270 -and $targets[$mob].Time -eq 20 -and $targets[$mob].AnimPayload -ceq 'run') 'native boundary sees folded pose and animation'
    Assert-Move ((Get-Rows States).Count -eq 1 -and $mob.life -eq 90) 'state and HP wait for late pass'
    Read-Late
    Assert-Move ($trace::Applies -eq 1 -and $mob.life -eq 73 -and $targets[$mob].Time -eq 20) 'no second apply, stale pose still updates HP'
    Send-Move 21
    $trace::Boot($net)
    Assert-Move ($trace::Takes -eq 1 -and $targets[$mob].Time -eq 21) 'next frame consumes again'
    Send-Move 22
    Read-Late
    Assert-Move ($trace::Applies -eq 2 -and $targets[$mob].Time -eq 22) 'later arrival consumed in the same frame'
    $trace::Boot($net)
    Assert-Move (!$trace::Applies) 'empty queue does not replay the last move'
    # This pass runs before the native update, and its time belongs to the consumeMs of the same frame (docs/log-grammar.md).
    $timers = $product.GetType('CoopDiagTimers',$true).GetField('Enabled')
    $timers.SetValue($null,$true); $trace::Slow = $true
    try {
        $null = Read-ConsumeMs
        Send-Move 22
        $trace::Boot($net)
        $slow = Read-ConsumeMs
        $trace::Boot($net)
        $idle = Read-ConsumeMs
        Assert-Move ($slow -ge 20 -and $slow -lt 1000 -and $idle -lt 5) "consumeMs has the early pass of its frame, once ($slow ms, next frame $idle ms)"
    } finally { $timers.SetValue($null,$false); $trace::Slow = $false }
    Send-Move 23 '' ($gen -bxor 1)
    $trace::Boot($net)
    Assert-Move ($trace::Applies -eq 1 -and $targets[$mob].Time -eq 22) 'wrong generation still rejected'

    # Sentinels must survive until the late pass, but all seven queues clear on recovery.
    $other = 'Registry','States','Attacks','Dies','Hits','Draws'
    foreach ($name in $other) {
        $rows = Get-Rows $name
        $rows.Add([Activator]::CreateInstance($rows.GetType().GetGenericArguments()[0]))
    }
    Send-Move 24
    $trace::Boot($net)
    foreach ($name in $other) { Assert-Move ((Get-Rows $name).Count -eq 1) "$name untouched before native" }
    Send-Move 25
    $trace::Fault = $true
    try { $trace::Boot($net) } finally { $trace::Fault = $false }
    Assert-Move ($trace::Applies -eq 1 -and $targets[$mob].Time -eq 24) 'apply exception contained, native update reached'
    foreach ($name in $other + 'Moves') { Assert-Move (!(Get-Rows $name).Count) "recovery cleared $name" }
    Send-Move 26
    $trace::Boot($net)
    Assert-Move ($targets[$mob].Time -eq 26) 'registry survives, next frame recovers'
    # A second failure in the same three-second window must not flood the log.
    Send-Move 27
    $trace::Fault = $true
    try { $trace::Boot($net) } finally { $trace::Fault = $false }
    Assert-Move ($trace::Applies -eq 1 -and $trace::Warnings -eq 1) 'two failed frames produce one warning with the exception'

    Start-Guest
    Send-State 95 1
    Read-Late
    $null = Read-Rx
    $hit = "MOBSTATE|$id,252,168,1,71,100,$gen,hit,,,3,0,0"
    Send-Wire $hit
    Send-Wire "MOBMOVE|$id,254,168,-1,$gen,,4,2,1"
    $trace::Boot($net)
    Assert-Move (!$trace::Takes -and (Get-Rows Moves).Count -eq 1 -and $targets[$mob].Time -eq 1) 'undrained STATE defers the early take'
    $rx = Read-Rx
    Assert-Move ($rx -match '\brxmobdefer=1\b') "one ordered skip [$rx]"
    Read-Wire $hit
    Read-Late
    Assert-Move ($targets[$mob].AnimPayload -ceq 'hit' -and $targets[$mob].Time -eq 4 -and
        $targets[$mob].Dir -eq -1 -and $mob.life -eq 71 -and $targets[$mob].Life -eq 71) 'STATE hit and HP survive the newer blank MOVE'

    $run = "MOBSTATE|$id,252,168,1,65,100,$gen,run,,,11,0,0"
    Send-Wire "MOBMOVE|$id,260,168,1,$gen,atk,10,2,1"
    Send-Wire $run
    Send-Wire "MOBMOVE|$id,262,168,1,$gen,,12,2,1"
    Assert-Move ((Get-Rows Moves)[0].AnimPayload -ceq 'atk') 'B18 carried atk before STATE entered the typed queue'
    $trace::Boot($net)
    Read-Wire $run
    Read-Late
    Assert-Move ($targets[$mob].AnimPayload -ceq 'run' -and $targets[$mob].Time -eq 12 -and $mob.life -eq 65) 'STATE 11 strips carried MOVE 10 atk from blank MOVE 12'
    Assert-Move ((Get-MobCount) -eq 0) 'ordinary drains leave no ordered mobs'

    $registry = ($world.Host.Sent | Where-Object { $_ -like 'MOBREG|*' } | Select-Object -First 1).Trim()
    $sync.GetMethod('ResetMobTrackingLocked',$static).Invoke($null,@('level_dispose_after_orig'))
    $null = $sync.GetMethod('ObserveMobRegistrationLocked',$static).Invoke($null,@($world.Client.Level,$mob))
    $rebuilt = $sync.GetMethod('RebuildMobArray',$static).Invoke($null,@($world.Client.Level))
    $lookup = $peer.GetMethod('NetIdOf',$static)
    Assert-Move ($rebuilt -and $lookup.Invoke($null,@($mob)) -lt 0 -and !$targets.ContainsKey($mob)) 'guest starts unbound before registry replay'
    $birth = "MOBSTATE|$id,252,168,1,60,100,$gen,idle,,,15,0,0"
    Send-Wire $registry
    Send-Wire $birth
    Send-Wire "MOBMOVE|$id,266,168,1,$gen,,16,2,1"
    $trace::Boot($net)
    Assert-Move ((Get-MobCount) -eq 2 -and !$trace::Takes) 'both REG and STATE block early MOVE'
    Read-Wire $registry
    Assert-Move ((Get-MobCount) -eq 1) 'a partial drain preserves the remaining STATE'
    Read-Wire $birth
    Read-Late
    Assert-Move ($lookup.Invoke($null,@($mob)) -eq $id -and $targets.ContainsKey($mob) -and
        $targets[$mob].AnimPayload -ceq 'idle' -and $targets[$mob].Time -eq 16 -and $mob.life -eq 60) 'MOBREG binds before STATE creates the target and MOVE advances it'

    $ordinary = 'ANIM|1|roll|2|1'
    Send-Wire $ordinary
    Send-Wire "MOBMOVE|$id,267,168,1,$gen,,17,2,1"
    $trace::Boot($net)
    Assert-Move ($trace::Applies -eq 1 -and $targets[$mob].Time -eq 17) 'unrelated FIFO work allows MOVE before orig'
    $take = $inbox.GetType().GetMethod('TryTake',$inst)
    $done = $inbox.GetType().GetMethod('Applied',$inst)
    $argsTake = @($false,$null)
    if (!$take.Invoke($inbox,$argsTake) -or (Get-Line $argsTake[1]) -cne $ordinary) { throw 'early path touched unrelated FIFO work' }
    $done.Invoke($inbox,$null)

    # Invoke the real part 19 prefix. Only the native cinematic read and activation are doubled.
    $fixes = $product.GetType('CoopSyncFixes',$true)
    $prefix = $fixes.GetMethod('WaitForManifestBindings',$static)
    $wire = $fixes.GetField('WireStates',$static).GetValue($null).GetOrCreateValue($net)
    $wire.ClientTicket = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($fixes.GetNestedType('WireTicket','NonPublic'))
    $wire.ClientOpen = $true
    $trace::Cinematic = $true
    $allowed = $prefix.Invoke($null,@($net))
    Send-Move 18
    $trace::Boot($net)
    Assert-Move (!$allowed -and !$trace::Takes -and (Get-Rows Moves).Count -eq 1) 'cinematic hold covers early MOVE'
    $trace::Cinematic = $false
    $wire.ClientOpen = $false
    $allowed = $prefix.Invoke($null,@($net))
    $trace::Boot($net)
    Assert-Move (!$allowed -and !$trace::Takes -and (Get-Rows Moves).Count -eq 1) 'wire hold covers early MOVE'
    $wire.ClientOpen = $true
    $join = $fixes.GetField('WorldJoins',$static).GetValue($null).GetOrCreateValue($net)
    $null = $fixes.GetField('ClientConnections',$static).GetValue($null).GetOrCreateValue($net)
    $join.ActivationOnly = $true
    $allowed = $prefix.Invoke($null,@($net))
    $trace::Boot($net)
    Assert-Move (!$allowed -and !$trace::Takes -and (Get-Rows Moves).Count -eq 1) 'pending activation holds early MOVE'
    $join.Complete = $true
    $allowed = $prefix.Invoke($null,@($net))
    $trace::Boot($net)
    Assert-Move ($allowed -and $targets[$mob].Time -eq 18 -and $trace::Applies -eq 1 -and $trace::Activations -eq 3) 'last verdict reopens without early activation'

    # Include envelopes parked by a boss prerequisite.
    $epoch = 'MOBEPOCH|test|'
    Send-Wire ($epoch + 'MOBMOVE|bad')
    Assert-Move ((Get-Depth) -eq 0 -and (Get-MobCount) -eq 0) 'epoch MOVE bypasses ordered accounting'
    Send-Wire ($epoch + $hit)
    Send-Wire ($epoch + $registry)
    $boss = @($null)
    $taken = $inbox.GetType().GetMethod('TryTakeBossRegistry',$inst).Invoke($inbox,$boss)
    Assert-Move ($taken -and (Get-Line $boss[0]) -ceq ($epoch + $registry) -and (Get-MobCount) -eq 1) 'registry bypass still counts the parked state'
    $done.Invoke($inbox,$null)
    $argsTake = @($false,$null)
    Assert-Move ($take.Invoke($inbox,$argsTake) -and (Get-Line $argsTake[1]) -ceq ($epoch + $hit) -and (Get-MobCount) -eq 0) 'parked state decrements only on removal'
    $done.Invoke($inbox,$null)
    $kinds = 'MOBSTATE2','mobstate','MOBDIE','MOBEVENT','MOBATK','MOBATTACK','MOBHIT','MOBDRAW','MOBEPOCH'
    foreach ($kind in $kinds) { Send-Wire "$kind|payload" }
    Assert-Move ((Get-MobCount) -eq $kinds.Count) 'binary, lowercase, death, event, attack, hit, draw and epoch lines counted'
    $oldInbox = $inbox
    Start-Guest
    Send-State 90 1
    Read-Late
    Send-Move 2
    $trace::Boot($net)
    Assert-Move ($targets[$mob].Time -eq 2 -and (Get-MobCount) -eq 0) 'another link is independent of the backlog'
    $null = $oldInbox.GetType().GetMethod('Retire',$inst).Invoke($oldInbox,$null)
    Assert-Move ((Get-Depth $oldInbox) -eq 0 -and (Get-MobCount $oldInbox) -eq 0) 'retiring the old link clears the counter'
    if ($script:failed) { throw "EarlyMoveConsume failures=$script:failed passed=$script:passed" }
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    $path = (Resolve-Path -LiteralPath $private).ProviderPath
    if ([IO.Path]::GetDirectoryName($path) -ine $temp -or [IO.Path]::GetFileName($path) -notlike 'tc-early-move-*') {
        throw 'Unexpected early move fixture root'
    }
    Remove-Item -LiteralPath $path -Recurse -Force
}
Write-Host "EarlyMoveConsume PASS checks=$script:passed"
