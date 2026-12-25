# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# Managed observation, settings and wire replay. No native actors or sockets.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir, [switch]$TextMode)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "MOB-PAYLOAD SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-mob-payload-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$env:DCCM_MOB_SYNC_TRACE = $env:DCCM_MOB_SYNC_ASSERT = $null
$env:DCCM_MOB_WIRE_TEXT = if ($TextMode) { "1" } else { $null }
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/MobPayloadChecks.cs"
@'
// Proxy getters alone are substituted on the animation path. The observation table, purge,
// encoders and settings use the supplied TwinCells.dll. No native object is constructed.
using System;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dc.en;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Trace = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncTrace;
using Settings = DeadCellsMultiplayerMod.MultiplayerSettingsStorage;
using State = NetNode.MobStateSnapshot;

public static class MobPayloadChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.MobPayload");
    static readonly IDictionary Rows = (IDictionary)AccessTools.Field(typeof(MS), "hostObservedMobStatesBySyncId").GetValue(null)!;
    static readonly IncrementalHash Replay = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    static int checks, failures, conversions, id = 1;
    static bool reverse, visible = true;
    static double speed = 1;
    static Mob actor = Blank<Mob>();
    static HSprite? sprite = Proxy<HSprite>(1);
    static SpriteLib? library = Proxy<SpriteLib>(2);
    static AnimInstance? top = Blank<AnimInstance>();
    static dc.String? active = Proxy<dc.String>(3), fallback = Proxy<dc.String>(4);
    static string activeText = "coup / 刀~A;%?", fallbackText = "бег";
    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    // Keep the actual HaxeProxyBase identity and pointer getters. A second wrapper
    // can share the backing object, while a recycled address has a new one.
    static T Wrap<T>(HashlinkObj backing) where T : HaxeProxyBase
    {
        var proxy = Blank<T>();
        AccessTools.Field(typeof(HaxeProxyBase), "<HashlinkObj>k__BackingField").SetValue(proxy, backing);
        return proxy;
    }
    static T Proxy<T>(nint address) where T : HaxeProxyBase
    {
        var backing = Blank<HashlinkObject>();
        AccessTools.Field(typeof(HashlinkObj), "<HashlinkPointer>k__BackingField").SetValue(backing, address);
        return Wrap<T>(backing);
    }
    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) { failures++; Console.WriteLine("FAIL " + detail); }
    }
    static void Stub(Type t, string name, string prefix, Type[]? args = null) =>
        Hooks.Patch(AccessTools.Method(t, name, args), new HarmonyMethod(typeof(MobPayloadChecks), prefix));
    static void Call(string method, params object[] args) => AccessTools.Method(typeof(MS), method).Invoke(null, args);
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Screen(ref bool __result) { __result = visible; return false; }
    static bool Identify(ref int syncId, ref bool __result) { syncId = id; __result = true; return false; }
    static bool Empty(ref string __result) { __result = "test"; return false; }
    static bool Sprite(ref HSprite? __result) { __result = sprite; return false; }
    static bool Lib(ref SpriteLib? __result) { __result = library; return false; }
    static bool Top(ref AnimInstance? __result) { __result = top; return false; }
    static bool Active(ref dc.String? __result) { __result = active; return false; }
    static bool Fallback(ref dc.String? __result) { __result = fallback; return false; }
    static bool Speed(ref double __result) { __result = speed; return false; }
    static bool Reverse(ref bool __result) { __result = reverse; return false; }
    static bool Text(HaxeProxyBase __instance, ref string __result)
    {
        conversions++;
        __result = ReferenceEquals(__instance, active) ? activeText : fallbackText;
        return false;
    }
    static void Install()
    {
        Stub(typeof(HaxeProxyBase), "ToString", nameof(Text), Type.EmptyTypes);
        Stub(typeof(dc.Entity), "get_spr", nameof(Sprite));
        Stub(typeof(HSprite), "get_lib", nameof(Lib));
        Stub(typeof(HSprite), "get_groupName", nameof(Fallback));
        Stub(typeof(AnimInstance), "get_group", nameof(Active));
        Stub(typeof(AnimInstance), "get_reverse", nameof(Reverse));
        Stub(typeof(AnimInstance), "get_speed", nameof(Speed));
        foreach (var member in new[]{"get_dir", "get_life", "get_maxLife"})
            Stub(typeof(dc.Entity), member, nameof(Skip));
        Stub(typeof(MS), "GetMobAnimManager", nameof(Skip));
        Stub(typeof(MS), "GetTopAnimInstance", nameof(Top));
        Stub(typeof(MS), "IsSyncMob", nameof(Yes));
        Stub(typeof(MS), "TryGetMobSyncId", nameof(Identify));
        Stub(typeof(MS), "IsMobOnScreenForSync", nameof(Screen));
        Stub(typeof(MS), "BuildMobStateTypeSignature", nameof(Empty));
        Stub(typeof(MS), "BuildHostMobStatePayload", nameof(Empty));
        Stub(typeof(MS), "GetCurrentFrame", nameof(Skip));
        foreach (string method in new[] { "GetWorldX", "GetWorldY" })
            Stub(typeof(MS), method, nameof(Skip), [typeof(Mob)]);
    }

    static string Expected()
    {
        if (sprite == null) return "";
        var text = top != null && active != null && !string.IsNullOrWhiteSpace(activeText)
            ? activeText : fallback == null ? "" : fallbackText;
        if (string.IsNullOrWhiteSpace(text)) return "";
        // MOBANIM2 has thousandths, and a state must carry the same text for the same clip.
        double shown = top != null && speed > 0 ? Math.Clamp(Math.Round(speed * 1000, MidpointRounding.ToEven) / 1000, 0.01, 10) : 1;
        return FormattableString.Invariant($"{Uri.EscapeDataString(text)}~{(top != null && reverse ? 1 : 0)}~{shown:R}");
    }

    static void Animation()
    {
        Install();
        var observe = AccessTools.Method(typeof(MS), "ObserveHostMobForDirtyQueue").CreateDelegate<Action<Mob>>();
        var cold = AccessTools.Method(typeof(MS), "BuildAnimPayload").CreateDelegate<Func<Mob,string>>();
        void Interest(bool on, int user = 7) => Call("SetHostClientInterestLocked", id, user, on);
        string Payload()
        {
            var row = Rows[id]!;
            return (string)AccessTools.Field(row.GetType(), "AnimPayload").GetValue(row)!;
        }
        void Fixture(string label)
        {
            var expected = Expected();
            observe(actor);
            var first = Payload();
            Check(first == expected && cold(actor) == expected, label + " uncached equivalence");
            int after = conversions;
            observe(actor);
            Check(ReferenceEquals(first, Payload()) && after == conversions, label + " cache hit");
            State Row(string s) => new(id, 1, 2, -1, 4, 5, s, "Zombie", "~", 9, 17);
            Check(MobWireBinary.TryBuildMobStatesBinary([Row(first)], out var bytes) &&
                  MobWireBinary.TryBuildMobStatesBinary([Row(expected)], out var want) &&
                  bytes.AsSpan().SequenceEqual(want), label + " MOBSTATE2");
            Replay.AppendData(bytes!);
            Replay.AppendData(Encoding.UTF8.GetBytes(MobWireCodec.BuildMobStatesLine([Row(first)])));
            Replay.AppendData(Encoding.UTF8.GetBytes($"MOBMOVE|{id},1,2,-1,9,{first},0,0,0\n")); // the retired text row
        }
        Interest(true);
        Fixture("unicode");
        var original = Payload();
        id = 2; Interest(true); Fixture("second ID");
        Check(!ReferenceEquals(original, Payload()) && Rows.Count == 2, "independent IDs");
        id = 1;
        active = Wrap<dc.String>(active!.HashlinkObj);
        int beforeAlias = conversions;
        observe(actor);
        Check(ReferenceEquals(original, Payload()) && beforeAlias == conversions, "new wrapper, same HL object");
        var valid = active;
        active = Proxy<dc.String>(0);
        observe(actor);
        var invalid = Payload();
        observe(actor);
        Check(invalid == Expected() && !ReferenceEquals(invalid, Payload()), "non-null proxy with no pointer cannot hit");
        active = valid;
        observe(actor);
        Check(!ReferenceEquals(invalid, Payload()), "valid pointer after missing identity");
        void Replace(string why)
        {
            var prior = Payload();
            Fixture(why);
            Check(!ReferenceEquals(prior, Payload()), why + " discarded old entry");
        }
        actor = Blank<Mob>(); Replace("reused ID");
        sprite = Proxy<HSprite>(11); Replace("boss sprite swap");
        library = Proxy<SpriteLib>(12); Replace("boss lib swap");
        library = null; Replace("detached lib");
        active = Proxy<dc.String>(13); Replace("new group pointer, identical text");
        reverse = true; Replace("reverse");
        speed = 1.2345678901234567; Replace("fractional speed");
        speed = -1; Replace("negative speed");
        speed = double.NaN; Replace("NaN");
        speed = 0; Replace("zero");
        active = Proxy<dc.String>(14); activeText = " \t"; Fixture("blank top");
        fallback = Proxy<dc.String>(15); fallbackText = "смена"; Replace("fallback pointer");
        active = null; Fixture("null group");
        top = null; Fixture("no animation");
        fallbackText = "  "; fallback = Proxy<dc.String>(16); Fixture("blank sprite name");
        fallback = null; Fixture("null sprite name");
        sprite = null; Fixture("no sprite");
        sprite = Proxy<HSprite>(17); fallback = Proxy<dc.String>(18); fallbackText = "idle";
        Fixture("sprite restored");
        visible = false; observe(actor); Check(Payload() == "", "hidden observation");
        visible = true; Fixture("visible again");
        Interest(true, 8); var stable = Payload(); Interest(false);
        observe(actor); Check(ReferenceEquals(stable, Payload()), "one interested user remains");
        Interest(false, 8); observe(actor);
        Check(!Rows.Contains(id) && Rows.Count == 1, "last interest purged");
        Interest(true); Fixture("reinterest"); Check(!ReferenceEquals(stable, Payload()), "fresh on reinterest");
        MS.RemoveHostClientInterestForUser(7);
        Check(Rows.Count == 0, "disconnect purged both IDs");
        Interest(true); Fixture("reconnect");
        Call("ClearPerSyncIdCachesLocked", id);
        Check(Rows.Count == 0, "unregister purge");
        Interest(true); Fixture("reregister");
        MS.ResetMobTrackingStateLocked();
        Check(Rows.Count == 0, "level purge");
        Interest(true);
        top = Blank<AnimInstance>(); active = Proxy<dc.String>(19); activeText = "boss/phase 2";
        Fixture("new level");
        var digest = Convert.ToHexString(Replay.GetHashAndReset());
        Console.WriteLine("MOB-PAYLOAD replay=" + digest);
        // Independent v4 layout plus the UTF-8 STATE/MOVE replay. The B54 build gives this digest for the same fixtures
        // with the fractional speed set to 1.235, which is what the wire carries for 1.2345678901234567.
        Check(digest == "FE6CBC7B6ED6D72BE72094B018EBA4775D5E31CA25FF73558A5AB815157C0526", "protocol 113 replay");

        void Reused(string label)
        {
            var stale = Payload();
            observe(actor);
            var fresh = Payload();
            Check(fresh != stale && fresh == Expected() && fresh == cold(actor), label + " replaces stale payload");
            int after = conversions;
            observe(actor);
            Check(ReferenceEquals(fresh, Payload()) && after == conversions, label + " next observation hits");
        }
        library = Proxy<SpriteLib>(21);
        observe(actor);
        var prior = Payload();
        sprite = Proxy<HSprite>(sprite!.HashlinkPointer);
        observe(actor);
        Check(!ReferenceEquals(prior, Payload()), "sprite address reused");
        prior = Payload();
        library = Proxy<SpriteLib>(library.HashlinkPointer);
        observe(actor);
        Check(!ReferenceEquals(prior, Payload()), "library address reused");
        active = Proxy<dc.String>(active!.HashlinkPointer);
        activeText = "attack / 刀";
        Reused("top address reused");
        active = Proxy<dc.String>(20);
        activeText = " ";
        observe(actor);
        fallback = Proxy<dc.String>(fallback!.HashlinkPointer);
        fallbackText = "run";
        Reused("fallback address reused");
        active = Proxy<dc.String>(active.HashlinkPointer);
        activeText = "turn";
        Reused("blank top address reused for nonblank");

        for (int i = 0; i < 2048; i++) observe(actor);
        int start = conversions;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) observe(actor);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Console.WriteLine($"MOB-PAYLOAD hits=20000 bytes={bytes} conversions={conversions-start}");
        Check(bytes == 0 && conversions == start && Rows.Count == 1, "allocation-free hits");
    }

    static void CheckSettings()
    {
        Settings.EnableMobsSync = false;
        Settings.MobsInterpolationQuality = 4;
        Settings.DebugMobsSyncTrace = true;
        Settings.SyncVerticalPosition = true;
        Check(!MS.MobSyncActive && Settings.MobsInterpolationQuality == 1 &&
              Trace.Enabled && Trace.AssertEnabled && Settings.SyncVerticalPosition, "publish normalized changes");
        Settings.EnableMobsSync = true;
        Settings.DebugMobsSyncTrace = false;
        Settings.SyncVerticalPosition = false;
        Settings.MobsInterpolationQuality = .375;
        Settings.Save();
        Check(MS.MobSyncActive && !Trace.Enabled && !Trace.AssertEnabled && !Settings.SyncVerticalPosition &&
              Settings.MobsInterpolationQuality == .375, "refresh on save");
        var node = Blank<NetNode>();
        LobbySession.NetRef = node;
        node.HostMobSyncDisabled = true;
        Check(!MS.MobSyncActive, "host override stays live");
        node.HostMobSyncDisabled = false;
        var gate = AccessTools.Field(typeof(Settings), "SyncRoot").GetValue(null)!;
        using var started = new ManualResetEventSlim();
        Task<bool> reader;
        lock (gate)
        {
            reader = Task.Run(() =>
            {
                started.Set();
                return MS.MobSyncActive && !Trace.Enabled && Settings.MobsInterpolationQuality == .375 &&
                       !Settings.SyncVerticalPosition && !Settings.ShowPerfLogs;
            });
            Check(started.Wait(5000) && reader.Wait(1000), "warm settings bypass SyncRoot");
        }
        Check(reader.Result, "worker saw current values");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++)
            if (!MS.MobSyncActive || Trace.Enabled || Settings.MobsInterpolationQuality != .375)
                throw new Exception("inconsistent settings");
        Check(GC.GetAllocatedBytesForCurrentThread() == start, "allocation-free settings");

        // Publish a replaced configuration through the same save boundary used by the menu.
        var config = (ModCore.Storage.Config<MultiplayerSettingsData>)AccessTools.Field(typeof(Settings), "Config").GetValue(null)!;
        config.Value = new MultiplayerSettingsData { MobsInterpolationQuality = .625, ShowPerfLogs = true };
        Settings.Save();
        Check(Settings.ShowPerfLogs && Settings.MobsInterpolationQuality == .625, "replacement config on save");
        Settings.ShowPerfLogs = false;
    }

    static void CheckRevive()
    {
        var predicate = AccessTools.Method(typeof(CoopReviveFix), "IsDownedInSession");
        Check(predicate != null, "typed revive predicate");
        if (predicate == null) return;
        var downed = predicate.CreateDelegate<Func<ModEntry,bool>>();
        var owner = Blank<ModEntry>();
        var fake = AccessTools.Field(typeof(ModEntry), "_localFakeDead");
        var role = AccessTools.Field(typeof(ModEntry), "_netRole");
        foreach (var value in new[] {NetRole.None, NetRole.Host, NetRole.Client})
        {
            role.SetValue(owner, value);
            fake.SetValue(owner, false);
            Check(!downed(owner), "alive " + value);
            fake.SetValue(owner, true);
            Check(downed(owner) == (value != NetRole.None), "downed " + value);
        }
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++)
            if (!downed(owner)) throw new Exception("changed owner");
        Check(GC.GetAllocatedBytesForCurrentThread() == start, "no boxed reads of revive fields");
    }

    static void CheckFocus()
    {
        var method = AccessTools.Method(typeof(Trace), "LogFocusStateApply");
        Check(method != null, "focus formatting after admission");
        if (method == null) return;
        var apply = method.CreateDelegate<Action<int,int>>();
        const int focus = MS.ClientFocusDesyncSyncId;
        using var output = new System.IO.StringWriter(CultureInfo.InvariantCulture);
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Capture(output)).CreateLogger();
        apply(focus + 1, 123);
        apply(focus, 17);
        apply(focus, 5);
        var text = output.ToString();
        Check(text.Contains("life=17") && !text.Contains("life=5") && !text.Contains("life=123"), "preserve focus event and throttle");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) apply(focus + 1, i);
        Check(GC.GetAllocatedBytesForCurrentThread() == start, "zero allocation for non-focus rows");
    }
    sealed class Capture(System.IO.TextWriter output) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent entry) => output.WriteLine(entry.RenderMessage(CultureInfo.InvariantCulture));
    }

    static string? sent;
    static bool CaptureLine(string line, ref Task __result)
    {
        sent = line;
        __result = Task.CompletedTask;
        return false;
    }

    static void CheckWire(bool text)
    {
        Stub(typeof(NetNode), "HasAnyConnection", nameof(Yes));
        Stub(typeof(NetNode), "SendLineSafe", nameof(CaptureLine));
        var host = Blank<NetNode>();
        AccessTools.Field(typeof(NetNode), "_role").SetValue(host, NetRole.Host);
        AccessTools.Field(typeof(NetNode), "_sync").SetValue(host, new object());
        State[] batch = [new(1, 2, 3, 1, 4, 5, "phase%202~1~0.5", "босс", "~", 9, 17)];
        bool binary = MobWireBinary.UseBinaryWire;
        host.SendMobStates(batch);
        MobWireBinary.TryBuildMobStatesBinary(batch, out var raw);
        var expected = "MOBSTATE2|" + Convert.ToBase64String(raw!) + "\n";
        Check(binary && sent == expected, "v4 required even with legacy text flag");
        Environment.SetEnvironmentVariable("DCCM_MOB_WIRE_TEXT", text ? null : "1");
        sent = null;
        host.SendMobStates(batch);
        Check(MobWireBinary.UseBinaryWire == binary && sent == expected, "wire selection fixed at startup");
        Environment.SetEnvironmentVariable("DCCM_MOB_WIRE_TEXT", text ? "1" : null);
    }


    public static void Run(bool text)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        CheckWire(text);
        CheckSettings();
        CheckRevive();
        CheckFocus();
        Animation();
        Console.WriteLine($"MOB-PAYLOAD checks={checks} passed={checks-failures} failed={failures}");
        if (failures != 0) throw new Exception("mob payload regression");
    }
}

'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try {
    $fixture.GetType('MobPayloadChecks',$true)::Run([bool]$TextMode)
} catch {
    Write-Output $_.Exception.GetBaseException().ToString()
    throw
}
