# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# Managed dirty queues and real encoders. No sockets, SDK calls or native actors.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir,
    [ValidateSet('Binary','Text')][string]$WireMode)
$ErrorActionPreference = 'Stop'
if (!$WireMode) {
    $checks = $passed = $failed = 0
    foreach ($mode in 'Binary','Text') {
        $lines = @(& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -WireMode $mode)
        $code = $LASTEXITCODE
        $lines
        if ($lines[-1] -notmatch '^MOB-BUDGET checks=(\d+) passed=(\d+) failed=(\d+)$') { throw "Incomplete $mode run (exit $code)" }
        $checks += [int]$Matches[1]
        $passed += [int]$Matches[2]
        $failed += [int]$Matches[3]
        if ($code -and [int]$Matches[3] -eq 0) { throw "Unexpected $mode exit $code" }
    }
    Write-Output "MOB-BUDGET checks=$checks passed=$passed failed=$failed"
    exit [int]($failed -ne 0)
}
# A legacy text override must leave both the v4 budget and sender unchanged.
$textMode = $WireMode -eq 'Text'
$env:DCCM_MOB_WIRE_TEXT = if ($textMode) { '1' } else { $null }
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "MOB-BUDGET SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-mob-budget-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $null
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/MobBudgetChecks.cs"
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using Steamworks;
using TwinCells.Diagnostics;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Move = NetNode.MobMoveSnapshot;
using Draw = NetNode.MobDraw;
using State = NetNode.MobStateSnapshot;

