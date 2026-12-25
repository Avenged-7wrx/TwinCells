// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TwinCells.Platform.Haptics;
using TwinCells.Startup;

namespace TwinCells.Platform;

internal sealed class DualSenseSdl : ISdlPadApi
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetPad(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClosePad(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool IsConnected(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool IsVirtual(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IntProperty(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint UIntProperty(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ushort UShortProperty(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ULongProperty(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint PointerProperty(nint pad);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetError();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool BooleanProperty(uint properties, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.I1)] bool fallback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OpenHid([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteHid(nint hid, [In] byte[] report, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CloseHid(nint hid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool PadRumble(nint pad, ushort low, ushort high, uint duration);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool PlayHapticRumble(nint haptic, float strength, uint duration);
    private readonly GetPad _find, _open;
    private readonly ClosePad _close;
    private readonly IsConnected _connected;
    private readonly IsVirtual _virtual;
    private readonly IntProperty _type, _realType, _link;
    private readonly UShortProperty _vendor, _product;
    private readonly ULongProperty _steam;
    private readonly PointerProperty _path;
    private readonly UIntProperty _properties;
    private readonly PointerProperty _joystick, _openHaptic;
    private readonly ClosePad _closeHaptic;
    private readonly IsConnected _isJoystickHaptic, _initHaptic;
    private readonly PlayHapticRumble _playHaptic;
    private readonly GetError _error;
    private readonly BooleanProperty _boolean;
    private readonly OpenHid _openHid;
    private readonly WriteHid _writeHid;
    private readonly CloseHid _closeHid;
    private readonly byte[] _usbReport = new byte[1 + DualSensePacket.Size];
    private readonly PadRumble _rumble;
    private GetVersion? _steamPipe;
    private GetError? _steamInput;
    private UShortProperty? _steamSettings;
    private nint _steamModule;
    private static readonly object SteamGate = new();
    private static bool s_steamGone;

    // The game is about to unload the Steam client. False when a pad worker is still asking it.
    internal static bool TryRetireSteam(int waitMs)
    {
        if (!Monitor.TryEnter(SteamGate, waitMs))
            return false;
        s_steamGone = true;
        Monitor.Exit(SteamGate);
        return true;
    }

    // Read the owning process's existing Steam Input session. Never initialise Steam or poll it per frame.
    bool ISdlPadApi.SteamOwnsPlayStation
    {
        get
        {
            nint module = GetModuleHandleW("steam_api64.dll");
            if (module != 0 && module != _steamModule)
            {
                _steamPipe = Optional<GetVersion>(module, "SteamAPI_GetHSteamPipe");
                _steamInput = Optional<GetError>(module, "SteamAPI_SteamInput_v006");
                _steamSettings = Optional<UShortProperty>(module, "SteamAPI_ISteamInput_GetSessionInputConfigurationSettings");
                _steamModule = module;
            }
            lock (SteamGate)
                if (!s_steamGone && module != 0 && _steamPipe?.Invoke() is > 0 && _steamSettings != null && _steamInput?.Invoke() is nint input && input != 0)
                    return (_steamSettings(input) & 1) != 0; // k_ESteamInputConfigurationEnableType_Playstation
            // Until a Steam-launched session can be identified, leave its physical Sony to stock.
            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamVirtualGamepadInfo")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamGameId")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId"));
        }
    }

    private static T? Optional<T>(nint module, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(module, name, out nint address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    public string Instance { get; }
    public string Error => Marshal.PtrToStringUTF8(_error()) ?? "";

    private DualSenseSdl(nint module, string path)
    {
        Instance = $"DCCM SDL3 3.4.14 module={path} base=0x{module:X}";
        _find = Export<GetPad>(module, "SDL_GetGamepadFromID");
        _open = Export<GetPad>(module, "SDL_OpenGamepad");
        _close = Export<ClosePad>(module, "SDL_CloseGamepad");
        _connected = Export<IsConnected>(module, "SDL_GamepadConnected");
        _virtual = Export<IsVirtual>(module, "SDL_IsJoystickVirtual");
        _type = Export<IntProperty>(module, "SDL_GetGamepadType");
        _realType = Export<IntProperty>(module, "SDL_GetRealGamepadType");
        _link = Export<IntProperty>(module, "SDL_GetGamepadConnectionState");
        _vendor = Export<UShortProperty>(module, "SDL_GetGamepadVendor");
        _product = Export<UShortProperty>(module, "SDL_GetGamepadProduct");
        _steam = Export<ULongProperty>(module, "SDL_GetGamepadSteamHandle");
        _path = Export<PointerProperty>(module, "SDL_GetGamepadPath");
        _properties = Export<UIntProperty>(module, "SDL_GetGamepadProperties");
        _boolean = Export<BooleanProperty>(module, "SDL_GetBooleanProperty");
        _openHid = Export<OpenHid>(module, "SDL_hid_open_path");
        _writeHid = Export<WriteHid>(module, "SDL_hid_write");
        _closeHid = Export<CloseHid>(module, "SDL_hid_close");
        _rumble = Export<PadRumble>(module, "SDL_RumbleGamepad");
        _joystick = Export<PointerProperty>(module, "SDL_GetGamepadJoystick");
        _openHaptic = Export<PointerProperty>(module, "SDL_OpenHapticFromJoystick");
        _closeHaptic = Export<ClosePad>(module, "SDL_CloseHaptic");
        _isJoystickHaptic = Export<IsConnected>(module, "SDL_IsJoystickHaptic");
        _initHaptic = Export<IsConnected>(module, "SDL_InitHapticRumble");
        _playHaptic = Export<PlayHapticRumble>(module, "SDL_PlayHapticRumble");
        _error = Export<GetError>(module, "SDL_GetError");
    }

    internal static ISdlPadApi? Load()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return null;
        using var process = Process.GetCurrentProcess();
        ProcessModule? sdl = null;
        ProcessModule? bridge = null;
        foreach (ProcessModule module in process.Modules)
        {
            if (string.Equals(module.ModuleName, "SDL3.dll", StringComparison.OrdinalIgnoreCase))
            {
                if (sdl != null)
                    return null;
                sdl = module;
            }
            if (string.Equals(module.ModuleName, "sdl.hdll", StringComparison.OrdinalIgnoreCase))
            {
                if (bridge != null)
                    return null;
                bridge = module;
            }
        }
        if (sdl == null || bridge == null ||
            !string.Equals(Path.GetDirectoryName(sdl.FileName), Path.GetDirectoryName(bridge.FileName), StringComparison.OrdinalIgnoreCase) ||
            !MatchesPin(sdl.FileName))
            return null;

        // DCCM loaded SDL alongside sdl.hdll. Borrow the handle without loading, initializing or freeing SDL.
        nint handle = sdl.BaseAddress;
        return Export<GetVersion>(handle, "SDL_GetVersion")() == 3_004_014 ? new DualSenseSdl(handle, sdl.FileName) : null;
    }

    internal static bool MatchesPin(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)) == EnvironmentPins.DccmSdl3Sha256;
    }

    private static T Export<T>(nint module, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

    nint ISdlPadApi.Find(uint id) => _find(id);
    nint ISdlPadApi.Open(uint id) => _open(id);
    void ISdlPadApi.Close(nint pad) => _close(pad);
    bool ISdlPadApi.Connected(nint pad) => _connected(pad);

    nint ISdlPadApi.OpenTriggers(nint pad)
    {
        // Use only the HID path of the already selected wired Sony pad.
        string? path = Marshal.PtrToStringUTF8(_path(pad));
        return IsHardwarePath(path, 0x054C, 0x0CE6) ? _openHid(path!) : 0;
    }

    void ISdlPadApi.CloseTriggers(nint hid) => _closeHid(hid);

    int ISdlPadApi.Send(nint hid, byte[] packet)
    {
        // The pinned SDL gamepad effect API queues reports. Use a completed HID write so
        // the exit acknowledgement also covers the last neutral report's delivery to the driver.
        CopyUsbEffect(_usbReport, packet);
        return _writeHid(hid, _usbReport, (nuint)_usbReport.Length);
    }

    internal static void CopyUsbEffect(byte[] report, byte[] packet)
    {
        report[0] = 0x02; // DualSense USB output report ID, followed by the 47-byte effect.
        packet.CopyTo(report, 1);
    }

    bool ISdlPadApi.Rumble(nint pad, MotorPulse pulse) => _rumble(pad, pulse.Low, pulse.High, pulse.DurationMs);

    bool ISdlPadApi.HasStockHaptic(nint pad) => _isJoystickHaptic(_joystick(pad));

    nint ISdlPadApi.OpenStock(nint pad)
    {
        nint joystick = _joystick(pad);
        return joystick == 0 ? 0 : _openHaptic(joystick);
    }

    void ISdlPadApi.CloseStock(nint haptic) => _closeHaptic(haptic);

    bool ISdlPadApi.PlayStock(nint haptic, double strength, uint duration) =>
        _initHaptic(haptic) && _playHaptic(haptic, (float)strength, duration);

    uint ISdlPadApi.StockDuration(nint haptic)
    {
        // The pinned x64 SDL3 returns a reference to the existing haptic for the joystick. Its simple
        // rumble ID, effect type and last duration are at the offsets used by SDL_PlayHapticRumble.
        // The caller owns a reference and starts the embargo after this read, so this is an upper bound
        // even when the old cue started just before the hook attached.
        if (Marshal.ReadInt32(haptic, 0x34) < 0)
            return 0;
        return Marshal.ReadInt16(haptic, 0x38) switch
        {
            0x002 => unchecked((uint)Marshal.ReadInt32(haptic, 0x4C)), // sine
            0x800 => unchecked((uint)Marshal.ReadInt32(haptic, 0x3C)), // left/right
            _ => 0,
        };
    }

    SdlPadIdentity ISdlPadApi.Identify(nint pad, uint id)
    {
        uint properties = _properties(pad);
        ushort vendor = _vendor(pad), product = _product(pad);
        string? path = Marshal.PtrToStringUTF8(_path(pad));
        int link = _link(pad);
        bool bluetoothPath = link == 2 && path != null && path.StartsWith(
            $@"\\?\HID#{{00001124-0000-1000-8000-00805f9b34fb}}_VID&02{vendor:X4}_PID&{product:X4}#", StringComparison.OrdinalIgnoreCase);
        return new SdlPadIdentity(_type(pad), _realType(pad), vendor, product, link == 1,
            _virtual(id), _steam(pad) != 0, properties != 0 && _boolean(properties, "SDL.joystick.cap.rumble", false),
            IsHardwarePath(path, vendor, product) || bluetoothPath, path, link == 2);
    }

    internal static bool IsHardwarePath(string? path, ushort vendor, ushort product) =>
        path != null && path.StartsWith($@"\\?\HID#VID_{vendor:X4}&PID_{product:X4}", StringComparison.OrdinalIgnoreCase);

    internal static nint ForegroundGameWindow(nint sdlWindow)
    {
        nint window = GetForegroundWindow();
        if (window == 0)
            return 0;
        GetWindowThreadProcessId(window, out uint process);
        return process == (uint)Environment.ProcessId && IsGameWindow(window, sdlWindow) ? window : 0;
    }

    internal static bool IsForeground(nint hwnd) => hwnd != 0 && GetForegroundWindow() == hwnd;

    internal static nint FindGameWindowOnCurrentThread(nint sdlWindow)
    {
        if (sdlWindow == 0)
            return 0;
        nint found = 0;
        EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            if (!IsGameWindow(window, sdlWindow))
                return 1;
            found = window;
            return 0;
        }, 0);
        return found;
    }

    private static bool IsGameWindow(nint window, nint sdlWindow)
    {
        // Pinned SDL3 Win32 window data begins with SDL_Window*. ReadProcessMemory safely handles a
        // window destroyed between GetProp and the read. Resolve every poll, including HWND replacement.
        nint data = GetPropW(window, "SDL_WindowData");
        return data != 0 && ReadProcessMemory(GetCurrentProcess(), data, out nint owner, (nuint)IntPtr.Size, 0) &&
            owner == sdlWindow;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int WindowVisitor(nint window, nint state);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int EnumThreadWindows(uint thread, WindowVisitor callback, nint state);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetPropW(nint window, string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(nint process, nint address, out nint value, nuint size, nint read);
}
