// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Reflection;
using dc.en;
using dc.en.mob.boss.gardener;
using dc.tool.atk;
using dc.tool.atk.atkSources;
using Hashlink.Reflection.Members;
using Hashlink.Wrapper.Callbacks;

namespace Hashlink { public interface IHashlinkPointer { nint HashlinkPointer { get; } } }

namespace Hashlink.Reflection.Members
{
    internal sealed record HashlinkFunction(int Index)
    {
        public nint EntryPointer => Index;
    }
}

namespace Hashlink.Marshaling
{
    internal static class HashlinkMarshal
    {
        internal static HashlinkMarshalTestModule Module { get; } = new();
    }

    internal sealed class HashlinkMarshalTestModule
    {
        public HashlinkFunction GetFunctionByFIndex(int index) => new(index);
    }
}

namespace HaxeProxy.Runtime
{
    public delegate void HlAction();
    public sealed class Ref<T> { public T? Value; }
}

namespace HaxeProxy.Runtime.Internals
{
    internal static class HaxeProxyHelper
    {
        public static object? GetProxy<T>(object? value) where T : class => value as T;
    }
}

namespace Hashlink.Proxy.Objects
{
    public sealed class HashlinkVirtual(Mob value)
    {
        public object GetValue() => value;
    }
}

namespace Hashlink.Virtuals
{
    public sealed class virtual_applyBossRushModifier_isAlive_type_(Mob mob)
    {
        public object HashlinkObj { get; } = new Hashlink.Proxy.Objects.HashlinkVirtual(mob);
    }
}

namespace Hashlink.UnsafeUtilities
{
    internal static class UtilityDelegates
    {
        public static Delegate CreateAdaptDelegate(Delegate source, Type type) =>
            source.Target == null ? source.Method.CreateDelegate(type) : source.Method.CreateDelegate(type, source.Target);
    }
}

namespace Hashlink.Proxy.Clousre
{
    internal sealed class HashlinkClosure(Delegate original, nint pointer)
    {
        public T CreateDelegate<T>() where T : Delegate =>
            (T)Hashlink.UnsafeUtilities.UtilityDelegates.CreateAdaptDelegate(original, typeof(T));
        public nint FunctionPtr { get; } = pointer;
    }
}

namespace Hashlink.Wrapper.Callbacks
{
    internal sealed class HlCallback(Delegate entry)
    {
        public Delegate Target { get; set; } = entry;
        public nint RedirectTarget { get; set; }
    }
}

namespace ModCore.Modules
{
    internal sealed class HashlinkHooks
    {
        private readonly Dictionary<nint, TestManager> managers = new();
        internal static HashlinkHooks Instance { get; } = new();

        internal TestManager Manager(int index)
        {
            if (!managers.TryGetValue(index, out var manager))
                managers.Add(index, manager = new TestManager(index));
            return manager;
        }

        internal static int Index(EventInfo ev) => (ev.DeclaringType!.Name, ev.Name) switch
        {
            ("Hook_Mob", "initLife") => 977,
            ("Hook_Mob", "init") => 978,
            ("Hook_Mob", "initSkills") => 1019,
            ("Hook_Mushroom", "init") => 9477,
            ("Hook_MobAttackSource", "computeReduceMul") => 21272,
            _ => 0,
        };
    }

    internal sealed class TestManager
    {
        private readonly List<Delegate> hooks = new();
        private readonly HlCallback callback;
        private readonly Hashlink.Proxy.Clousre.HashlinkClosure origClosure;
        private readonly Delegate _vanilla;
        internal int Handlers => hooks.Count;
        internal nint Redirect => callback.RedirectTarget;
        internal nint VanillaPointer => origClosure.FunctionPtr;

        internal TestManager(int index)
        {
            (Delegate Entry, Delegate Vanilla) route = index switch
            {
                977 => ((Delegate)(Action<object, double, object?>)hook_adapt_977, (Action<object, double, object?>)VanillaLife),
                978 => ((Delegate)(Action<object>)hook_adapt_978, (Action<object>)VanillaMob),
                1019 => ((Delegate)(Action<object>)hook_adapt_1019, (Action<object>)VanillaSkills),
                9477 => ((Delegate)(Action<object>)hook_adapt_9477, (Action<object>)VanillaMushroom),
                21272 => ((Delegate)(Func<object, object, object, double>)hook_adapt_21272, (Func<object, object, object, double>)VanillaDamage),
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };
            _vanilla = route.Vanilla;
            origClosure = new(route.Vanilla, index + 100000);
            callback = new(route.Entry) { RedirectTarget = origClosure.FunctionPtr };
        }