public static class MobBudgetChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.MobBudget");
    static readonly List<string> Lines = new();
    static readonly Mob Actor = Blank<Mob>();
    static readonly Type Epoch = typeof(NetNode).Assembly.GetType("CoopSyncFixes", true)!;
    static readonly object Widest = Ticket(long.MaxValue, int.MaxValue, int.MaxValue);
    static readonly object Typical = Ticket(1, 12345, 100);
    // MOBMOVE2 rows of one captured line, as a guest on floor 1 reads them.
    static List<Move> Rows(string line)
    {
        var rows = new List<Move>();
        if (!line.StartsWith(MobMoveBinary.MoveTag) || !MobMoveBinary.TryReadMoves(line.AsSpan(MobMoveBinary.MoveTag.Length).TrimEnd('\n'), rows) ||
            !MobMoveBinary.Bind(rows, 1, 12345)) rows.Clear();
        return rows;
    }
    static readonly Func<Draw,int,int> DrawBytes = AccessTools.Method(typeof(MS), "EstimateMobDrawWireBytes")
        .CreateDelegate<Func<Draw,int,int>>();
    static Move[] input = [];
    static int checks, failures;
    static long now = Stopwatch.GetTimestamp();

    static void Check(bool ok, string why)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + why);
    }
    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static object Ticket(long epoch, int generation, int floor) => Activator.CreateInstance(
        AccessTools.Inner(Epoch, "WireTicket"), new string('a',32), epoch, generation, floor, new string('b',32))!;
    static int Bytes(string line, object ticket)
    {
        AccessTools.Field(ticket.GetType(), "Index").SetValue(ticket, ReferenceEquals(ticket, Typical) ? 7UL : ulong.MaxValue);
        AccessTools.Field(ticket.GetType(), "Transfer").SetValue(ticket, 5L);
        var stamped = (string)AccessTools.Method(Epoch, "EncodeWire").Invoke(null, [ticket, line])!;
        var framed = ProtocolWire.EncodeLine(stamped, 1 << 20);
        if (!framed.Success || framed.Bytes[^1] != 10) throw new Exception("framing failed");
        return framed.Bytes.Length;
    }
    static int Base(string prefix, int envelope)
    {
        var method = AccessTools.Method(typeof(MS), "GetWireLineBaseBytes");
        return (int)method.Invoke(null, method.GetParameters().Length == 1 ? [prefix] : [prefix, envelope])!;
    }
    static NetNode Node(bool host, bool steam)
    {
        var node = Blank<NetNode>();
        void Set(string key, object value) => AccessTools.Field(typeof(NetNode), key).SetValue(node, value);
        Set("_role", host ? NetRole.Host : NetRole.Client);
        Set("_sync", new object());
        Set("ID", host ? 1 : 2);
        Set("_useSteamTransport", steam);
        Set("_cts", new CancellationTokenSource());
        if (!steam && host) Set("_listener", Blank<TcpListener>());
        if (!steam && !host) Set("_client", Blank<TcpClient>());
        return node;
    }
    static bool Connected(ref bool __result) { __result = true; return false; }
    static bool Resolve(ref Mob __result) { __result = Actor; return false; }
    static bool Capture(string line, ref Task __result)
    {
        Lines.Add(line);
        __result = Task.CompletedTask;
        return false;
    }
    static State Full(Move m) => new(m.Index, m.X, m.Y, m.Dir, 25, 50, m.AnimPayload, "Зомби", "~",
        m.Generation, m.Time, m.Dx, m.Dy);
    static bool Snapshot(int syncId, object flags, ref bool sendStateSnapshot, ref State stateSnapshot,
        ref Move moveSnapshot, ref bool __result)
    {
        moveSnapshot = input[syncId - 1];
        sendStateSnapshot = flags.ToString() != "Move";
        if (sendStateSnapshot) stateSnapshot = Full(moveSnapshot);
        __result = true;
        return false;
    }
    static Draw Visibility(int id) => new(2, id, id % 2 == 0, id % 3 == 0, int.MaxValue);
    static bool Interest(int syncId, ref Draw draw, ref bool __result)
    {
        draw = Visibility(syncId);
        __result = true;
        return false;
    }
    static void Flush(bool host, bool steam, int count, params int[] states)
    {
        Lines.Clear();
        var node = Node(host, steam);
        var enqueue = AccessTools.Method(typeof(MS), host ? "EnqueueHostMobDirtyLocked" : "EnqueueClientMobDirtyLocked");
        for (int id = 1; id <= count; id++)
        {
            string flag = !host ? "ForceDraw" : states.Contains(id) ? "State" : "Move";
            enqueue.Invoke(null, [id, Enum.Parse(enqueue.GetParameters()[1].ParameterType, flag)]);
        }
        if (host) MS.FlushHostDirtyMobQueue(node);
        else AccessTools.Method(typeof(MS), "FlushClientDirtyMobQueue").Invoke(null, [node]);
    }
    static string Window(string group)
    {
        var output = new List<string>();
        PerfCounters.TryFlush(output.Add, "Host", now += 5 * Stopwatch.Frequency);
        return output.SingleOrDefault(x => x.Contains(" g=" + group + " ")) ?? "";
    }
    static Move Sample(int i) => new(i, -1.2345678901234567E-20, 987.125, -1, i % 2 == 0 ? Uri.EscapeDataString("бег⚡") + "~0~1" : "",
        12345, 123456.78901234567, 1.5000000000000002, -0.5);

    static void Estimates()
    {
        var example = Enumerable.Range(100,110).Select(i => new Move(i,123.5,456.5,1,"",12345,1234,1.25,-0.5)).ToArray();
        int measured = MobMoveBinary.TryBuildMovesLine(example, 1, out var built) ? Bytes(built!, Typical) : 0;
        int estimate = MobMoveBinary.FramedBytes(110, 0);
        // The text row of B54 needed 4434 B for these.
        Check(measured == 2840 && estimate == measured, $"T6 estimate={estimate} encoded={measured}");
        var draws = Enumerable.Range(1,23).Select(Visibility).ToArray();
        foreach (var (ticket, length) in new[] { (Typical,26), (Widest,26) })
        {

            Check(Base("MOBDRAW|",length) + draws.Select(DrawBytes).Sum() == Bytes(MobWireCodec.BuildMobDrawLine(draws),ticket),
                $"DRAW four delimiters, envelope={length}");
        }
        int Sum()
        {
            var batch = new MobMoveBinary.Batch();
            return (batch.TryAdd(example[0],1100) && batch.TryAdd(example[1],1100) ? 1 : 0) + DrawBytes(draws[1],1);
        }
        for (int i = 0; i < 128; i++) Sum();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++) Sum();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, $"4096 MOVE+DRAW estimates allocated {allocated} B");
    }

    static void Dense(bool host, bool steam)
    {
        int count = host && steam ? 110 : 250;
        int cap = steam ? 1100 : 4096;
        input = Enumerable.Range(1,count).Select(Sample).ToArray();
        string all = host ? "MOBMOVE2|" : MobWireCodec.BuildMobDrawLine(Enumerable.Range(1,count).Select(Visibility).ToArray());
        Flush(host,steam,count);
        if (host)
        {
            Check(Lines[0].StartsWith("MOBANIM2|") && Lines.Count(x => x.StartsWith("MOBANIM2|")) == 1,
                "one definition ahead of its rows");
            Lines.RemoveAt(0);
        }
        string name = (steam ? "Steam " : "TCP ") + all[..7];
        int max = Lines.Select(x => Bytes(x,Widest)).DefaultIfEmpty().Max();
        Check(Lines.Count > 1 && max <= cap && (steam || max > 1100), $"{name} lines={Lines.Count} max={max}/{cap}");
        Check(Lines.All(x => x.StartsWith(all[..8]) && x.EndsWith('\n')) && (host
            ? Lines.SelectMany(Rows).Select(x => (x.Index, x.Y, x.Dir, x.AnimSlot)).SequenceEqual(input.Select(x => (x.Index, x.Y, x.Dir, (byte)(x.Index % 2 == 0 ? 1 : 0))))
            : string.Join(";", Lines.Select(x => x[8..^1])) == all[8..^1]), $"{name} ordered, lossless rows={count}");
        var row = Window("MOBBUDGET");
        string key = host ? "moveSplits" : "drawSplits";
        Check(steam ? row.Contains(key + "=" + (Lines.Count-1) + " ") && row.EndsWith("oversize=0 rejected=0") :
            row == "", name + " split accounting");
    }
    static void StateSizes(bool text)
    {
        // Use the dirty queue's row accumulator for all three Base64 padding cases.
        var budget = Activator.CreateInstance(AccessTools.Inner(typeof(MS), "StateBatchBudget"))!;
        var start = AccessTools.Method(budget.GetType(), "StartNextBatch");
        var used = AccessTools.Field(budget.GetType(), "used");
        var size = AccessTools.Method(typeof(MobWireCodec), "FramedStateBytes");
        var batch = new List<State>();
        bool exact = true;
        for (int i = 1; i <= 3; i++)
        {
            var state = Full(new Move(i, 2.25, 16, -1, "бег", 5, 0.125, -1.5, 5E-14));
            batch.Add(state);
            if ((bool)start.Invoke(budget,[state])!) throw new Exception("unexpected STATE split");
            Lines.Clear();
            Node(true,true).SendMobStates(batch);
            string line = Lines.Single();
            int raw = (int)used.GetValue(budget)!;
            exact &= size != null && line.StartsWith("MOBSTATE2|") &&
                (int)size.Invoke(null,[true, raw, 26])! == Bytes(line,Widest);
        }
        Check(exact, "state budget matches encoded frame text=" + text);
    }
    static void Order(bool text)
    {
        string state = "MOBSTATE2|";
        Move Heavy(int id) => new(id, 4, 5, 1, new string('Ж',1050), 17);
        input = [Heavy(1), Sample(2), Heavy(3), Sample(4)];
        Flush(true,true,4,1,3);
        Check(Lines.Count == 5 && Lines[0].StartsWith("MOBANIM2|") && Rows(Lines[1]) is [{ Index: 2 }] &&
            Lines[2].StartsWith(state) && Rows(Lines[3]) is [{ Index: 4 }] &&
            Lines[4].StartsWith(state), "MOVE before intermediate and final " + state);
        Window("MOBBUDGET");

        // A MOBMOVE2 row has a fixed size. What cannot travel is an animation that MOBANIM2 cannot name.
        string Promoted(Move move) => MobWireBinary.TryBuildMobStatesBinary([Full(move)], out var bin)
            ? "MOBSTATE2|" + Convert.ToBase64String(bin!) + "\n" : throw new Exception("promotion");
        foreach (bool steam in new[] { true, false })
        {
            input = [Sample(1), new Move(2, 4, 5, 1, new string('x', 257) + "~0~1", 12345), Sample(3)];
            Flush(true,steam,3);
            Check(Lines.Count == 3 && Rows(Lines[0]) is [{ Index: 1 }] && Lines[1] == Promoted(input[1]) && Rows(Lines[2]) is [{ Index: 3 }] &&
                Bytes(Lines[1],Widest) <= 8192, $"singleton intact via reliable state in place steam={steam}");
            var row = Window("MOBBUDGET");
            Check(row.EndsWith("moveSplits=0 drawSplits=0 oversize=1 rejected=1") && Window("MOBBUDGET") == "",
                "rejected realtime singleton counted once and reset");
        }
    }
    static void TransportCounters()
    {
        // B04 owns physical admission. Feed a deliberately oversized control directly to a recording writer.
        var queue = new SteamOutboundQueue(static _ => {}, static _ => {}) { Measured = true };
        var item = new SteamWrite(1, EP2PSend.k_EP2PSendUnreliable, 1, new byte[1101], null);
        bool accepted = queue.TryEnqueue(item, out _);
        queue.SealWrites();
        bool rejected = !queue.TryEnqueue(item, out _);
        queue.WhenDrained().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var row = Window("STEAM");
        Check(accepted && rejected && row.Contains(" uOver1100=1 ") && row.Contains(" rejectClosed=1 "),
            "STEAM physical oversize and closed writer rejection");
    }
    public static int Run(bool text)
    {
        Check(MobWireBinary.UseBinaryWire, $"v4 mandatory, legacy text override={text} pid={Environment.ProcessId}");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        void Stub(Type type, string method, string prefix) =>
            Hooks.Patch(AccessTools.Method(type, method), new HarmonyMethod(typeof(MobBudgetChecks), prefix));
        Stub(typeof(NetNode), "HasAnyConnection", nameof(Connected));
        Stub(typeof(NetNode), "SendLineSafe", nameof(Capture));
        Stub(typeof(MS), "ResolveMobBySyncIdLocked", nameof(Resolve));
        Stub(typeof(MS), "TryBuildHostDirtySnapshotForQueue", nameof(Snapshot));
        Stub(typeof(MS), "TryBuildClientDrawUpdate", nameof(Interest));
        NetNode.WireMobFloor = static (_, _) => 1;
        Estimates();
        StateSizes(text);
        Dense(true,true);
        Dense(false,true);
        Dense(true,false);
        Dense(false,false);
        Order(text);
        TransportCounters();
        Console.WriteLine($"MOB-BUDGET checks={checks} passed={checks-failures} failed={failures}");
        return failures;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $failed = $fixture.GetType('MobBudgetChecks',$true)::Run($textMode)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
}
exit [int]($failed -ne 0)
