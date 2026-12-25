[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$ControlBuild, [switch]$Control,
    [switch]$Regressions, [switch]$Smooth2, [switch]$Cost, [string]$ShaderProbeDll, [switch]$ShaderBoot, [switch]$ShaderCases, [switch]$ShaderCadence, [switch]$ShaderCost,
    [switch]$FixedBaseline, [long]$FixedBaselineBytes, [ValidateSet('ordinary','GlowKey')][string]$ShaderFirstLink,
    [string]$ShaderPresentationProbe,
    [ValidateSet('Slow3','Slow12','Evict','Handle','Object','Zero','Solo','Cold','ColdJoin','ColdLimit','Priority','Keys','File','FileIds','Driver','Partial','Actors','Reuse','Transient','Links','ReportLinks','NoCache','FailGpu')][string]$ShaderFix4,
    [ValidateSet('Play','Fade','Uncover')][string]$ShaderVisibility,
    [ValidateSet('Reconnect','Priority','MenuBudget','MenuMissedSwap','MenuUnready','ColdMenuBudget','WarmVisit','CoverScene','MissedLoadingFrame','UnswappedLoadingFrame','ForcedSceneActor','FrameCost','LoadingScreen')][string]$ShaderOrder,
    [ValidateSet('ReconnectEvict','ReconnectHandle','ReconnectPartial','WarmSecondary','ColdNoSwap','ColdNoDraw','ColdUnready','InterruptedSwap')][string]$ShaderBoundary)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
if ($ControlBuild) {
    if ($Control) { throw 'Specify ControlBuild for a paired run, or Control for the control arm alone.' }
    $reference = @()
    foreach ($arm in 'control','candidate') {
        $options = if ($arm -eq 'control') { @('-Build', $ControlBuild, '-Control') } else { @('-Build', $Build) }
        $output = @(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $PSCommandPath -RefDir $RefDir @options)
        $code = $LASTEXITCODE
        $output | Write-Output
        if ($code -ne 0) { throw "Mob draw $arm arm exited $code" }
        $traces = @($output | Where-Object { $_ -cmatch '^TRACE ' })
        if ($traces.Count -ne 8) { throw "Incomplete mob draw $arm traces" }
        if ($arm -eq 'control') { $reference = $traces }
        elseif (Compare-Object $reference $traces -SyncWindow 0 -CaseSensitive) { throw 'Gameplay traces differ between builds' }
    }
    Write-Output 'MOB-DRAW PAIR PASS identical gameplay traces=8 frames per arm=384'
    return
}
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-draw-').FullName
$previousRoot = $env:DCCM_OverridePath_CORE_ROOT
$previousEntry = $env:TC_TEST_SHADER_ENTRY
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','Mono.Cecil') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        $path
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    Write-Output "MOB-DRAW build=$dll sha256=$((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash) control=$([bool]$Control)"
    $assembly = [Reflection.Assembly]::LoadFrom($dll)
    $cacheType = $assembly.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization+ClientMobDraw+MaterialCache')
    if ($cacheType -and $cacheType.GetMethod('LinkEntry',[Reflection.BindingFlags]'Static,NonPublic')) {
        $cc = Get-Command cl.exe -ErrorAction SilentlyContinue
        $bin = if ($cc) { Split-Path $cc.Source } else {
            $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
            $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
            (Get-ChildItem "$vs/VC/Tools/MSVC/*/bin/Hostx64/x64/cl.exe" | Sort-Object FullName -Descending | Select-Object -First 1).DirectoryName
        }
        $shim = Join-Path $private 'shader-fixture.dll'
        & "$bin/cl.exe" /nologo /c /Od /GS- "/Fo$private/shader.obj" "$PSScriptRoot/fixtures/MobShaderLink.c"
        if ($LASTEXITCODE) {throw 'Failed to compile the offline shader entry'}
        & "$bin/link.exe" /nologo /dll /noentry /nodefaultlib /machine:x64 "/out:$shim" "$private/shader.obj"
        if ($LASTEXITCODE) {throw 'Failed to link the offline shader entry'}
        $env:TC_TEST_SHADER_ENTRY = $shim
    }
    $compileProxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $compileProxy
    $refs = @($refs | Where-Object { [IO.Path]::GetFileName($_) -ne 'GameProxy.dll' }) + $compileProxy
    $source = 'MobVertexProgram.cs','MobDrawNative.cs','MobShaderAbi.cs','MobShaderCache.cs','MobShaderCases.cs','MobShaderRecovery.cs','MobShaderBoot.cs','MobShaderBoundary.cs','MobDrawChecks.cs','MobDrawSmooth2.cs','MobDrawCost.cs' |
        ForEach-Object { Join-Path $PSScriptRoot "fixtures/$_" }
    if ($ShaderOrder -or $ShaderPresentationProbe) { $source += Join-Path $PSScriptRoot 'fixtures/MobShaderOrders.cs' }
    if ($ShaderPresentationProbe) { $source += Join-Path $PSScriptRoot 'fixtures/MobShaderDisplayProbe.cs' }
    $interest = Join-Path $private 'MobDrawInterest.cs'
    @'
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using HarmonyLib;
using Steamworks;