        internal void Add(Delegate handler)
        {
            hooks.Add(handler);
            callback.RedirectTarget = 0;
        }

        internal void Remove(Delegate handler) => hooks.Remove(handler);

        internal T Route<T>() where T : Delegate =>
            (T)Hashlink.UnsafeUtilities.UtilityDelegates.CreateAdaptDelegate(
                callback.RedirectTarget == 0 ? callback.Target : _vanilla, typeof(T));

        private double hook_adapt_21272(object self, object data, object target) =>
            DamageChain(hooks.Count - 1, (MobAttackSource)self, (AttackData)data, (dc.Entity)target);

        private double DamageChain(int index, MobAttackSource self, AttackData data, dc.Entity target) =>
            index < 0 ? VanillaDamage(self, data, target) :
            ((Hook_MobAttackSource.hook_computeReduceMul)hooks[index])(
                (s, a, t) => DamageChain(index - 1, s, a, t), self, data, target);

        private void hook_adapt_977(object self, double life, object? maxLife) =>
            ((Hook_Mob.hook_initLife)hooks[0])(VanillaInitLife, (Mob)self, life, (int?)maxLife);

        private void hook_adapt_978(object self) =>
            ((Hook_Mob.hook_init)hooks[0])(VanillaMob, (Mob)self);

        private void hook_adapt_1019(object self) =>
            ((Hook_Mob.hook_initSkills)hooks[0])(VanillaSkills, (Mob)self);

        private void hook_adapt_9477(object self) =>
            ((dc.en.mob.boss.gardener.Hook_Mushroom.hook_init)hooks[0])(VanillaMushroom, (Mushroom)self);

        internal static void VanillaInitLife(Mob mob, double life, int? maxLife) => mob.initLife(life, maxLife);
        private static void VanillaLife(object mob, double life, object? maxLife) => VanillaInitLife((Mob)mob, life, (int?)maxLife);
        private static void VanillaMob(object mob) => ((Mob)mob).initDone = true;
        private static void VanillaSkills(object mob) { }
        private static void VanillaMushroom(object entity)
        {
            var mushroom = (Mushroom)entity;
            mushroom.maxLife = mushroom.life = mushroom.oldLife = 99_990_000;
        }
        private static double VanillaDamage(object self, object data, object target) => 1.0;
    }
}

namespace TwinCells.Platform
{
    internal enum ModuleId { Difficulty = 33 }
    internal sealed class SwitchSnapshot { public bool DifficultyOff, Probe; }
    internal static class ModuleHost { public static SwitchSnapshot? ActiveSwitches = new(); }
    internal sealed record FaultPolicy(string Name, int Threshold, int Consecutive);

    internal sealed class FaultGate(string name, FaultPolicy policy)
    {
        public Action<string>? Sink;
        public bool Tripped { get; private set; }
        internal static int QaModule => 0;
        internal static int EnterModule(int module) => 0;
        internal static void ExitModule(int previous) { }
        internal void Ok() { }
        internal void Fail(Exception error)
        {
            Tripped = true;
            throw new InvalidOperationException("Unexpected fault in difficulty replay", error);
        }
    }

    internal static class HookHub
    {
        private static readonly Dictionary<EventInfo, Delegate> Registered = new();

        internal static void Begin(ModuleId module) { }
        internal static void Rollback(ModuleId module) => Registered.Clear();
        internal static (string? Failure, int Hooks) Commit(ModuleId module) => (null, Registered.Count);
        internal static EventInfo Event(Type type, string name) => type.GetEvent(name)!;
        internal static MethodBase Method(Type type, string name, params Type[] args) =>
            type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic, args)!;
        internal static T Handler<T>(Type type, string name) where T : Delegate => (T)Registered[Event(type, name)];

        internal static T? Optional<T>(Type type, string name) where T : Delegate =>
            Registered.GetValueOrDefault(Event(type, name)) as T;

        internal static void AddEvent(ModuleId module, EventInfo ev, Delegate handler, MethodBase? probe = null)
        {
            Registered.Add(ev, handler);
            int index = ModCore.Modules.HashlinkHooks.Index(ev);
            if (index != 0)
                ModCore.Modules.HashlinkHooks.Instance.Manager(index).Add(handler);
        }

        internal static void Remove(ModuleId module, EventInfo ev, Delegate handler)
        {
            Registered.Remove(ev);
            ModCore.Modules.HashlinkHooks.Instance.Manager(ModCore.Modules.HashlinkHooks.Index(ev)).Remove(handler);
        }
    }
}
