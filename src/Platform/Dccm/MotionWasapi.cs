// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using TwinCells.Platform.Haptics;

namespace TwinCells.Platform;

[ComVisible(true), Guid("7991eec9-7e89-4d85-8390-6c703cec60c0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMotionDeviceNotice
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, MotionPropertyKey key);
}
[StructLayout(LayoutKind.Sequential)] public struct MotionPropertyKey { public Guid Format; public uint Id; }
[ComVisible(true), Guid("641dd20b-4d41-49cc-aba3-174b9477bb08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMotionSessionNotice { [PreserveSig] int OnSessionCreated(nint session); }

// Only state transitions are consumed. All other event payloads are borrowed for the callback.
[ComVisible(true), Guid("24918acc-64b3-37c1-8ca9-74a66e9957a8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMotionStateNotice
{
    [PreserveSig] int OnDisplayNameChanged(nint name, nint context);
    [PreserveSig] int OnIconPathChanged(nint path, nint context);
    [PreserveSig] int OnSimpleVolumeChanged(float volume, int muted, nint context);
    [PreserveSig] int OnChannelVolumeChanged(uint channels, nint levels, uint changed, nint context);
    [PreserveSig] int OnGroupingParamChanged(nint grouping, nint context);
    [PreserveSig] int OnStateChanged(int state);
    [PreserveSig] int OnSessionDisconnected(int reason);
}

internal readonly record struct MotionEndpoint(string Id, Guid Container, bool Active, bool Render);
internal static class MotionEndpoints
{
    internal static string? Match(Guid hid, ReadOnlySpan<MotionEndpoint> endpoints)
    {
        if (hid == Guid.Empty) return null;
        string? match = null;
        foreach (var e in endpoints)
            if (e.Active && e.Render && e.Container == hid)
            {
                if (match != null) return null;
                match = e.Id;
            }
        return match;
    }

    internal static bool Format(nint w) => w != 0 && (ushort)Marshal.ReadInt16(w) == 0xfffe &&
        Marshal.ReadInt16(w, 16) >= 22 && Marshal.ReadInt16(w, 2) == 4 && Marshal.ReadInt32(w, 4) == 48000 &&
        Marshal.ReadInt32(w, 8) == 768000 && Marshal.ReadInt16(w, 12) == 16 && Marshal.ReadInt16(w, 14) == 32 &&
        Marshal.ReadInt16(w, 18) == 32 && Marshal.ReadInt32(w, 20) == 0x33 &&
        Marshal.PtrToStructure<Guid>(w + 24) == new Guid("00000003-0000-0010-8000-00aa00389b71");
}

// All COM objects belong to one MTA audio thread. No SDL audio calls, exclusive mode, conversion,
// endpoint policy setters, volume controls or accessors for the game's own audio client.
internal sealed class MotionWasapi : IMotionSink
{
    private static int s_owned;
    private static readonly Guid Session = new("00e9c81f-69cd-416f-92a5-7068828e8d42");
    private static readonly Key ContainerKey = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    private readonly AutoResetEvent _ready = new(false);
    private Enumerator? _enumerator;
    private Device? _device;
    private AudioClient? _audio;
    private RenderClient? _render;
    private SessionManager? _sessions;
    private Watch? _watch;
    private readonly Dictionary<string, SessionControl2> _observed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _foreignIds = new(StringComparer.Ordinal);
    private string? _privateId;
    private bool _deviceWatch, _sessionWatch, _started;
    private uint _size;

    internal static IMotionSink? Open(string path)
    {
        if (Interlocked.CompareExchange(ref s_owned, 1, 0) != 0) throw new InvalidOperationException("private client already owned");
        var s = new MotionWasapi();
        try { s.Initialize(path); return s; }
        catch { s.Dispose(); throw; }
    }

    private void Initialize(string path)
    {
        Guid container = HidContainer(path, out string hidReason);
        if (container == Guid.Empty) throw new InvalidOperationException(hidReason);
        _enumerator = CreateEnumerator();
        var renders = ListRenders(_enumerator);
        string? id = MotionEndpoints.Match(container, renders);
        if (id == null)
            throw new InvalidOperationException($"render match count={Array.FindAll(renders, e => e.Container == container).Length}");
        _watch = new Watch(id);
        Check(_enumerator.RegisterEndpointNotificationCallback(_watch));
        _deviceWatch = true;
        // Defaults are compared for exclusion only. They are never used as an activation target.
        for (int role = 0; role < 3; role++)
        {
            int hr = _enumerator.GetDefaultAudioEndpoint(0, role, out var def);
            if (hr == unchecked((int)0x80070490)) continue;
            Check(hr, $"GetDefaultAudioEndpoint(render, role={role})");
            try { Check(def.GetId(out string name)); if (_watch.IsTarget(name)) throw new InvalidOperationException($"target is render default role={role}"); }
            finally { Release(def); }
        }
        Check(_enumerator.GetDevice(id, out _device));
        if (ReadContainer(_device) != container) throw new InvalidOperationException("endpoint container changed");
        _sessions = (SessionManager)Activate(_device, typeof(SessionManager).GUID);
        // Enumeration or a volume probe may create an inactive session for this PID on every endpoint.
        // Observe it before reading its state so activation during or after the check also retires HD.
        CheckGameSessions("before Initialize", inventory: true);
        _audio = (AudioClient)Activate(_device, typeof(AudioClient).GUID);
        Check(_audio.GetMixFormat(out nint format));
        try
        {
            if (!MotionEndpoints.Format(format))
                throw new InvalidOperationException("unsupported endpoint mix format (requires 48 kHz four-channel float mask 0x33)");
            _watch.CheckRoute();
            Guid session = Session;
            Check(_audio.Initialize(0, 0x40000 | 0x80000, 300000, 0, format, ref session)); // shared, EVENTCALLBACK | NOPERSIST
        }
        finally { Marshal.FreeCoTaskMem(format); }
        Check(_audio.GetBufferSize(out _size));
        if (_size == 0 || _size > 48000) throw new InvalidOperationException($"invalid shared buffer frames={_size}");
        Check(_audio.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle()));
        _render = (RenderClient)Service(_audio, typeof(RenderClient).GUID);
        var control = (SessionControl)Service(_audio, typeof(SessionControl).GUID);
        try { Check(((SessionControl2)control).GetSessionInstanceIdentifier(out _privateId)); }
        finally { Release(control); }
        Check(_sessions.RegisterSessionNotification(_watch));
        _sessionWatch = true;
        _watch.TakeSessionChange();
        CheckGameSessions("after Initialize");
        _watch.CheckRoute();
    }

    public void Resume()
    {
        CheckRoute();
        // Prime with explicitly silent frames before starting the private client.
        Check(_render!.GetBuffer(_size, out _));
        Check(_render.ReleaseBuffer(_size, 2));
        Check(_audio!.Start());
        _started = true;
    }

    public void Pause()
    {
        Check(_audio!.Stop());
        Check(_audio.Reset());
        _started = false;
    }

    private void CheckRoute()
    {
        if (_watch!.TakeSessionChange()) CheckGameSessions("new session");
        _watch.CheckRoute();
    }

    public void ValidateRoute() => CheckRoute();

    private void CheckGameSessions(string stage, bool inventory = false)
    {
        Check(_sessions!.GetSessionEnumerator(out var list));
        try
        {
            Check(list.GetCount(out int n));
            for (int i = 0; i < n; i++)
            {
                Check(list.GetSession(i, out var control));
                bool retained = false;
                try
                {
                    var c = (SessionControl2)control;
                    Check(c.GetProcessId(out uint pid));
                    Check(c.GetSessionInstanceIdentifier(out string id));
                    if (pid != (uint)Environment.ProcessId)
                    {
                        if (inventory) _foreignIds.Add(id);
                        else if (!_foreignIds.Contains(id)) throw new InvalidOperationException($"new foreign session {stage}");
                        continue;
                    }
                    if (id == _privateId) continue;
                    if (!_observed.ContainsKey(id))
                    {
                        Check(c.RegisterAudioSessionNotification(_watch!));
                        _observed.Add(id, c);
                        retained = true;
                    }
                    Check(c.GetState(out int state));
                    if (state != 0 && state != 2)
                        throw new InvalidOperationException($"game audio session state={state} {stage}");
                }
                finally { if (!retained) Release(control); }
            }
        }
        finally { Release(list); }
    }

    private int _cancelled;
    public void CancelWait()
    {
        Volatile.Write(ref _cancelled, 1);
        try { _ready.Set(); } catch (ObjectDisposedException) { } // Render thread already released the stream.
    }

    public int Available()
    {
        if (Volatile.Read(ref _cancelled) != 0) return 0;
        CheckRoute();
        bool ready = _ready.WaitOne(300);
        if (Volatile.Read(ref _cancelled) != 0) return 0;
        CheckRoute();
        if (!ready) throw new TimeoutException("WASAPI render event timeout");
        Check(_audio!.GetCurrentPadding(out uint pad));
        if (pad > _size) throw new InvalidOperationException($"invalid padding {pad}/{_size}");
        return (int)(_size - pad);
    }

    public void Write(float[] block, int frames, MotionSession owner, int epoch)
    {
        Check(_render!.GetBuffer((uint)frames, out nint dest));
        bool audible = false;
        try
        {
            if (_watch!.MayWrite && owner.BlockCurrent(epoch))
            {
                Marshal.Copy(block, 0, dest, frames * 4);
                audible = _watch.MayWrite && owner.BlockCurrent(epoch);
            }
        }
        finally { Check(_render.ReleaseBuffer((uint)frames, audible ? 0u : 2u)); }
    }

    public void Dispose()
    {
        try
        {
            if (_started) { _audio!.Stop(); _audio.Reset(); }
            if (_sessionWatch) _sessions!.UnregisterSessionNotification(_watch!);
            foreach (var control in _observed.Values)
            {
                control.UnregisterAudioSessionNotification(_watch!);
                Release(control);
            }
            if (_deviceWatch) _enumerator!.UnregisterEndpointNotificationCallback(_watch!);
        }
        finally
        {
            try { Release(_render); Release(_audio); Release(_sessions); Release(_device); Release(_enumerator); }
            finally { _ready.Dispose(); Volatile.Write(ref s_owned, 0); }
        }
    }

    private static Enumerator CreateEnumerator()
    {
        try { return (Enumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("bcde0395-e52f-467c-8e3d-c4579291692e"), true)!)!; }
        catch (COMException e) { throw new COMException($"Create MMDeviceEnumerator HRESULT=0x{e.HResult:X8}", e.HResult); }
    }
    private static void Check(int hr, [CallerArgumentExpression(nameof(hr))] string? operation = null)
    {
        if (hr < 0) throw new COMException($"{operation} HRESULT=0x{hr:X8}", hr);
    }
    private static void Release(object? obj) { if (obj != null) Marshal.ReleaseComObject(obj); }
    private static object Activate(Device device, Guid iid)
    { Check(device.Activate(ref iid, 23, 0, out var obj)); return obj; }
    private static object Service(AudioClient client, Guid iid)
    { Check(client.GetService(ref iid, out var obj)); return obj; }

    private static MotionEndpoint[] ListRenders(Enumerator enumerator)
    {
        Check(enumerator.EnumAudioEndpoints(0, 1, out var devices)); // eRender, DEVICE_STATE_ACTIVE
        try
        {
            Check(devices.GetCount(out uint count));
            var result = new List<MotionEndpoint>();
            for (uint i = 0; i < count; i++)
            {
                Check(devices.Item(i, out var device));
                try
                {
                    Check(device.GetId(out string id));
                    result.Add(new(id, ReadContainer(device), true, true));
                }
                finally { Release(device); }
            }
            return result.ToArray();
        }
        finally { Release(devices); }
    }

    // Read-only inventory seam used to check the selected interface without initializing an audio client.
    internal static string? Inspect(string path)
    {
        var enumerator = CreateEnumerator();
        try { return MotionEndpoints.Match(HidContainer(path, out _), ListRenders(enumerator)); }
        finally { Release(enumerator); }
    }

    private static Guid ReadContainer(Device device)
    {
        Check(device.OpenPropertyStore(0, out var store));
        try
        {
            var key = ContainerKey;
            Check(store.GetValue(ref key, out var v));
            try { return v.Type == 72 && v.Value != 0 ? Marshal.PtrToStructure<Guid>(v.Value) : Guid.Empty; }
            finally { PropVariantClear(ref v); }
        }
        finally { Release(store); }
    }

    private static Guid HidContainer(string path, out string reason)
    {
        reason = "invalid physical Sony USB HID path";
        if (!DualSenseSdl.IsHardwarePath(path, 0x054c, 0x0ce6)) return Guid.Empty;
        nint set = SetupDiCreateDeviceInfoList(0, 0);
        if (set == -1)
        {
            int error = Marshal.GetLastPInvokeError();
            reason = $"SetupDiCreateDeviceInfoList error={error}";
            return Guid.Empty;
        }
        try
        {
            var iface = new Info { Size = Marshal.SizeOf<Info>() };
            if (!SetupDiOpenDeviceInterfaceW(set, path, 0, ref iface))
            {
                int error = Marshal.GetLastPInvokeError();
                reason = $"SetupDiOpenDeviceInterface error={error}";
                return Guid.Empty;
            }
            var device = new Info { Size = Marshal.SizeOf<Info>() };
            // The documented size query also fills SP_DEVINFO_DATA for this exact interface.
            if (SetupDiGetDeviceInterfaceDetailW(set, ref iface, 0, 0, out uint required, ref device) ||
                Marshal.GetLastPInvokeError() != 122 || required == 0 || device.Index == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                uint instance = device.Index;
                reason = $"HID detail error={error} size={required} instance={instance}";
                return Guid.Empty;
            }
            uint size = 16;
            var key = ContainerKey;
            int status = CM_Get_DevNode_PropertyW(device.Index, ref key, out uint type, out Guid value, ref size, 0);
            if (status == 0 && type == 13 && size == 16 && value != Guid.Empty) return value;
            reason = $"HID container property status={status} type={type} size={size}";
            return Guid.Empty;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Info { public int Size; public Guid Class; public uint Index; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Key(Guid fmt, uint pid) { public Guid Format = fmt; public uint Id = pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct Variant
    { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public nint Value; }
    [DllImport("setupapi.dll", SetLastError = true)] private static extern nint SetupDiCreateDeviceInfoList(nint cls, nint hwnd);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiOpenDeviceInterfaceW(nint set, string path, uint flags, ref Info iface);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref Info iface, nint detail, uint size, out uint required, ref Info device);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern int CM_Get_DevNode_PropertyW(uint instance, ref Key key, out uint type, out Guid value, ref uint size, uint flags);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref Variant value);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class Watch(string id) : IMotionDeviceNotice, IMotionSessionNotice, IMotionStateNotice
    {
        private string? _reason;
        private int _changed;
        internal bool Lost => Volatile.Read(ref _reason) != null;
        internal bool MayWrite => !Lost && Volatile.Read(ref _changed) == 0;
        internal bool TakeSessionChange() => Interlocked.Exchange(ref _changed, 0) != 0;
        private void Retire(string reason) => Interlocked.CompareExchange(ref _reason, reason, null);
        internal void CheckRoute()
        {
            if (Volatile.Read(ref _reason) is string reason) throw new InvalidOperationException(reason);
        }
        internal bool IsTarget(string? other) => string.Equals(id, other, StringComparison.OrdinalIgnoreCase);
        public int OnDeviceStateChanged(string endpoint, uint state) { if (state != 1 && IsTarget(endpoint)) Retire("target no longer active"); return 0; }
        public int OnDeviceAdded(string endpoint) => 0;
        public int OnDeviceRemoved(string endpoint) { if (IsTarget(endpoint)) Retire("target removed"); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string? endpoint) { if (flow == 0 && IsTarget(endpoint)) Retire($"target became render default role={role}"); return 0; }
        public int OnPropertyValueChanged(string endpoint, MotionPropertyKey key)
        {
            if (IsTarget(endpoint))
            {
                if (key.Format == ContainerKey.Format && key.Id == ContainerKey.Id) Retire("target container changed");
                if (key.Format == new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c")) Retire("target format changed");
            }
            return 0;
        }
        // No COM in notification callbacks. Gate outgoing frames until the MTA has classified a new session.
        public int OnSessionCreated(nint session) { Interlocked.Exchange(ref _changed, 1); return 0; }
        public int OnStateChanged(int state) { if (state == 1) Retire("observed game audio session became active"); return 0; }
        public int OnSessionDisconnected(int reason) => 0;
        public int OnDisplayNameChanged(nint name, nint context) => 0;
        public int OnIconPathChanged(nint path, nint context) => 0;
        public int OnSimpleVolumeChanged(float volume, int muted, nint context) => 0;
        public int OnChannelVolumeChanged(uint channels, nint levels, uint changed, nint context) => 0;
        public int OnGroupingParamChanged(nint grouping, nint context) => 0;
    }

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Enumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out DeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out Device device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out Device device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMotionDeviceNotice callback);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMotionDeviceNotice callback);
    }
    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceCollection
    { [PreserveSig] int GetCount(out uint n); [PreserveSig] int Item(uint index, out Device device); }
    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Device
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, nint data, [MarshalAs(UnmanagedType.IUnknown)] out object value);
        [PreserveSig] int OpenPropertyStore(uint flags, out PropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface PropertyStore
    { void Slot0(); void Slot1(); [PreserveSig] int GetValue(ref Key key, out Variant value); }
    [ComImport, Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface AudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, nint format, ref Guid session);
        [PreserveSig] int GetBufferSize(out uint frames);
        void GetStreamLatency();
        [PreserveSig] int GetCurrentPadding(out uint frames);
        void IsFormatSupported();
        [PreserveSig] int GetMixFormat(out nint format);
        void GetDevicePeriod();
        [PreserveSig] int Start(); [PreserveSig] int Stop(); [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }
    [ComImport, Guid("f294acfc-3146-4483-a7bf-addca7c260e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface RenderClient
    { [PreserveSig] int GetBuffer(uint frames, out nint dest); [PreserveSig] int ReleaseBuffer(uint frames, uint flags); }
    [ComImport, Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionManager
    {
        void Slot0(); void Slot1(); [PreserveSig] int GetSessionEnumerator(out SessionList list);
        [PreserveSig] int RegisterSessionNotification(IMotionSessionNotice watch); [PreserveSig] int UnregisterSessionNotification(IMotionSessionNotice watch);
    }
    [ComImport, Guid("e2f5bb11-0570-40ca-acdd-3aa01277dee8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionList { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, out SessionControl control); }
    [ComImport, Guid("f4b1a599-7266-4319-a8ca-e70acb11e8cd"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionControl { }
    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface SessionControl2
    {
        [PreserveSig] int GetState(out int state);
        void Slot1(); void Slot2(); void Slot3(); void Slot4(); void Slot5(); void Slot6();
        [PreserveSig] int RegisterAudioSessionNotification(IMotionStateNotice callback);
        [PreserveSig] int UnregisterAudioSessionNotification(IMotionStateNotice callback);
        void GetSessionIdentifier(); [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