public static partial class MobDrawChecks
{
    private static readonly List<string> draws = new();
    private static bool Connected(ref bool __result) { __result = true; return false; }
    private static bool CaptureDraw(string line, ref Task __result)
    {
        draws.Add(line);
        __result = Task.CompletedTask;
        return false;
    }

    // Same surrogate guest, actors and frame counts as Track. Capture the real batch encoder
    // before transport, then apply part 19's production stamp and classifier prefix to its output.
    public static void RunInterest()
    {
        var hooks = new Harmony("TwinCells.Offline.MobDrawInterest");
        hooks.Patch(node.GetMethod("HasAnyConnection", Any)!, new HarmonyMethod(typeof(MobDrawChecks), nameof(Connected)));
        hooks.Patch(node.GetMethod("SendLineSafe", Any)!, new HarmonyMethod(typeof(MobDrawChecks), nameof(CaptureDraw)));
        var csf = node.Assembly.GetType("CoopSyncFixes", true)!;
        var states = csf.GetField("WireStates", Any)!.GetValue(null)!;
        Field("ClientHitWireAdmission").SetValue(null, csf.GetMethod("ClientHitMaySend", Any)!.CreateDelegate<Func<NetNode,bool>>());
        var errors = new HashSet<string>();
        int checks = 0, failed = 0;
        void Check(bool ok, string why)
        {
            ++checks;
            if (!ok) { ++failed; errors.Add(why); }
        }
        bool Realtime(string line) => (bool)Call(node, "IsRealtimeSteamLine", null, line)!;
        bool Droppable(string line) => (bool)Call(node, "IsDroppableTcpRealtimeLine", null, line)!;
        bool Reliable(string line) => (EP2PSend)Call(node, "ResolveSteamSendType", null, line)! == EP2PSend.k_EP2PSendReliable;
        Check(Realtime("MOBMOVE|") && Droppable("MOBMOVE|") && !Reliable("MOBMOVE|"), "MOBMOVE class changed");
        // Verify both async callback sites without running a Steam reader or loading a game.
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(node.Assembly.Location);
        var recovered = module.GetTypes().Where(t => t.FullName.StartsWith("NetNode/") && t.FullName.Contains("ReadSteamPackets"))
            .SelectMany(t => t.Methods).Where(m => m.HasBody && m.Name == "MoveNext" &&
                m.Body.Instructions.Any(i => i.Operand is string s && s.Contains("recovered during grace"))).ToArray();
        Check(recovered.Length == 2 && recovered.All(m => m.Body.Instructions.Count(i =>
            i.Operand is Mono.Cecil.MethodReference target && target.Name == "RequestDrawResync") == 1), "both grace callbacks");
        var resync = node.GetMethod("RequestDrawResync", Any);
        foreach (int fps in new[] {30,60,144,240})
        {
            Setup(true);
            node.GetField("MotionClock", Any)!.SetValue(net, (Func<long>)(() => now));
            foreach (var name in new[] {"clientDirtyFlagsBySyncId","clientDirtyQueuedSyncIds","clientDirtyMobQueue",
                "clientObservedDrawStateBySyncId","clientLastSentDrawStateBySyncId"})
            {
                var store = Field(name).GetValue(null)!;
                Call(store.GetType(), "Clear", store);
            }
            Mob Bind(int id)
            {
                var actor = Blank<Mob>();
                actor._level = level;
                actor.life = actor.maxLife = 100;
                actor.isOutOfGame = true;
                var tracked = (List<Mob>)Field("trackedMobs").GetValue(null)!;
                Map("IdToMob")[id] = actor; Map("MobToId")[actor] = id;
                Map("trackedMobIndices")[actor] = tracked.Count;
                tracked.Add(actor);
                return actor;
            }
            var other = Bind(4);
            var state = Activator.CreateInstance(csf.GetNestedType("WireState", Any)!, false)!;
            Call(states.GetType(), "Add", states, net, state);
            node.GetField("_clientBaselineReceived", Any)!.SetValue(net,1);
            var connections = csf.GetField("ClientConnections",Any)!.GetValue(null)!;
            var context = Call(connections.GetType(), "GetOrCreateValue", connections, net)!;
            context.GetType().GetField("Nonce",Any)!.SetValue(context,new string('b',32));
            void Set(string field, object value) => state.GetType().GetField(field, Any)!.SetValue(state, value);
            var receive = Activator.CreateInstance(csf.GetNestedType("WireReceiveScope", Any)!, true)!;
            object Epoch(long epoch, int floor)
            {
                var authority = Activator.CreateInstance(csf.GetNestedType("WireAuthority", Any)!, true)!;
                void Publish(string field, object value) => authority.GetType().GetField(field, Any)!.SetValue(authority,value);
                Publish("RunNonce", new string('a',32)); Publish("Epoch", epoch); Publish("Generation", 7);
                Publish("Floor", floor); Publish("Level", "PrisonCourtyard"); Publish("Seed", 123.0);
                Set("Expected", authority);
                var ticket = Activator.CreateInstance(csf.GetNestedType("WireTicket", Any)!,
                    new string('a',32), epoch, 7, floor, new string('b',32))!;
                ticket.GetType().GetField("Index", Any)!.SetValue(ticket,(ulong)epoch);
                ticket.GetType().GetField("Transfer", Any)!.SetValue(ticket,5L);
                Set("ClientTicket", ticket);
                return ticket;
            }
            var ticket = Epoch(12, 1);
            int lines = 0, bytes = 0, stamped = 0, reliable = 0;
            void Measure()
            {
                foreach (string line in draws)
                {
                    object?[] stamp = { net, line, null };
                    Assert((bool)Call(csf, "StampProducedMobLine", null, stamp)!, "draw rejected by epoch admission");
                    string envelope = (string)stamp[1]!;
                    object?[] classify = { envelope, 0 }; // shared prefix, direct __tcCounterSub
                    Call(csf, "ClassifyWireInner", null, classify);
                    string inner = (string)classify[0]!;
                    Assert(inner == line && envelope.StartsWith("MOBEPOCH|"), "draw altered by epoch framing");
                    Assert((bool)Call(csf, "ValidateWirePayload", null, inner, ticket, 2, true, receive)!, "draw rejected by host");
                    Check(!Realtime(inner) && Reliable(inner), "MOBDRAW Steam delivery");
                    Check(!Droppable(inner), "MOBDRAW TCP delivery");
                    ++lines;
                    bytes += Encoding.UTF8.GetByteCount(line);
                    stamped += Encoding.UTF8.GetByteCount(envelope);
                    if (Reliable(inner)) reliable += Encoding.UTF8.GetByteCount(envelope);
                }
            }
            void Report(string fixture, int frames)
            {
                double rate = fps / (double)frames;
                Console.WriteLine(FormattableString.Invariant($"MOBDRAW fixture={fixture} fps={fps} frames={frames} lines={lines} messages_per_s={lines*rate:F2} bytes={bytes} inner_Bps={bytes*rate:F2} epoch_Bps={stamped*rate:F2} steam_reliable_Bps={reliable*rate:F2}"));
            }
            for (int i = 0; i < 48; i++)
            {
                now = Ms(1000.0 * i / fps);
                level.ftime++;
                if (i == 1 || i == 17) Set("ClientOpen", true);
                if (i == 16) Set("ClientOpen", false);
                if (i == 24)
                {
                    Bind(2); // residual binding below the new floor would invalidate the entire batch
                    ticket = Epoch(13, 3); // no observed closed frame, same level generation
                }
                if (i == 8 || i == 12) { mob.isOutOfGame = i == 8; mob.isOnScreen = i == 12; }
                if (i == 32) { other.isOutOfGame = false; other.isOnScreen = true; }
                M("ObserveClientMobForDirtyQueue", mob);
                if (i >= 32) M("ObserveClientMobForDirtyQueue", other);
                if (i == 40) M("EnqueueClientMobDirtyLocked", 3, Enum.Parse(ms.GetNestedType("ClientMobDirtyFlags",Any)!, "Draw"));
                draws.Clear();
                M("FlushClientDirtyMobQueue", net);
                string? expected = i switch {
                    1 or 17 or 24 => "MOBDRAW|2|3|0|1|7;2|4|1|0|7\n",
                    8 when fps <= 60 => "MOBDRAW|2|3|1|0|7\n",
                    9 when fps == 144 => "MOBDRAW|2|3|1|0|7\n",
                    12 when fps <= 60 => "MOBDRAW|2|3|0|1|7\n",
                    32 when fps < 240 => "MOBDRAW|2|4|0|1|7\n",
                    36 when fps == 240 => "MOBDRAW|2|4|0|1|7\n",
                    _ => null
                };
                Check(expected == null ? draws.Count == 0 : draws.Count == 1 && draws[0] == expected, $"interest fps={fps} frame {i}");
                Measure();
            }
            Report("interest",48);
            now = Ms(2000);
            M("ObserveClientMobForDirtyQueue", Map("IdToMob")[2]);
            M("FlushClientDirtyMobQueue", net);
            Check(draws.Count == 0, "queued draw below current epoch floor");

            // Culling can stop postUpdate. The forced snapshot must become the new
            // observation baseline or a return to the last observed state is lost.
            draws.Clear();
            Set("ClientOpen", false);
            M("FlushClientDirtyMobQueue", net);
            mob.isOutOfGame = true; mob.isOnScreen = false;
            Set("ClientOpen", true);
            M("FlushClientDirtyMobQueue", net);
            Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|1|0|7;2|4|0|1|7\n", "silent cull on reopen");
            draws.Clear();
            mob.isOutOfGame = false; mob.isOnScreen = true;
            M("ObserveClientMobForDirtyQueue", mob);
            now = Ms(2050);
            M("FlushClientDirtyMobQueue", net);
            Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|0|1|7\n", "first observation after silent cull");

            if (fps == 60)
            {
                // A contended world read must leave the unsent edge queued for the next frame.
                draws.Clear();
                mob.isOnScreen = false;
                M("ObserveClientMobForDirtyQueue", mob);
                now = Ms(2100);
                var sync = node.GetField("_sync", Any)!.GetValue(net)!;
                using var ready = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var reader = new Thread(() =>
                {
                    lock (sync) { ready.Set(); release.Wait(TimeSpan.FromSeconds(5)); }
                });
                reader.Start();
                try
                {
                    Assert(ready.Wait(TimeSpan.FromSeconds(5)), "reader start");
                    M("FlushClientDirtyMobQueue", net);
                    Check(draws.Count == 0 && reader.IsAlive, "busy epoch reader");
                }
                finally { release.Set(); reader.Join(); }
                M("FlushClientDirtyMobQueue", net);
                Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|0|0|7\n", "retry after busy epoch reader");

                // Same live ticket, no new observation. The completion runs on a worker.
                draws.Clear();
                Task.Run(() => resync?.Invoke(net, null)).GetAwaiter().GetResult();
                now = Ms(2101);
                M("FlushClientDirtyMobQueue", net);
                Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|0|0|7;2|4|0|1|7\n", "grace immediate re-advertise");
                draws.Clear();
                now = Ms(2151);
                M("FlushClientDirtyMobQueue", net);
                Check(draws.Count == 0, "grace duplicate re-advertise");

                // Draw and Affect on the same ID. Both forced affects must pass immediately.
                var affect = Enum.Parse(ms.GetNestedType("ClientMobDirtyFlags",Any)!, "Affect, ForceAffect");
                mob.isOnScreen = true;
                M("ObserveClientMobForDirtyQueue", mob);
                M("FlushClientDirtyMobQueue", net);
                mob.isOnScreen = false;
                M("ObserveClientMobForDirtyQueue", mob);
                foreach (int t in new[] {2152,2200})
                {
                    draws.Clear();
                    now = Ms(t);
                    M("EnqueueClientMobDirtyLocked", 3, affect);
                    M("FlushClientDirtyMobQueue", net);
                    Check(draws.Count == 1 && draws[0].StartsWith("MOBSTATE"), $"Affect only at {t}");
                }
                draws.Clear();
                now = Ms(2201);
                M("FlushClientDirtyMobQueue", net);
                Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|0|0|7\n", "retained Draw at 50ms");

                // While deferred the actor can be culled without another postUpdate.
                // The next observation must be compared to the state actually read at flush.
                mob.isOnScreen = true;
                M("ObserveClientMobForDirtyQueue", mob);
                M("FlushClientDirtyMobQueue", net);
                mob.isOnScreen = false;
                now = Ms(2251);
                M("FlushClientDirtyMobQueue", net);
                draws.Clear();
                mob.isOnScreen = true;
                M("ObserveClientMobForDirtyQueue", mob);
                now = Ms(2301);
                M("FlushClientDirtyMobQueue", net);
                Check(draws.Count == 1 && draws[0] == "MOBDRAW|2|3|0|1|7\n", "post-defer visibility after silent cull");
            }

            // After a warm-up, one visibility change each frame for a full second.
            // Twelve independent IDs prevent even the 240 Hz case from cancelling flips.
            var actors = Enumerable.Range(5,12).Select(Bind).ToArray();
            now = Ms(3000);
            foreach (var actor in actors) M("ObserveClientMobForDirtyQueue", actor);
            M("FlushClientDirtyMobQueue", net);
            lines = bytes = stamped = reliable = 0;
            int stride = (fps + 19) / 20;
            var batch = new List<string>();
            for (int i = 1; i <= fps; i++)
            {
                int k = (i - 1) % actors.Length;
                var actor = actors[k];
                actor.isOutOfGame = !actor.isOutOfGame;
                actor.isOnScreen = !actor.isOutOfGame;
                batch.Add($"2|{5+k}|" + (actor.isOutOfGame ? "1|0|7" : "0|1|7"));
                draws.Clear();
                now = Ms(3000 + 1000.0 * i / fps);
                M("ObserveClientMobForDirtyQueue", actor);
                M("FlushClientDirtyMobQueue", net);
                bool due = i % stride == 0;
                Check(due ? draws.Count == 1 && draws[0] == "MOBDRAW|" + string.Join(";", batch) + "\n" : draws.Count == 0,
                    $"dense cadence/batch fps={fps}");
                if (due) batch.Clear();
                Measure();
            }
            Report("dense",fps);
        }
        Console.WriteLine($"MOBDRAW checks={checks} failed={failed} distinct={errors.Count}");
        Assert(errors.Count == 0, string.Join(", ", errors));
        Console.WriteLine("MOBDRAW PASS delivery, open, reopen, epoch, coalescing, enter/exit, grace, Draw cadence and per-frame Affect");
    }
}
'@ | Set-Content -LiteralPath $interest -Encoding utf8NoBOM
    $source += $interest
    $checks = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources $source -References ($refs + $dll)
    $type = $checks.GetType('MobDrawChecks', $true)
    try {
        if ($ShaderProbeDll) { $checks.GetType('MobDrawNative',$true)::ProbeSamples($ShaderProbeDll,[IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderPresentationProbe) { $type::DisplayProbe($ShaderPresentationProbe,[IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderBoot) { $checks.GetType('MobDrawNative',$true)::BootTrial([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderBoundary) { $type::ShaderBoundary([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderBoundary) }
        elseif ($ShaderOrder) { $type::ShaderOrder([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderOrder) }
        elseif ($ShaderFix4) { $type::Recovery([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderFix4) }
        elseif ($ShaderVisibility) { $checks.GetType('MobDrawNative',$true)::Visibility([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv')),$ShaderVisibility) }
        elseif ($ShaderCases) { $type::RunShaderCases([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderCadence) { $type::RunShaderCadence([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'fixtures/MobShaderKeys.tsv'))) }
        elseif ($ShaderFirstLink) { $checks.GetType('MobDrawNative',$true)::MeasureFirstRenderLink($ShaderFirstLink -eq 'GlowKey') }
        elseif ($ShaderCost) { $type::RunShaderCost() }
        elseif ($Smooth2) { $type::RunSmooth2($FixedBaselineBytes) }
        elseif ($Cost) { $type::RunCost() }
        elseif ($FixedBaseline) { $type::RunFixedBaseline() }
        else {
            $type::Run([bool]$Control, [bool]$Regressions)
            if (!$Control -and !$Regressions) { $type::RunInterest() }
        }
    }
    catch { Write-Host $_.Exception.ToString(); throw }
} finally {
    if ($shim) {
        $env:TC_TEST_SHADER_ENTRY = $previousEntry
        if ($type) { $nativeFixture=$type.Assembly.GetType('MobDrawNative'); $nativeFixture::CloseShaderEntry() }
    }
    $env:DCCM_OverridePath_CORE_ROOT = $previousRoot
    $isolated = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($isolated.Parent.FullName -ne $tempRoot -or !$isolated.Name.StartsWith('tc-mob-draw-') -or
        $isolated.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $isolated.FullName -Force -Recurse
}
