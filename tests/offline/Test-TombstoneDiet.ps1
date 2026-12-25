# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [ValidateSet('Off','On')][string]$Mode)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
if (!$Mode) {
    $cases = $failures = 0
    foreach ($value in 'Off','On') {
        $log = & "$PSHOME/pwsh.exe" -NoProfile -File $PSCommandPath -Build $Build -RefDir $RefDir -Mode $value
        $code = $LASTEXITCODE
        $log | ForEach-Object { Write-Host $_ }
        if ($log[-1] -notmatch '^cases=(\d+) failures=(\d+)') { throw "Incomplete run, mode=$value" }
        $cases += [int]$Matches[1]
        $failures += [int]$Matches[2]
        if ($code -and [int]$Matches[2] -eq 0) { throw "Unexpected exit $code" }
    }
    Write-Host "TombstoneDiet cases=$cases failures=$failures"
    exit [int]($failures -ne 0)
}
$env:TC_MOB_TOMBSTONE_DIET = if ($Mode -eq 'On') { '1' }
$env:DCCM_MOB_WIRE_TEXT = '1'
$private = [IO.Directory]::CreateTempSubdirectory('tc-diet-').FullName
$env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
$null = [Reflection.Assembly]::LoadFrom($dll)
$proxy = Join-Path $private 'GameProxy.dll'
& (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
# Share PetDamage's peers and managed proxy fields in memory. Capture below SendLineSafe.
$fixture = Get-Content -Raw (Join-Path $PSScriptRoot 'fixtures/PetDamageChecks.cs')
$source = Join-Path $private 'Peers.cs'
$fixture.Replace('public static class PetDamageChecks','public static partial class PetDamageChecks') | Set-Content $source
$probe = Join-Path $private 'Diet.cs'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using dc.en;
using HarmonyLib;

public static partial class PetDamageChecks
{
    static object Value(string name) => FieldOf(ms, name).GetValue(null)!;
    static int Generation => (int)Value("s_levelIdentityToken");
    static bool EmptyPayload(ref string __result) { __result = ""; return false; }
    static int positions, lockedPositions;
    static void CheckLock()
    {
        positions++;
        if (Monitor.IsEntered(Value("Sync"))) lockedPositions++;
    }
    static readonly List<int> applied = new();
    static void Observe(IReadOnlyList<NetNode.MobDie> dies)
    {
        foreach (var d in dies) applied.Add(d.MobIndex);
    }
    static void Sleep(Mob m) { m.isOutOfGame = true; m.isOnScreen = false; }
    static bool Pending(Mob m) => ((HashSet<Mob>)Value("s_pendingCulledMobDeaths")).Contains(m);
    static bool ProxyDeath(Mob __instance)
    {
        Hook_Mob.orig_onDie vanilla = mob => { nativeDies.Add(mob); mob.life = 0; mob.onDieDone = true; };
        Ms("Hook_Mob_onDie", vanilla, __instance);
        return false;
    }

    static void Schedule(bool diet, bool retain)
    {
        var w = NewWorld();
        Use(w.Host);
        var host = w.Host;
        host.Sent.Clear();
        var flush = ms.GetMethod("FlushHostDeathTombstoneResends", Static)!.CreateDelegate<Action<NetNode>>();
        var prefix = Mod.GetType("CoopSyncFixes")!.GetMethod("RetainHostDeathUntilTtl", Static)!.CreateDelegate<Action<NetNode>>();
        var tombs = (IDictionary)Value("s_hostDeathTombstonesBySyncId");
        Ms("Hook_Mob_onDie", NativeOnDie, w.HostEnemy);
        string label = $"diet={diet} retained={retain}";
        Check(host.Sent.Count == 1 && host.Sent[0].StartsWith("MOBDIE|") && tombs.Count == 1, "immediate", label);
        var dies = new List<int>();
        var zeros = new List<int>();
        var decode = Mod.GetType("DeadCellsMultiplayerMod.MobWireBinary")!
            .GetMethod("TryParseMobStatesBase64", Static)!.CreateDelegate<Func<string,List<NetNode.MobStateSnapshot>,bool>>();
        var chunk = new List<NetNode.MobStateSnapshot>();
        string? late = null;
        for (int age = 0; age < 600; age++)
        {
            host.Level.ftime = 100 + age;
            host.Sent.Clear();
            if (retain) prefix(host.Net);
            flush(host.Net);
            flush(host.Net); // repeated in one frame
            foreach (var line in host.Sent)
            {
                if (line.StartsWith("MOBDIE|")) { dies.Add(age); if (age >= 500) late = line; }
                if (line.StartsWith("MOBSTATE2|") && decode(line.TrimEnd()[10..], chunk) &&
                    chunk.Count == 1 && chunk[0].Life == 0 && chunk[0].MaxLife == 100) zeros.Add(age);
            }
        }
        int[] expected = retain ? [0,8,16,24,32,40,56,72,88,104,164,224,284,344,404,464,524,584]
            : diet ? [8,40,120] : Enumerable.Range(0,18).Select(n => n*8).ToArray();
        Check(dies.SequenceEqual(expected), "resend F", label + " " + string.Join(",", dies));
        Check(zeros.SequenceEqual(!retain && diet ? new[]{8} : expected), "zero HP F", label + " " + string.Join(",", zeros));
        Check(tombs.Count == (retain ? 1 : 0), "retention before TTL", label);
        host.Level.ftime = 700;
        flush(host.Net);
        Check(tombs.Count == 0, "expired", label);
        if (!retain) return;
        // A guest bound from MOBREG missed every death through +500F.
        host.Sent.Clear();
        if (late != null) host.Sent.Add(late);
        host.Delivered = 0;
        Sleep(w.Replica);
        Deliver(host, w.Client);
        Ms("ConsumeIncomingMobDies", w.Client.Net);
        Check(Pending(w.Replica) && w.Replica.life == 0, "late guest", late ?? "no retry");
    }

    static void Registry()
    {
        var w = NewWorld();
        Use(w.Host);
        var host = w.Host;
        var times = new List<int>{0}; // NewWorld already sent the first registry
        positions = lockedPositions = 0;
        void Cadence(int from, int to, Action<int> rearm)
        {
            for (int age = from; age <= to; age++)
            {
                host.Level.ftime = 100 + age;
                host.Sent.Clear();
                rearm(age);
                Ms("FlushHostMobRegistry", host.Net);
                if (host.Sent.Any(s => s.StartsWith("MOBREG|"))) times.Add(age);
            }
        }
        void Repeat() => Ms("MarkHostMobRegistryDirtyForRuntimeSpawn");
        void Birth() => Ms("QueueInitialMobSync", w.HostEnemy);
        Cadence(1, 55, age => { if (age > 25) Repeat(); });
        Check(times.SequenceEqual(new[]{0,5,10,15,20,25,40,55}), "bootstrap and re-arms", string.Join(",",times));
        // A burst of births shares one registry per 5F. The guest knows the last of them at most 5F later.
        times.Clear();
        Cadence(56, 72, age => { if (age <= 66) Birth(); });
        Check(times.SequenceEqual(new[]{60,65,70}), "burst of births", string.Join(",",times));
        times.Clear();
        Cadence(73, 100, age => { if (age is 73 or 80) Birth(); });
        Check(times.SequenceEqual(new[]{75,80}), "two births", string.Join(",",times));
        // A birth shortens a waiting repeat, a repeat never delays a waiting birth.
        times.Clear();
        Cadence(101, 140, age =>
        {
            if (age is 101 or 102 or 108 or 121) Repeat();
            if (age is 104 or 107 or 120) Birth();
        });
        Check(times.SequenceEqual(new[]{101,106,111,120,135}), "births between repeats", string.Join(",",times));
        Check(positions > 0 && lockedPositions == 0, "registry position outside Sync", $"locked={lockedPositions}/{positions}");
        host.Sent.Clear();
        host.Level.ftime++;
        var hand = NewMob(typeof(dc.en.mob.boss.giant.Hand), host, host.TeamMob);
        Ms("StampHostBossNetIdLocked", hand, 88);
        Ms("MarkHostMobRegistryDirtyForRuntimeSpawn");
        Ms("FlushHostMobRegistry", host.Net);
        Check(host.Sent.Any(s => s.StartsWith("MOBREG|")), "part birth bypasses cooldown", "one frame later");
        host.Sent.Clear();
        Ms("RememberHostDeathTombstoneLocked", hand, 88, 252.0, 168.0, Generation);
        Ms("FlushHostDeathTombstoneResends", host.Net);
        Check(host.Sent.Any(s => s.StartsWith("MOBDIE|")), "encounter part", "original retry schedule");
        host.Sent.Clear();
        var medusa = NewMob(typeof(dc.en.mob.Medusa), host, host.TeamMob);
        Ms("RememberHostDeathTombstoneLocked", medusa, 89, 252.0, 168.0, Generation);
        Ms("FlushHostDeathTombstoneResends", host.Net);
        Check(host.Sent.Any(s => s.StartsWith("MOBDIE|1|89|")), "story actor without native boss lookup", "Medusa");
    }

    static void BeforeBind()
    {
        var w = NewWorld();
        var registry = w.Host.Sent.First(s => s.StartsWith("MOBREG|"));
        var guest = NewPeer("late", false);
        var native = NewMob(typeof(dc.en.mob.Zombie), guest, guest.TeamMob);
        AddEntity(guest, native);
        Use(guest);
        Ms("ObserveMobRegistrationLocked", guest.Level, native);
        Ms("RebuildMobArray", guest.Level);
        Sleep(native);
        w.Host.Net.SendMobDie(w.NetId, 252, 168, Generation, "Zombie|Zombie");
        Deliver(w.Host, guest);
        Ms("ConsumeIncomingMobDies", guest.Net);
        Check(NetIdOf(native) < 0 && ((HashSet<int>)Value("s_acceptedDeaths")).Contains(w.NetId),
            "death before publication", $"id={NetIdOf(native)}");
        w.Host.Sent.Add(registry);
        Deliver(w.Host, guest);
        Ms("QuiesceForLevelTransition");
        Ms("ConsumeIncomingMobRegistry", guest.Net);
        Check(NetIdOf(native) < 0 && !Pending(native) && native.life == 100,
            "transition holds registry", "no bind or death during teardown");
        Ms("ClearSyncQuiesceAfterRebuild");
        Ms("ConsumeIncomingMobRegistry", guest.Net);
        Check(NetIdOf(native) == w.NetId && native.life == 0 && Pending(native), "late native deferred on bind",
            $"id={NetIdOf(native)} life={native.life} pending={Pending(native)}");
        native.isOnScreen = true;
        native.isOutOfGame = false;
        Ms("TryRunPendingCulledMobDeath", native);
        Ms("TryRunPendingCulledMobDeath", native);
        Check(nativeDies.Count(m => ReferenceEquals(m, native)) == 1 && native.onDieDone && !Pending(native),
            "wake completes once", $"callbacks={nativeDies.Count}");
    }

    static long tick;
    static string Perf()
    {
        var lines = new List<string>();
        tick += 6 * Stopwatch.Frequency;
        Mod.GetType("TwinCells.Diagnostics.PerfCounters")!.GetMethod("TryFlush",Static)!
            .Invoke(null, new object[]{new Action<string>(lines.Add), "Client", tick});
        var line = lines.SingleOrDefault(x => x.Contains(" g=MOB_DIE ")) ?? "";
        Console.WriteLine(line);
        return line + " ";
    }
    static void Consume()
    {
        var w = NewWorld();
        var net = w.Client.Net;
        int id = w.NetId;
        void Batch(params int[] ids)
        {
            applied.Clear();
            foreach (int i in ids) w.Host.Net.SendMobDie(i,252,168,Generation,"Zombie|Zombie");
            Deliver(w.Host, w.Client);
            Ms("ConsumeIncomingMobDies",net);
        }
        Perf();
        Sleep(w.Replica);
        Batch(id);
        Check(Pending(w.Replica) && applied.SequenceEqual(new[]{id}), "first live", "deferred");
        Batch(id);
        Check(applied.SequenceEqual(new[]{id}), "accepted but incomplete", "retry still reaches apply");
        w.Replica.onDieDone = true;
        Batch(91,id,92);
        Check(applied.SequenceEqual(new[]{91,92}), "completed filtered before apply", string.Join(",",applied));
        Ms("QuiesceForLevelTransition");
        Batch(93,94);
        var row = Perf();
        Check(applied.Count == 0 && row.Contains(" quiesced=2 "), "quiescence", "two rows");
        Check(row.Contains(" skipped=1 ") && row.Contains(" liveFirst=1 ") && row.Contains(" unknownFirst=2 "),
            "consume counters", "one live, two unknown, one duplicate");
    }
    static void Buckets()
    {
        var w = NewWorld();
        int id = w.NetId;
        var receipts = ms.GetNestedType("DeathReceipts", BindingFlags.NonPublic);
        var filter = receipts?.GetMethod("FilterLocked",Static)?.CreateDelegate<Action<List<NetNode.MobDie>,long,bool>>();
        Check(filter != null, "typed receipt filter", "compiled method");
        if (filter == null) return;
        var live = new NetNode.MobDie(1,id,0,0,Generation);
        var unknown = new NetNode.MobDie(1,937,0,0,Generation);
        var batch = new List<NetNode.MobDie>(2);
        long now = Stopwatch.Frequency;
        Perf();
        lock (Value("Sync"))
        {
            foreach (int age in new[]{0,1,8,40,120})
            {
                batch.Clear();
                batch.Add(live);
                batch.Add(unknown);
                filter(batch, now + (age*Stopwatch.Frequency + 59)/60, false);
            }
            var row = Perf();
            foreach (string prefix in new[]{"live","unknown"})
                Check(new[]{"First","Lt8","8","40","120"}.All(k => row.Contains($" {prefix}{k}=1 ")),
                    "five receipt buckets", prefix);
            w.Replica.onDieDone = true;
            batch.Clear();
            batch.Add(live);
            filter(batch, now*4, false);
            Check(batch.Count == 1, "completed without acceptance", "first delivery retained");
            Ms("AcceptClientDeathLocked", id);
            var reward = new NetNode.MobDie(1,id,0,0,Generation,"Zombie|Zombie",'T');
            batch.Add(reward);
            filter(batch, now*4, false);
            Check(batch.Count == 1 && batch[0].StoryReward == 'T', "story receipt bypass", "only duplicate skipped");
            Check(Perf().Contains(" dead120=3 "), "dead late", "first timestamp survived flush");
            batch.Clear();
            batch.Add(new NetNode.MobDie(1,id,0,0,Generation+1));
            batch.Add(new NetNode.MobDie(2,id,0,0,Generation));
            filter(batch, now*4, false);
            Check(batch.Count == 2 && Perf().Trim() == "", "outside receipt domain", "old generation or wrong sender");
            batch.Clear();
            batch.Add(new NetNode.MobDie(1,938,0,0,Generation));
            filter(batch,now,true);
            batch.Clear();
            batch.Add(new NetNode.MobDie(1,938,0,0,Generation));
            filter(batch,now+Stopwatch.Frequency,false);
            Check(Perf().Contains(" unknown40=1 "), "discard starts age clock", "unpublished at +60F");
            // A background GC that began earlier takes this thread's half-used 8 KB buffer away in the middle of the loop, and
            // the runtime then counts the unused part as allocated. So none may run here, and the one that runs is waited for.
            var latency = System.Runtime.GCSettings.LatencyMode;
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Batch;
            GC.Collect();
            long start = 0;
            for (int i = -512; i < 8192; i++)
            {
                if (i == 0) start = GC.GetAllocatedBytesForCurrentThread();
                batch.Clear();
                batch.Add(live);
                batch.Add(unknown);
                filter(batch, now*4, false);
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            System.Runtime.GCSettings.LatencyMode = latency;
            Check(bytes == 0 && batch.Count == 1, "8192 mixed duplicate and unknown batches", $"bytes={bytes}");
        }
    }

    public static int DietTests(bool diet)
    {
        Install();
        tick = Stopwatch.GetTimestamp();
        Replace(ms.GetMethod("BuildHostMobStatePayload", Static), nameof(EmptyPayload));
        Replace(ms.GetMethod("WatchHostPartLocked", Static), nameof(Skip));
        Replace(ms.GetMethod("GetMobAnimManager", Static), nameof(Skip));
        Replace(typeof(Mob).GetMethod("onDie", Any), nameof(ProxyDeath));
        Replace(ms.GetMethod("ApplyIncomingMobDies", Static), nameof(Observe));
        Replace(ms.GetMethod("GetWorldX", Static, null, new[]{typeof(dc.Entity)}, null), nameof(CheckLock));
        Schedule(diet, false);
        Schedule(diet, true);
        Registry();
        BeforeBind();
        Consume();
        Buckets();
        Console.WriteLine($"cases={passed+failed} failures={failed}");
        return failed;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8NoBOM
$checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$probe) -References ($refs + $proxy + $dll)
$failed = $checks.GetType('PetDamageChecks',$true)::DietTests($Mode -eq 'On')
exit [int]($failed -ne 0)
