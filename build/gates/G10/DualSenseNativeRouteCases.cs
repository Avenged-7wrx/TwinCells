// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Hashlink.Reflection.Members;
using Hashlink.Wrapper.Callbacks;
using ModCore.Modules;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.G10;

internal static class DualSenseNativeRouteCases
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RouteCall(int value);

    private static bool StandInFunctionIndex(ref int __result)
    {
        __result = 42;
        return false;
    }

    internal static void Run(Sc sc)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        NativeHookRoutes.Prepare();
        var index = AccessTools.PropertyGetter(typeof(HashlinkFunction), nameof(HashlinkFunction.FunctionIndex));
        var standIn = new Harmony("TwinCells.Tests.G10.RouteStandIn");
        standIn.Patch(index, prefix: new HarmonyMethod(typeof(DualSenseNativeRouteCases), nameof(StandInFunctionIndex)));
        try
        {
            CheckHeldRoute(sc);
            CheckBowRoutes(sc);
        }
        finally { standIn.Unpatch(index, HarmonyPatchType.All, standIn.Id); }
    }

    private static void CheckHeldRoute(Sc sc)
    {
        // The pinned native detour and the real DCCM subscription methods, with a stand-in
        // HashLink leaf. As in the review, the held callback finishes its original call first.
        using var leaf = new NativeLeaf();
        var invoke = leaf.Invoke;
        using var callbackInside = new ManualResetEventSlim();
        using var allowReturn = new ManualResetEventSlim();
        RouteCall first = value =>
        {
            int result = leaf.CallOriginal(value);
            if (value == 42)
            {
                callbackInside.Set();
                allowReturn.Wait(5000);
            }
            return result;
        };
        Task<int>? held = null;
        try
        {
            NativeHookRoutes.Track(first);
            try { leaf.Add(first); }
            finally { NativeHookRoutes.Track(null); }
            nint original = leaf.Original;
            sc.Equal(8, invoke(1), "native detour routes to its trampoline");
            held = Task.Run(() => invoke(42));
            if (!callbackInside.Wait(5000))
                throw new TimeoutException("the stand-in callback did not enter");
            leaf.Remove(first);
            bool stable = original != 0 && leaf.Original == original && !leaf.EntryRestored;
            sc.True(stable, "last release leaves the entry and live trampoline intact");
            Console.WriteLine($"DS route held={!held.IsCompleted} trampolineStable={stable} redirectSet={leaf.RedirectTarget == original}");
            if (!stable)
                return; // The old build freed the trampoline. Do not call it again.
            sc.Equal(original, leaf.RedirectTarget, "an empty route takes the direct redirect");
            sc.Equal(9, invoke(2), "parked route calls the original");
            sc.Equal(2, leaf.SubscriberCalls, "parked route skips the subscriber dispatch");

            RouteCall next = value => leaf.CallOriginal(value) + 1;
            Task.Run(() => leaf.Add(next)).GetAwaiter().GetResult();
            sc.Equal((nint)0, leaf.RedirectTarget, "a new subscriber clears the redirect");
            sc.Equal(11, invoke(3), "next subscriber runs while the old callback is still in flight");
            sc.Equal(original, leaf.Original, "next subscriber uses the same trampoline");

            using var subscribing = new ManualResetEventSlim();
            Task another;
            lock (leaf.Manager)
            {
                another = Task.Run(() => { subscribing.Set(); leaf.Add(first); });
                sc.True(subscribing.Wait(5000) && !another.Wait(30), "a competing subscription waits for the route mutation");
                leaf.Remove(next);
                sc.Equal(original, leaf.RedirectTarget, "last release parks the route before the competing add");
            }
            another.GetAwaiter().GetResult();
            sc.Equal(12, invoke(5), "competing subscriber sees the original route enabled");
            allowReturn.Set();
            sc.Equal(49, held.GetAwaiter().GetResult(), "held callback completes");
            leaf.Remove(first);
            sc.Equal(original, leaf.RedirectTarget, "repeat release uses the direct redirect");
        }
        finally
        {
            allowReturn.Set();
            held?.GetAwaiter().GetResult();
        }
    }

    private static readonly Dictionary<MethodBase, Action<Delegate>> s_bowAdapters = new();

    private static bool StandInEventAccessor(MethodBase __originalMethod, Delegate __0)
    {
        if (s_bowAdapters.TryGetValue(__originalMethod, out var change))
            change(__0);
        return false;
    }

    private static void CheckBowRoutes(Sc sc)
    {
        sc.Install(18, 27);
        var proxy = Assembly.Load("GameProxy");
        using var baseBow = new NativeLeaf();
        using var heavyBow = new NativeLeaf();
        foreach (var (type, leaf) in new[] { ("dc.tool.weap.Hook_BaseBow", baseBow), ("dc.tool.weap.bow.Hook_HeavyBow", heavyBow) })
        {
            var ev = proxy.GetType(type, true)!.GetEvent("onBowCharging")!;
            s_bowAdapters.Add(ev.GetAddMethod()!, leaf.Add);
            s_bowAdapters.Add(ev.GetRemoveMethod()!, leaf.Remove);
        }
        var accessors = new HashSet<MethodBase>(s_bowAdapters.Keys);
        using var methods = new StreamReader(typeof(ModuleHost).Assembly.GetManifestResourceStream(ModuleHost.PatchMethodsResource)!);
        foreach (var row in methods.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r').Split('\t')))
        {
            if (row.Length != 6 || !row[4].StartsWith("DualSenseHooks::", StringComparison.Ordinal) ||
                !row[5].StartsWith("event:", StringComparison.Ordinal))
                continue;
            var target = row[5][6..].Split("::");
            var ev = proxy.GetType(target[0], true)!.GetEvent(target[1])!;
            accessors.Add(ev.GetAddMethod()!);
            accessors.Add(ev.GetRemoveMethod()!);
        }

        var standIn = new Harmony("TwinCells.Tests.G10.BowRoute");
        var prefix = new HarmonyMethod(typeof(DualSenseNativeRouteCases), nameof(StandInEventAccessor));
        foreach (var accessor in accessors)
            standIn.Patch(accessor, prefix: prefix);
        int initial = HookHub.InstallLines().Count;
        try
        {
            CheckChargeCalls(sc, "no_device", baseBow, heavyBow);
            for (int step = 0; step < DualSenseHooks.NativeFeedbackSteps; step++)
                DualSenseHooks.InstallFeedbackHooks(PadFeedback.Triggers | PadFeedback.Motors, step);
            const int c2NativeHooks = 26;
            string[] bodyHooks = { "AroundJump", "AroundRichterJump", "AroundAirJump", "AroundUppercut",
                "AroundBackflip", "AroundRoll", "AfterGrabContact" };
            string[] doorHooks = { "AroundDoorOpen", "AroundDoorKick", "AroundDoorAttack", "AroundDoorKill",
                "AroundDoorDamage", "AroundDoorDeath" };
            string[] liftHooks = { "AroundSimpleLift", "AroundMultiLift", "AroundPurpleLift", "AroundLiftTick", "AroundLiftArrival" };
            string[] worldHooks = { "AroundTeleport", "AroundChest" };
            string[] catalogueHooks =
            {
                "AroundGem", "AroundItemEffect", "AfterItemPickup", "AroundScroll",
                "AfterAttackInit", "AfterParry", "AfterShieldCounter", "AroundStomp",
                "AroundGold", "AroundCell", "AfterFlaskStart", "BeforeFlaskCancel",
                "AroundFlaskEnd", "AfterCollectorStart", "BeforeCollectorCancel", "AroundCollectorEnd",
                "AfterHealCreated", "BeforeHealEnd", "AfterLocalSample", "BeforeFatalFall",
                "BeforeRelocation", "AfterDiveStart", "AroundDiveImpact", "BeforeDiveEnd",
                "BeforeDiveCancel", "AroundHandContact", "AfterHandStop", "AroundFloor",
                "AfterFloorDeath", "AroundVineUse", "AroundVineGrowth", "AfterAffect",
                "AroundCurse", "AroundReduction", "AfterCurseEnd", "AroundMobDeath",
                "AfterDot", "AroundBackGuard", "AroundEarthGuard", "AroundShieldResult",
                "AfterShieldBlock", "AroundTerminal", "AfterDeathNotice", "AfterFlameTick",
                "AfterLightningTick", "AfterChainTick", "AfterReleaseSfx", "AfterSkillReleaseSfx",
                "AroundElectricalHold", "AfterElectricalHold", "AroundWhipSwing", "AfterChargePrepare",
                "BeforeChargeExecute", "AfterChargeReset", "BeforeChargeDispose", "AfterWeaponInterrupt",
                "AroundBossReady", "AroundBossLevel", "AfterBossDeath", "AfterLighthouseStart",
                "AfterLighthouseActivation", "AroundLighthouseDeath", "AfterLighthouseReset", "AroundSpikes",
                "AroundTrapShot", "AfterAxes", "AfterBall", "AfterFixedSpikes",
                "AroundWeather", "AroundArena", "AroundRain", "AroundBigBell",
                "AroundClock", "AroundBank", "BeforeCollector", "BeforeSmith",
                "BeforeSmallSmith", "OpenForge", "OpenSmith", "BindCollector",
                "BindLegendary", "BindSmith", "CloseCollector", "CloseLegendary",
                "CloseSmith", "Invest", "Forge", "AfterRatio",
                "Reforge", "AfterQuality", "AfterEquipment", "Purchase",
                "AroundStartLevel", "AroundBody", "AfterIntro", "AroundIntro",
                "AfterSpawn", "BeforeIntroDispose",
            };
            var lines = HookHub.InstallLines().Skip(initial).ToArray();
            foreach (string handler in bodyHooks.Concat(doorHooks).Concat(liftHooks).Concat(worldHooks).Concat(catalogueHooks))
                sc.Equal(1,lines.Count(line=>line.Split((char)9)[5] == "DualSenseHooks::"+handler),handler+" installed once");
            sc.Equal(0,lines.Count(line=>line.Split((char)9)[5] == "DualSenseHooks::AfterDoorResource"),
                "sound-only door loader stays detached on the motor route");
            foreach (string handler in new[] { "ObserveQueuedAttack", "AroundAimedAttack", "AfterWindup" })
                sc.Equal(0,lines.Count(line=>line.Split((char)9)[5] == "DualSenseHooks::"+handler),handler+" warnings disabled");
            sc.Equal(c2NativeHooks+bodyHooks.Length+doorHooks.Length+liftHooks.Length+worldHooks.Length+catalogueHooks.Length,
                lines.Length,"C2 plus local catalogue without sound-only resources or warnings");
            sc.True(ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true), "detach releases the Pad native hooks");
            sc.Equal(initial, HookHub.InstallLines().Count, "detach clears the late subscription journal");
            CheckChargeCalls(sc, "after_detach", baseBow, heavyBow);
        }
        catch (TargetInvocationException error)
        {
            throw new InvalidOperationException("stand-in bow route error: " + error.GetBaseException(), error);
        }
        finally
        {
            ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true);
            foreach (var accessor in accessors)
                standIn.Unpatch(accessor, HarmonyPatchType.All, standIn.Id);
            s_bowAdapters.Clear();
        }
    }

    private static void CheckChargeCalls(Sc sc, string stage, NativeLeaf baseBow, NativeLeaf heavyBow)
    {
        const int calls = 10_000;
        foreach (var (name, leaf) in new[] { ("BaseBow", baseBow), ("HeavyBow", heavyBow) })
        {
            int redirects = leaf.RedirectCalls, subscribers = leaf.SubscriberCalls;
            int sum = 0;
            for (int i = 0; i < calls; i++)
                sum += leaf.Invoke(i);
            redirects = leaf.RedirectCalls - redirects;
            subscribers = leaf.SubscriberCalls - subscribers;
            Console.WriteLine($"DS bow {name} stage={stage} calls={calls} redirect_shim_entries={redirects} subscriber_calls={subscribers} native_entry_restored={leaf.EntryRestored}");
            sc.Equal(calls * (calls - 1) / 2 + 7 * calls, sum, $"{name} retains native charge calls at {stage}");
            sc.Equal(0, redirects + subscribers, $"{name} charge crosses no Pad shim at {stage}");
        }
    }

    private sealed class NativeLeaf : IDisposable
    {
        private static readonly NativeHooks s_native = new();
        private static readonly Type s_managerType = typeof(HashlinkHooks).Assembly.GetType("ModCore.Hooks.HashlinkHookManager", true)!;
        private static readonly MethodInfo s_add = AccessTools.DeclaredMethod(s_managerType, "AddHook");
        private static readonly MethodInfo s_remove = AccessTools.DeclaredMethod(s_managerType, "RemoveHook");
        private static readonly byte[] s_prologue = [0x8B, 0xC1, 0x83, 0xC0, 7, 0xC3, 0x90, 0x90,
            0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90];

        internal readonly object Manager = RuntimeHelpers.GetUninitializedObject(s_managerType);
        internal readonly RouteCall Invoke;
        private readonly nint _address;
        private readonly RouteCall _shim;
        private readonly HlCallback _callback;
        private readonly List<Delegate> _handlers = new();
        private NativeHooks.HookHandle? _handle;
        private RouteCall? _trampoline;
        private int _redirectCalls, _subscriberCalls;
        internal int RedirectCalls => _redirectCalls;
        internal int SubscriberCalls => _subscriberCalls;
        internal nint Original => _handle?.Original ?? 0;
        internal nint RedirectTarget => _callback.RedirectTarget;
        internal bool EntryRestored => BytesEqual(_address, s_prologue);

        internal NativeLeaf()
        {
            _address = VirtualAlloc(0, 4096, 0x3000, 0x40);
            if (_address == 0)
                throw new InvalidOperationException("could not allocate the offline native target");
            Marshal.Copy(s_prologue, 0, _address, s_prologue.Length);
            Invoke = Marshal.GetDelegateForFunctionPointer<RouteCall>(_address);
            _shim = Dispatch;
            _callback = (HlCallback)Activator.CreateInstance(typeof(HlCallback),
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [Invoke.Method], null)!;
            var adapter = new DynamicMethod("hook_adapt_42", typeof(int), [s_managerType, typeof(int)], typeof(NativeLeaf), true);
            var il = adapter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ret);
            _callback.Target = adapter.CreateDelegate(typeof(RouteCall), Manager);
            Assign("function", RuntimeHelpers.GetUninitializedObject(typeof(HashlinkFunction)));
            Assign("callback", _callback);
            Assign("hooks", _handlers);
        }

        internal void Add(Delegate handler)
        {
            if (_handle == null)
            {
                var handle = s_native.CreateHook(_address, Marshal.GetFunctionPointerForDelegate(_shim));
                _handle = handle;
                Assign("hook", handle);
                _trampoline = Marshal.GetDelegateForFunctionPointer<RouteCall>(handle.Original);
                _callback.RedirectTarget = handle.Original;
            }
            s_add.Invoke(Manager, [handler]);
        }

        internal void Remove(Delegate handler) => s_remove.Invoke(Manager, [handler]);
        internal int CallOriginal(int value) => _trampoline!(value);
        private void Assign(string name, object value) => AccessTools.DeclaredField(s_managerType, name).SetValue(Manager, value);

        private int Dispatch(int value)
        {
            if (_callback.RedirectTarget != 0)
            {
                Interlocked.Increment(ref _redirectCalls);
                return CallOriginal(value);
            }
            Interlocked.Increment(ref _subscriberCalls);
            return ((RouteCall)_handlers[0])(value);
        }

        public void Dispose()
        {
            if (_handle is { } handle && handle.Original != 0)
                handle.Disable();
            GC.KeepAlive(_shim);
            VirtualFree(_address, 0, 0x8000);
        }
    }

    private static bool BytesEqual(nint address, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
            if (Marshal.ReadByte(address, i) != bytes[i])
                return false;
        return true;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);
}
