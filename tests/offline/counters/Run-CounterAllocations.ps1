[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Dll,
  [Parameter(Mandatory)][string]$RefDir,
  [switch]$Baseline
)

# Run in a fresh pwsh process per DLL. No module initialization or game runner is invoked.
$ErrorActionPreference = 'Stop'
try {
  $dllPath = (Resolve-Path -LiteralPath $Dll).Path
  $refsPath = (Resolve-Path -LiteralPath $RefDir).Path
  $refFiles = @('0Harmony.dll', 'Mono.Cecil.dll', 'MonoMod.Utils.dll') | ForEach-Object { Join-Path $refsPath $_ }
  foreach ($file in $refFiles) { $null = [Reflection.Assembly]::LoadFrom($file) }
  $compile = Join-Path $PSScriptRoot '..\..\..\build\gates\Compile-InMemory.ps1'
  $sources = @('CounterAllocations.cs', 'CounterAllocationFixture.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
  $assembly = & $compile -Sources $sources -References $refFiles -AssemblyName 'TwinCells.Tests.CounterAllocations'
  $test = $assembly.GetType('TwinCells.Tests.Offline.CounterAllocations', $true).GetMethod('Run')
  $build = if ($Baseline) { 'before' } else { 'after' }
  "build=$build sha256=$((Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash)"
  # Finish collecting the in-memory compiler's temporary objects before the allocation fixture starts.
  [GC]::Collect()
  [GC]::WaitForPendingFinalizers()
  [GC]::Collect()
  $test.Invoke($null, @($dllPath, $refsPath, [bool]$Baseline))
  if (-not $Baseline) {
    # Bind the built handles once. A PowerShell loop or reflection inside the measurement boxes arguments.
    Add-Type -TypeDefinition @'
using System;
using System.Reflection;

public static class PerfCounterAllocations
{
    const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    const int Calls = 1_000_000;


    // Exercise the real Host send, including TryFlush and the one-peer broadcast.
    // The managed peer has no stream, so the test stops at transport admission.
    static void CheckSend(Assembly mod)
    {
        var node = mod.GetType("NetNode", true);
        object Blank(Type type) => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var host = Blank(node);
        var clients = node.GetField("_clients", Members);
        var table = (System.Collections.IDictionary)Activator.CreateInstance(clients.FieldType);
        table.Add(2, Blank(clients.FieldType.GetGenericArguments()[1]));
        clients.SetValue(host, table);
        node.GetField("_clientsLock", Members).SetValue(host, new object());
        node.GetField("_role", Members).SetValue(host, Enum.Parse(mod.GetType("NetRole", true), "Host"));
        var send = node.GetMethod("SendLineSafe", Members).CreateDelegate<Func<string,System.Threading.Tasks.Task>>(host);
        var last = mod.GetType("DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics", true).GetField("_lastFlushTicks", Static);
        last.SetValue(null, System.Diagnostics.Stopwatch.GetTimestamp());
        for (int i = 0; i < 1024; i++) send("MOBDIE|warm").GetAwaiter().GetResult();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) send("MOBDIE|hot").GetAwaiter().GetResult();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated != 0) throw new Exception($"Host send bookkeeping allocated {allocated} bytes");
        Console.WriteLine($"PASS Host send bookkeeping calls=20000 bytes={allocated}");
    }

    public static void Check(Assembly mod)
    {
        CheckSend(mod);
        var registry = mod.GetType("TwinCells.Diagnostics.PerfCounters", true);
        Type Nested(string name) => registry.GetNestedType(name, BindingFlags.NonPublic);
        object Handle(string kind, string key) =>
            Activator.CreateInstance(Nested(kind), Members, null, new object[] { key }, null);
        var count = Handle("Counter", "n");
        var gauge = Handle("Gauge", "depth");
        var time = Handle("Histogram", "ms");
        var fields = Array.CreateInstance(Nested("Field"), 3);
        fields.SetValue(count, 0);
        fields.SetValue(gauge, 1);
        fields.SetValue(time, 2);
        registry.GetMethod("Register", Static).Invoke(null, new object[] { "ALLOC", fields });
        var add = count.GetType().GetMethod("Add", Members).CreateDelegate<Action<long>>(count);
        var set = gauge.GetType().GetMethod("Set", Members).CreateDelegate<Action<int>>(gauge);
        var observe = time.GetType().GetMethod("Observe", Members).CreateDelegate<Action<double>>(time);
        for (int i = 0; i < 10_000; i++) { add(1); set(i); observe(0.5); }

        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Calls; i++) add(1);
        long increments = GC.GetAllocatedBytesForCurrentThread() - start;
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Calls; i++) { set(i); observe(i & 31); }
        long samples = GC.GetAllocatedBytesForCurrentThread() - start;

        string line = null;
        Action<string> sink = value => line = value;
        registry.GetMethod("TryFlush", Static).Invoke(null, new object[] { sink, "Host", null });
        if (line == null || !line.Contains(" n=1010000 depth=999999 depthMax=999999 ") || !line.EndsWith(" msMax=31"))
            throw new Exception("PerfCounters updates missing: " + line);
        if (increments != 0 || samples != 0)
            throw new Exception($"PerfCounters allocated bytes: Add={increments}, Set+Observe={samples}");
        Console.WriteLine($"PASS PerfCounters allocations calls={Calls} Add={increments} bytes Set+Observe={samples} bytes");
    }
}
'@
    [PerfCounterAllocations]::Check([Reflection.Assembly]::LoadFrom($dllPath))
  }
  exit 0
} catch {
  [Console]::Error.WriteLine(($_.Exception.InnerException ?? $_.Exception).ToString())
  exit 1
}
