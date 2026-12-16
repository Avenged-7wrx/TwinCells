// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using HarmonyLib;

namespace TwinCells.Tests.Parts.G10;

// Supply local field storage to the pinned GameProxy getters without loading a HashLink VM.
// Primitive getters read their cached offsets. Reference getters resolve the stored object through
// HaxeProxyHelper.GetProxy and the pinned IExtraData implementation, including its reader lock.
internal sealed class ColdUploadGraph : IDisposable
{
    private const int StorageSize = 256;
    private static readonly FieldInfo ObjectField = AccessTools.Field(typeof(HaxeProxyBase), "<HashlinkObj>k__BackingField");
    private static readonly FieldInfo PointerField = AccessTools.Field(typeof(HashlinkObj), "<HashlinkPointer>k__BackingField");
    private static readonly FieldInfo ExtraDataField = AccessTools.Field(typeof(HashlinkObj), "extraData");
    private static readonly FieldInfo LockField = AccessTools.Field(typeof(HashlinkObj), "dataLock");
    private readonly DualSenseLiveCases.ProxyWorld _world;
    private readonly Dictionary<object, Fields> _objects = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FieldInfo, (object Original, int Offset)> _caches = new();
    private readonly List<nint> _allocations = new();
    private readonly List<ReaderWriterLockSlim> _locks = new();

    private sealed class Fields : HashlinkObj, IHashlinkFieldObject
    {
        // Instances are created without the VM-owning base constructor.
        private Fields() : base(default(HashlinkObjPtr)) { }
        internal Dictionary<string, object> References = null!;
        internal bool CountReads;
        internal int ReadCount;

        public object? GetFieldValue(string name)
        {
            if (CountReads) ReadCount++;
            return References.TryGetValue(name, out var value) ? value : null;
        }
        public object? GetFieldValue(int field) => throw new NotSupportedException();
        public void SetFieldValue(string name, object? value) => throw new NotSupportedException();
        public void SetFieldValue(int field, object? value) => throw new NotSupportedException();
    }

    internal ColdUploadGraph(DualSenseLiveCases.ProxyWorld world)
    {
        _world = world;
        _world.UseStoredAddresses(true);
    }

    private Fields Back(object proxy)
    {
        if (_objects.TryGetValue(proxy, out var known)) return known;
        var fields = (Fields)RuntimeHelpers.GetUninitializedObject(typeof(Fields));
        fields.References = new(StringComparer.Ordinal);
        var rw = new ReaderWriterLockSlim();
        _locks.Add(rw);
        nint address = Marshal.AllocHGlobal(StorageSize);
        _allocations.Add(address);
        Marshal.Copy(new byte[StorageSize], 0, address, StorageSize);
        PointerField.SetValue(fields, address);
        ExtraDataField.SetValue(fields, proxy);
        LockField.SetValue(fields, rw);
        ObjectField.SetValue(proxy, fields);
        _objects.Add(proxy, fields);
        return fields;
    }

    private int Cache(Type type, string name, bool primitive)
    {
        var getter = AccessTools.PropertyGetter(type, name) ?? throw new MissingMemberException(type.Name, name);
        var field = AccessTools.Field(getter.DeclaringType, "cachedFieldInfo_" + name) ?? throw new MissingFieldException(type.Name, name);
        if (_caches.TryGetValue(field, out var saved)) return saved.Offset;
        int offset = primitive ? (_caches.Count + 1) * sizeof(long) : 0;
        if (offset > StorageSize - sizeof(long)) throw new InvalidOperationException("test field exceeds its allocation");
        var cache = Activator.CreateInstance(field.FieldType)!;
        AccessTools.Field(field.FieldType, "hasCache").SetValue(cache, true);
        AccessTools.Field(field.FieldType, "offset").SetValue(cache, (nint)offset);
        _caches.Add(field, (field.GetValue(null)!, offset));
        field.SetValue(null, cache);
        return offset;
    }

    internal void Attach(object proxy) => Back(proxy);

    internal void Identity(object proxy) => Back(proxy);

    internal void Link(object owner, Type type, string name, object reference)
    {
        Cache(type, name, false);
        Back(owner).References[name] = Back(reference);
    }

    internal nint Int(object owner, Type type, string name, int value)
    {
        nint address = Back(owner).HashlinkPointer + Cache(type, name, true);
        Marshal.WriteInt32(address, value);
        return address;
    }

    internal Action<int> IntegerField(object owner, Type type, string name, int value)
    {
        nint address = Int(owner, type, name, value);
        return next => Marshal.WriteInt32(address, next);
    }

    internal Action<double> DoubleField(object owner, Type type, string name, double value)
    {
        nint address = Back(owner).HashlinkPointer + Cache(type, name, true);
        Marshal.WriteInt64(address, BitConverter.DoubleToInt64Bits(value));
        return next => Marshal.WriteInt64(address, BitConverter.DoubleToInt64Bits(next));
    }

    internal void Pointer(object owner, Type type, string name, nint value)
    {
        nint address = Back(owner).HashlinkPointer + Cache(type, name, true);
        Marshal.WriteIntPtr(address, value);
    }

    internal dc.String Name(string text)
    {
        var name = (dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
        nint chars = Marshal.StringToHGlobalUni(text);
        _allocations.Add(chars);
        Int(name, typeof(dc.String), "length", text.Length);
        Pointer(name, typeof(dc.String), "bytes", chars);
        return name;
    }

    // One deliberate contention control outside the timed population. The pinned getter has to
    // queue behind a real reader/writer lock. The caller must abandon the remaining haptic work.
    internal (bool Queued, int Reads, double Microseconds) HoldWrapperWriter(object proxy, Action upload)
    {
        var fields = Back(proxy);
        var rw = (ReaderWriterLockSlim)LockField.GetValue(fields)!;
        using var ready = new ManualResetEventSlim();
        bool queued = false;
        int done = 0;
        var writer = new Thread(() =>
        {
            rw.EnterWriteLock();
            try
            {
                ready.Set();
                long cutoff = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                while (rw.WaitingReadCount == 0 && Volatile.Read(ref done) == 0 && Stopwatch.GetTimestamp() < cutoff)
                    Thread.SpinWait(32);
                queued = rw.WaitingReadCount != 0;
                if (queued)
                {
                    long release = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5000;
                    while (Stopwatch.GetTimestamp() < release) Thread.SpinWait(16);
                }
            }
            finally { rw.ExitWriteLock(); }
        }) { IsBackground = true };
        writer.Start();
        fields.CountReads = true;
        long elapsed;
        try
        {
            if (!ready.Wait(3000)) throw new TimeoutException("proxy writer did not start");
            long start = Stopwatch.GetTimestamp();
            upload();
            elapsed = Stopwatch.GetTimestamp() - start;
        }
        finally
        {
            Volatile.Write(ref done, 1);
            writer.Join();
            fields.CountReads = false;
        }
        return (queued, fields.ReadCount, elapsed * (1e6 / Stopwatch.Frequency));
    }

    public void Dispose()
    {
        try
        {
            foreach (var cache in _caches) cache.Key.SetValue(null, cache.Value.Original);
            foreach (var pair in _objects) ObjectField.SetValue(pair.Key, null);
            foreach (nint address in _allocations) Marshal.FreeHGlobal(address);
            foreach (var rw in _locks) rw.Dispose();
        }
        finally { _world.UseStoredAddresses(false); }
    }
}
