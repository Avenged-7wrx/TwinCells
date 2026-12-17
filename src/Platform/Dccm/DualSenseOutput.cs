// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TwinCells.Platform.Haptics;

namespace TwinCells.Platform;

// SDL3 fields read once per acquired instance. An unidentifiable or virtual pad cannot own output.
internal readonly record struct SdlPadIdentity(int Type, int RealType, ushort Vendor, ushort Product,
    bool Wired, bool Virtual, bool SteamInput, bool Rumble, bool HardwarePath, string? Path, bool Bluetooth)
{
    internal SdlPadIdentity(int Type, int RealType, ushort Vendor, ushort Product, bool Wired, bool Virtual,
        bool SteamInput, bool Rumble, bool HardwarePath, string? Path = null)
        : this(Type, RealType, Vendor, Product, Wired, Virtual, SteamInput, Rumble, HardwarePath, Path, false) { }

    internal PadFeedback Features(bool vibration, bool xbox)
    {
        if (Virtual || SteamInput || !HardwarePath)
            return PadFeedback.None;
        var motor = vibration && Rumble ? PadFeedback.Motors : PadFeedback.None;
        if (Type == 6 && RealType == 6 && Vendor == 0x054C && Product == 0x0CE6 && Wired)
            return PadFeedback.Triggers | motor;
        if (xbox && Type == RealType && RealType is 2 or 3 && Vendor == 0x045E)
            return motor;
        return PadFeedback.None;
    }
}

internal interface ISdlPadApi
{
    bool SteamOwnsPlayStation => false;
    string Instance { get; }
    string Error { get; }
    nint Find(uint id);
    nint Open(uint id);
    void Close(nint pad);
    bool Connected(nint pad);
    SdlPadIdentity Identify(nint pad, uint id);
    bool HasStockHaptic(nint pad);
    nint OpenStock(nint pad);
    void CloseStock(nint haptic);
    uint StockDuration(nint haptic);
    bool PlayStock(nint haptic, double strength, uint duration);
    nint OpenTriggers(nint pad);
    void CloseTriggers(nint hid);
    int Send(nint hid, byte[] packet);
    bool Rumble(nint pad, MotorPulse pulse);
}

internal enum StockRoute { Pending, NativeHaptic, GamepadOnly }

internal static class DualSensePacket
{
    internal const int Size = 47;

    internal static void Encode(Span<byte> packet, TriggerSides sides, TriggerSides stiff, int strength)
    {
        packet.Clear();
        packet[0] = (byte)sides;
        if ((sides & TriggerSides.Right) != 0)
            EncodeSide(packet.Slice(10, 11), (stiff & TriggerSides.Right) != 0, strength);
        if ((sides & TriggerSides.Left) != 0)
            EncodeSide(packet.Slice(21, 11), (stiff & TriggerSides.Left) != 0, strength);
    }

    private static void EncodeSide(Span<byte> block, bool stiff, int strength)
    {
        block[0] = stiff ? (byte)0x21 : (byte)0x05;
        if (stiff)
        {
            // All ten zones, with the same three-bit resistance in each zone.
            BinaryPrimitives.WriteUInt16LittleEndian(block[1..], 0x03FF);
            BinaryPrimitives.WriteUInt32LittleEndian(block[3..], (uint)(Math.Clamp(strength, 1, 8) - 1) * 0x09249249u);
        }
    }
}

// Owned by the worker. The game retains its own SDL reference.
internal sealed class SdlPadSession(ISdlPadApi sdl, int strength, bool vibration, bool xbox, Action<string> log,
    Func<long>? clock = null, Func<long>? stockTicket = null)
{
    internal const string Accepted = "rc=1", Rejected = "rc=0";
    internal const string NativeAccepted = "native-accepted", NativeRefused = "native-refused";
    private const uint FullStrengthMaxMs = 100;
    // Leave headroom even after HIDAPI quantizes the 16-bit channels.
    private const ushort SustainedMotorMax = 60000;
    private readonly byte[] _packet = new byte[DualSensePacket.Size];
    private readonly HashSet<uint> _blocked = new();
    private readonly HashSet<uint> _steamPads = new(), _sonyPads = new();
    private readonly HashSet<uint> _reported = new();
    private readonly HashSet<(uint Id, string Call, int Rc)> _results = new();
    private nint _pad, _haptic, _triggerHid;
    private uint _id, _stockId;
    private TriggerSides _stiff;
    private bool _triggersNeedReset, _neutralPending, _releasing;
    private long _retryTriggerAt;
    private int _triggerDelay;
    private bool _sony, _motorsOnly;
    private long _motorUntil, _restoreMotorAt;
    private MotorPulse _activeMotor;
    // What a contact may do with the running custom motor. VibrationPolicy ranks bow draw and release
    // below combat, so a contact replaces them at once. A stock mirror or life pulse keeps its deadline.
    private enum MotorRank : byte { BelowCombat, Combat, Protected }
    private MotorRank _motorRank;
    private double _nativeStockStrength;
    private long _retryMotorAt, _retryStopAt;
    private int _retryDelay;
    private uint _lastMotorId;
    private long _lastMotorTicket;
    private readonly List<(nint Handle, long Until)> _retiredStock = new();

    internal PadFeedback Features { get; private set; }
    internal StockRoute Route { get; private set; }
    internal bool MotorConfirmed { get; private set; }
    internal long LastStartAt { get; private set; }
    internal uint LastStartDuration { get; private set; }
    internal long StockUntil { get; private set; }
    internal uint Id => _id;
    internal bool NeedsReset => _triggersNeedReset || _motorUntil != 0;
    internal bool Releasing => _releasing;
    internal bool MotionCapable { get; private set; }
    internal string? UsbPath { get; private set; }
    internal bool MotorStopped => _motorUntil == 0;
    internal bool MotorIdle => Now >= _motorUntil && Now >= StockUntil;
    internal bool MovementAvailable => Now >= Math.Max(StockUntil, Math.Max(_retryMotorAt, _retryStopAt));
    internal bool MovementOwnsMotor;
    internal void StopMovementMotor() { if (MovementOwnsMotor) StopOwnedMotor(); }
    internal bool IsBlocked(uint id) => _blocked.Contains(id);
    private long Now => clock?.Invoke() ?? Environment.TickCount64;

    internal void ForgetRemoved(uint[] ids)
    {
        _blocked.RemoveWhere(id => !Array.Exists(ids, candidate => candidate == id));
        _reported.RemoveWhere(id => !Array.Exists(ids, candidate => candidate == id));
        _steamPads.RemoveWhere(id => Array.IndexOf(ids, id) < 0);
        _sonyPads.RemoveWhere(id => Array.IndexOf(ids, id) < 0);
        _results.RemoveWhere(key => Array.IndexOf(ids, key.Id) < 0);
    }

    private void Result(uint id, string call, int result, bool ok)
    {
        if (!_results.Add((id, call, result)))
            return;
        log($"id={id} {call} rc={result}" + (ok ? "" : $" failed error={sdl.Error}"));
    }

    // Find only an already open game handle. Own a reference before reading it.
    private nint OpenGamePad(uint id)
    {
        if (id == 0)
            return 0;
        nint existing = sdl.Find(id);
        if (existing == 0)
        {
            Result(id, "SDL_GetGamepadFromID", 0, false);
            return 0;
        }
        nint opened = sdl.Open(id);
        if (opened == existing && sdl.Connected(opened))
            return opened;
        Result(id, "SDL_OpenGamepad shared/connected", 0, false);
        if (opened != 0)
            sdl.Close(opened);
        return 0;
    }

    private nint OpenEligible(uint id, out PadFeedback features, out SdlPadIdentity identity)
    {
        identity = default;
        features = PadFeedback.None;
        if (IsBlocked(id))
            return 0;
        nint opened = OpenGamePad(id);
        if (opened == 0)
            return 0;
        try
        {
            identity = sdl.Identify(opened, id);
            // A positively identified Xbox endpoint cannot be the selected Sony's Steam peer.
            if (identity.SteamInput && !(identity.RealType is 2 or 3 && identity.Type is 2 or 3 && identity.Vendor == 0x045E))
                _steamPads.Add(id);
            if (identity.Vendor == 0x054C && !identity.SteamInput)
                _sonyPads.Add(id);
            bool steamSession = _sonyPads.Contains(id) && (_steamPads.Count != 0 || sdl.SteamOwnsPlayStation);
            var detected = steamSession ? PadFeedback.None : identity.Features(vibration, xbox);
            if (!steamSession && vibration && identity is { Bluetooth: true, Wired: false, SteamInput: false, Virtual: false,
                Type: 6, RealType: 6, Vendor: 0x054c, Product: 0x0ce6, HardwarePath: true, Rumble: true })
                detected = PadFeedback.Motors;
            if (_reported.Add(id))
                log($"SDL id={id} type={identity.Type}/{identity.RealType} usb={identity.Wired} " +
                    $"steamInput={identity.SteamInput} steamPlayStation={steamSession} vid={identity.Vendor:X4} pid={identity.Product:X4} feedback={detected} " +
                    $"instance={sdl.Instance} gamepad=0x{opened:X} shared=True path={identity.Path}");
            if (detected == PadFeedback.None && !steamSession)
                _blocked.Add(id);
            features = detected;
            return detected == PadFeedback.None ? 0 : opened;
        }
        finally
        {
            if (features == PadFeedback.None)
                sdl.Close(opened);
        }
    }

    internal PadFeedback Probe(uint id)
    {
        if (id == _id && _pad != 0)
        {
            CheckConnection();
            if (SteamTookPad())
                Release();
            // Detection describes the physical device even during a transient HID open failure.
            return _sony && !_releasing && _pad != 0 ? Features | PadFeedback.Triggers : Features;
        }
        nint pad = OpenEligible(id, out var features, out _);
        if (pad != 0)
            sdl.Close(pad);
        return features;
    }

    internal void KeepSteamStock(Dictionary<uint, PadFeedback> eligible)
    {
        if (_steamPads.Count == 0)
            return;
        // SDL can expose the physical Sony before it lists Steam's endpoint. Finish the whole scan before arming.
        foreach (uint sony in _sonyPads)
            if (eligible.Remove(sony))
            {
                Result(sony, "SteamInputPeer", 1, true);
                if (_id == sony)
                    Release();
            }
    }

    internal void Acquire(uint id, bool motorsOnly = false)
    {
        if (_pad != 0)
            return;
        _pad = OpenEligible(id, out var features, out var identity);
        if (_pad == 0)
            return;
        _id = id;
        _motorsOnly = motorsOnly;
        Features = motorsOnly ? features & PadFeedback.Motors : features;
        _sony = (features & PadFeedback.Triggers) != 0;
        MotionCapable = !motorsOnly && identity is { Vendor: 0x054c, Product: 0x0ce6 } && (Features & PadFeedback.Motors) != 0;
        UsbPath = MotionCapable && identity.Wired ? identity.Path : null;
        if (_sony && !motorsOnly)
        {
            _neutralPending = true;
            ApplyTriggers(TriggerSides.None);
        }
    }

    internal void CheckConnection()
    {
        if (_pad != 0 && !sdl.Connected(_pad))
        {
            _blocked.Add(_id);
            Release(false);
        }
    }

    // The stock hook is already in place when this command arrives. The last native haptic length
    // bounds the time left on the cue that could have started just before attachment.
    internal StockRoute ClaimStock(uint id)
    {
        if (_stockId != id)
        {
            ReleaseStock(false);
            _stockId = id;
        }
        if (id == 0 || Route != StockRoute.Pending)
            return Route;
        nint pad = OpenGamePad(id);
        if (pad == 0)
            return StockRoute.Pending;
        try
        {
            // HIDAPI PS5 has gamepad motors even when the legacy joystick haptic does not exist.
            if (sdl.HasStockHaptic(pad))
            {
                _haptic = sdl.OpenStock(pad);
                Result(id, "SDL_OpenHapticFromJoystick", _haptic == 0 ? 0 : 1, _haptic != 0);
                if (_haptic == 0)
                    return StockRoute.Pending;
                StockUntil = Math.Max(StockUntil, Now + sdl.StockDuration(_haptic));
                Route = StockRoute.NativeHaptic;
            }
            else
                Route = StockRoute.GamepadOnly;
            log($"id={id} stock=native-original route={Route} motors=SDL_RumbleGamepad");
            return Route;
        }
        finally
        {
            sdl.Close(pad);
        }
    }

    private bool SteamTookPad() => _pad != 0 && (_sony || MotionCapable) && (_steamPads.Count != 0 || sdl.SteamOwnsPlayStation);

    internal string ObserveNativeStock(uint id, long until, MotorPulse? mirror = null, long ticket = 0, double strength = 0,
        Func<string?>? validate = null)
    {
        if (id != _stockId)
            return "other-pad-selected";
        if (Route == StockRoute.GamepadOnly)
        {
            long remaining = until - Now;
            if (mirror is not { IsSilent: false } cue)
                return "original";
            if (_id != id || (Features & PadFeedback.Motors) == 0)
                return "other-pad-selected";
            if (remaining <= 0)
                return "expired";
            string result = StartMotor(cue, "SDL_RumbleGamepad stock", validate, until, stock: true);
            if (result == Accepted)
                StockUntil = until;
            return result;
        }
        else
        {
            // A custom SDL call already inside the driver can return after the game played stock.
            // Restore only the remaining cue, on the same haptic, after that write completes.
            long remaining = until - Now;
            if (_haptic != 0 && ticket != 0 && id == _lastMotorId && ticket == _lastMotorTicket && remaining > 0)
            {
                bool ok = ReplayStock(strength, (uint)remaining);
                Result(id, "SDL_PlayHapticRumble arbitration", ok ? 1 : 0, ok);
            }
            // The original has replaced custom output. A late stop would interrupt native stock.
            _motorUntil = _retryStopAt = 0;
            _nativeStockStrength = strength;
        }
        // The native original updates one SDL effect, including when its new duration is shorter.
        StockUntil = until;
        return "original";
    }

    internal void ReleaseStock(bool exiting)
    {
        if (_haptic != 0)
        {
            if (!exiting && Now < StockUntil)
                _retiredStock.Add((_haptic, StockUntil));
            else
                sdl.CloseStock(_haptic);
        }
        _haptic = 0;
        _stockId = 0;
        Route = StockRoute.Pending;
        StockUntil = 0;
        _nativeStockStrength = 0;
        CollectStock(exiting);
    }

    internal bool CollectStock(bool exiting = false)
    {
        for (int i = _retiredStock.Count - 1; i >= 0; i--)
        {
            var cue = _retiredStock[i];
            if (!exiting && Now < cue.Until)
                continue;
            _retiredStock.RemoveAt(i);
            sdl.CloseStock(cue.Handle);
        }
        return _retiredStock.Count != 0;
    }

    internal void ApplyTriggers(TriggerSides stiff)
    {
        // A trigger report can change the PS5 rumble selector. Send the latest
        // change at the end of a contact; teardown still forces neutral after stopping the motor.
        if (!_sony || _motorsOnly || _pad == 0 || _releasing || Now < _retryTriggerAt ||
            (_motorRank == MotorRank.Combat && Now < _motorUntil))
            return;
        if (_triggerHid == 0)
        {
            _triggerHid = sdl.OpenTriggers(_pad);
            Result(_id, "SDL_hid_open_path triggers", _triggerHid == 0 ? 0 : 1, _triggerHid != 0);
            if (_triggerHid == 0)
            {
                Features &= ~PadFeedback.Triggers;
                DelayTriggerRetry();
                return;
            }
        }
        if (_neutralPending && !NeutralTriggers())
        {
            DelayTriggerRetry();
            return;
        }
        Features |= PadFeedback.Triggers;
        if (stiff != _stiff)
        {
            _triggersNeedReset = true;
            if (!SetTriggers(stiff ^ _stiff, stiff))
            {
                // A rejected report may have reached the pad. Establish neutral before retrying
                // the latest desired state; motor delivery and trigger sampling stay independent.
                _neutralPending = true;
                NeutralTriggers();
                DelayTriggerRetry();
                return;
            }
            _stiff = stiff;
            _triggersNeedReset = stiff != TriggerSides.None;
        }
        _retryTriggerAt = _triggerDelay = 0;
    }

    private bool NeutralTriggers()
    {
        if (!SetTriggers(TriggerSides.Both, TriggerSides.None))
            return false;
        _neutralPending = _triggersNeedReset = false;
        _stiff = TriggerSides.None;
        return true;
    }

    private void DelayTriggerRetry()
    {
        _triggerDelay = NextRetryDelay(_triggerDelay);
        _retryTriggerAt = Now + _triggerDelay;
    }

    private static int NextRetryDelay(int delay) => delay == 0 ? 100 : Math.Min(1000, delay * 2);

    // The existing hardware write already covers the overlap. Switch profiles at its deadline.
    internal long ContactTailStart(long deadline)
    {
        long boundary = Route == StockRoute.NativeHaptic && Now < StockUntil ? StockUntil :
            _motorRank == MotorRank.Protected ? _motorUntil : 0;
        return Now < boundary && boundary < deadline ? boundary : 0;
    }

    internal void Apply(TriggerSides stiff, MotorPulse? motor, bool stopMotor, long? postedAt = null)
    {
        ApplyTriggers(stiff);
        ApplyMotor(motor, stopMotor, postedAt);
    }

    internal string ApplyMotor(MotorPulse? motor, bool stopMotor, long? postedAt = null, Func<string?>? validate = null,
        bool combat = false, bool yieldsToCombat = false)
    {
        if ((Features & PadFeedback.Motors) == 0)
            return "unavailable";
        long now = Now, posted = postedAt ?? now;
        if (_stockId != _id || Route == StockRoute.Pending || (!combat && (posted < StockUntil || now < StockUntil)))
            return "stock";
        if ((stopMotor || motor is { IsSilent: true }) && !StopOwnedMotor())
            return Rejected;
        if (motor is not { IsSilent: false } pulse || now - posted >= pulse.DurationMs)
            return "expired";
        // An overlapping contact starts the same native haptic again, with the original's
        // level and remaining duration. Ordinary bow/trigger updates still yield to stock.
        if (combat && Route == StockRoute.NativeHaptic && now < StockUntil)
            return StartMotor(pulse, "SDL_PlayHapticRumble combat", validate, posted + pulse.DurationMs, combat, StockUntil);
        return StartMotor(pulse, "SDL_RumbleGamepad custom", validate, posted + pulse.DurationMs, combat,
            yieldsToCombat: yieldsToCombat);
    }

    internal bool ApplyMovement(MotorPulse motion, Func<string?> validate)
    {
        if ((Features & PadFeedback.Motors) == 0 || Route == StockRoute.Pending ||
            !MovementAvailable || SteamTookPad() ||
            motion.IsSilent || validate() != null) return false;
        long now = Now;
        if (_motorUntil > now && !MovementOwnsMotor)
        {
            // One SDL state per pad. Preserve the underlying combat/bow/life envelope and its stop.
            // Reissue that envelope if the foot accent ends first. It never writes zero into a hit.
            static ushort Accent(ushort level, ushort step) =>
                (ushort)(level + (ushort.MaxValue - level) * (long)step / ushort.MaxValue);
            uint remaining = (uint)(_motorUntil - now);
            uint width = Math.Min(remaining, motion.DurationMs);
            // Even a stalled worker cannot cut the original hardware deadline short.
            var accent = new MotorPulse(Accent(_activeMotor.Low, motion.Low), Accent(_activeMotor.High, motion.High), remaining);
            if (!WriteMotor(LimitSustained(accent))) return false;
            if (now + width < _motorUntil) _restoreMotorAt = now + width;
            return true;
        }
        bool ok = StartMotor(motion, "SDL_RumbleGamepad movement", validate, now + motion.DurationMs,
            yieldsToCombat: true, movement: true) == Accepted;
        if (ok) MovementOwnsMotor = true;
        return ok;
    }

    private string StartMotor(MotorPulse pulse, string call, Func<string?>? validate, long deadline,
        bool combat = false, long nativeUntil = 0, bool yieldsToCombat = false, bool movement = false, bool stock = false)
    {
        if (SteamTookPad())
            return "steam-input";
        if (Now < Math.Max(_retryMotorAt, _retryStopAt))
            return "back-off";
        // SDL replaces a running gamepad effect in place. A contact must not insert a
        // zero into a boss or life pulse. Explicit stock replacements retain their stop semantics.
        // A draw sample refreshes the same SDL effect. A zero before every sample changes the
        // emulation selector twice and can interrupt a contact that arrived on the other producer.
        if (!combat && !movement && yieldsToCombat && _motorRank == MotorRank.Combat && Now < _motorUntil)
            return "combat-active";
        bool refreshingStock = Now < StockUntil && _activeMotor.Low == pulse.Low && _activeMotor.High == pulse.High;
        if (stock && !refreshingStock && !StopOwnedMotor())
            return Rejected;
        if (validate?.Invoke() is string blocked)
            return blocked;
        long start = Now;
        if (deadline <= start)
            return "expired";
        long remaining = nativeUntil - start;
        bool native = nativeUntil != 0 && remaining > 0;
        bool ok;
        if (native)
        {
            double magnitude = _nativeStockStrength > 0 ? _nativeStockStrength : (double)Math.Max(pulse.Low, pulse.High) / ushort.MaxValue;
            ok = ReplayStock(magnitude, (uint)remaining);
            RememberMotorWrite(ok);
        }
        else
        {
            if (nativeUntil != 0) call = "SDL_RumbleGamepad custom";
            // A longer contact survives a shorter one. A bow sample never holds the motor against a contact.
            bool keepActive = combat && _motorUntil > start && (_motorRank == MotorRank.Protected ||
                (_motorRank == MotorRank.Combat && _motorUntil > deadline));
            if (keepActive)
            {
                pulse = _activeMotor;
                deadline = _motorUntil;
            }
            pulse = pulse with { DurationMs = (uint)Math.Min(pulse.DurationMs, deadline - start) };
            pulse = LimitSustained(pulse);
            ok = WriteMotor(pulse);
            if (ok && !keepActive)
                _motorRank = combat ? MotorRank.Combat : yieldsToCombat ? MotorRank.BelowCombat : MotorRank.Protected;
        }
        // Back-off is event driven. A failed start cannot retire either capability or cancel a stop.
        if (ok)
        {
            LastStartAt = start;
            LastStartDuration = native ? (uint)remaining : pulse.DurationMs;
            if (!native)
            {
                _activeMotor = pulse;
                _motorUntil = start + pulse.DurationMs;
            }
            _retryDelay = 0;
            _retryMotorAt = _retryStopAt = 0;
            MotorConfirmed = true;
        }
        else
        {
            // A refused shorter stock replacement must not leave the old, longer mirror running.
            // A successful in-place refresh never needs this stop.
            if (stock && refreshingStock && deadline < StockUntil) StopOwnedMotor();
            MotorConfirmed = false;
            _retryDelay = NextRetryDelay(_retryDelay);
            _retryMotorAt = Now + _retryDelay;
        }
        Result(_id, call, ok ? 1 : 0, ok);
        return ok ? Accepted : Rejected;
    }

    private static MotorPulse LimitSustained(MotorPulse pulse) => pulse.DurationMs <= FullStrengthMaxMs ? pulse :
        pulse with { Low = Math.Min(pulse.Low, SustainedMotorMax), High = Math.Min(pulse.High, SustainedMotorMax) };

    private bool ReplayStock(double strength, uint duration)
    {
        if (duration > FullStrengthMaxMs)
            strength = Math.Min(strength, (double)SustainedMotorMax / ushort.MaxValue);
        return sdl.PlayStock(_haptic, strength, duration);
    }

    private bool WriteMotor(MotorPulse pulse)
    {
        bool ok = sdl.Rumble(_pad, pulse);
        RememberMotorWrite(ok);
        return ok;
    }

    private void RememberMotorWrite(bool accepted = true)
    {
        if (accepted)
        {
            MovementOwnsMotor = false;
            _restoreMotorAt = 0;
        }
        _lastMotorId = _id;
        _lastMotorTicket = stockTicket?.Invoke() ?? 0;
    }

    internal bool Release(bool reset = true)
    {
        if (_pad == 0)
            return true;
        _releasing = true;
        Features = PadFeedback.None;
        MotorConfirmed = false;
        if (reset && NeedsReset && sdl.Connected(_pad))
        {
            bool motor = StopOwnedMotor();
            if (_triggersNeedReset && SetTriggers(TriggerSides.Both, TriggerSides.None))
                _triggersNeedReset = false;
            if (!motor || _triggersNeedReset)
            {
                // Keep the handle and the reset obligation. A rejected reset or a
                // change of selection cannot prove that the wired triggers are free.
                return false;
            }
        }
        nint released = _pad;
        nint hid = _triggerHid;
        _pad = 0;
        _triggerHid = 0;
        _id = 0;
        _stiff = TriggerSides.None;
        _triggersNeedReset = _neutralPending = _releasing = _sony = false;
        _retryTriggerAt = _triggerDelay = 0;
        _motorUntil = _retryStopAt = _retryMotorAt = 0;
        _retryDelay = 0;
        try
        {
            if (hid != 0)
                sdl.CloseTriggers(hid);
        }
        finally { sdl.Close(released); }
        return true;
    }

    private bool SetTriggers(TriggerSides changed, TriggerSides stiff)
    {
        DualSensePacket.Encode(_packet, changed, stiff, strength);
        // SDL's own RumbleStart packet sets SELECT (0x02) without either motor-amplitude validity bit.
        // A bow/stock/movement trigger change can keep that selection without commanding zero motors.
        if (_motorUntil > Now || StockUntil > Now) _packet[0] |= 0x02;
        int written = sdl.Send(_triggerHid, _packet);
        bool ok = written == DualSensePacket.Size + 1;
        Result(_id, (changed & stiff) == 0 ? "SDL_hid_write neutral" : "SDL_hid_write resistance", written, ok);
        return ok;
    }

    internal int MotorWait(int wait) => _motorUntil == 0 ? wait : MotorWait(wait, Now);

    internal int MotorWait(int wait, long now)
    {
        if (_motorUntil == 0)
            return wait;
        if (_restoreMotorAt != 0 && now < _motorUntil)
        {
            if (now < _restoreMotorAt)
            {
                int delay = (int)(_restoreMotorAt - now);
                return wait == Timeout.Infinite ? delay : Math.Min(wait, delay);
            }
            if (!WriteMotor(_activeMotor with { DurationMs = (uint)(_motorUntil - now) }))
                _restoreMotorAt = now + 8;
            if (_restoreMotorAt != 0) return wait == Timeout.Infinite ? 8 : Math.Min(wait, 8);
        }
        long due = Math.Max(_motorUntil, _retryStopAt);
        if (now >= due)
        {
            if (StopOwnedMotor())
                return wait;
            due = _retryStopAt;
        }
        int remaining = (int)Math.Clamp(due - now, 1, int.MaxValue);
        return wait == Timeout.Infinite ? remaining : Math.Min(wait, remaining);
    }

    private bool StopOwnedMotor()
    {
        if (_motorUntil == 0)
            return true;
        bool ok = WriteMotor(default);
        Result(_id, "SDL_RumbleGamepad stop", ok ? 1 : 0, ok);
        if (!ok)
        {
            _retryStopAt = Now + 33;
            return false;
        }
        _motorUntil = _retryStopAt = 0;
        if (Route == StockRoute.GamepadOnly && _stockId == _id)
            StockUntil = Math.Min(StockUntil, Now);
        return true;
    }
}

// One game-thread producer and one SDL consumer. Exit uses real elapsed time even if game time stops.
internal sealed class DualSenseOutput : IDisposable
{
    private const int DevicePollMs = 250;
    private const int ActivePollMs = 33;
    private const int ExitBudgetMs = 600;
    private const int HistorySize = 64, HistoryIntervalMs = 2000;
    private const int BurstCapacity = 8192;
    private static readonly long BurstSpinTicks = Math.Max(1L, Stopwatch.Frequency * 64 / 1_000_000);
    // The address stays fixed while Windows waits. Posting an event never takes a managed monitor.
    private readonly int[] _wakeState = GC.AllocateArray<int>(1, pinned: true);
    private readonly AutoResetEvent? _fallbackWake = OperatingSystem.IsWindowsVersionAtLeast(6, 2) ? null : new(false);
    private bool _spinForNextCommand; // Worker-owned, set only after draining actual work.
    private readonly Action<bool>? _enableFrame;
    private readonly Func<long> _clock;
    private readonly Func<nint, nint> _foreground;
    private readonly Thread _worker;
    private readonly Action<string> _log;
    private readonly MotionSettings _motionSettings;
    private readonly Func<string, IMotionSink?>? _openAudio;
    private readonly Func<nint, bool>? _foregroundHwnd;
    private volatile MotionSession? _motion;
    private volatile bool _movementEnabled;
    internal volatile bool SceneOnly;
    internal bool WarningHooks => _motionSettings.Warnings && _motionSettings.Mode != HapticMode.Motors && _openAudio != null;
    internal bool CoopEnabled => _motionSettings.Coop;
    internal bool WorldEnabled => _motionSettings.World;
    private bool Admitted(CatalogueCue action) => !SceneOnly ||
        action is CatalogueCue.Invest or CatalogueCue.Forge or CatalogueCue.Splat or CatalogueCue.Alive;
    private nint _movementWindow;
    private long _motionMotorUntil, _previewUntil;
    private readonly Dictionary<(uint Id, string Source, string Outcome, string Reason), (long Count, long Reported, long At, long Last)> _cues = new();
    private readonly CueEvent[] _history = new CueEvent[HistorySize];
    private List<(long First, long Last, CueEvent Cue)>? _olderMisses;
    private long _sequence, _flushed, _nextHistory;
    private bool _missPending;
    private volatile Dictionary<uint, PadFeedback> _eligible = new();
    private volatile Watch _watch = new([], 0);
    private volatile Watch? _motionWatch;
    private volatile Selection _selection = new(0, 0);
    private volatile Selection? _appliedSelection;
    private volatile Selection? _motorConfirmed;
    private StockClaim? _stockClaim;
    private long _status, _stockUntil, _stockPosted, _stockApplied, _resetPosted, _resetApplied;
    private long _effectPosted, _effectCleared, _optionOffEffect;
    private int _closing, _stopped, _exitReported, _focusLoss;
    private long _exitDeadline;
    private CommandBuffer _read, _write;
    private CommandBuffer? _reserve;

    private sealed record Watch(uint[] Ids, uint Selected);
    private sealed record Selection(uint Id, nint Window, bool Preview = false);
    private sealed class StockClaim(uint id)
    {
        internal readonly uint Id = id;
        internal volatile StockRoute Route;
    }
    private enum Operation { Select, Claim, NativeStock, Publish, Reset, Resume, Cue, World, Combat }
    private readonly record struct Command(Operation Kind, Selection? Selection = null, uint Id = 0,
        long Ticket = 0, long Stamp = 0, long Status = 0, double Strength = 0,
        TriggerChange Triggers = default, MotorPulse? Motor = null, bool Stop = false, StockClaim? Claim = null, long Effect = 0,
        string Source = "hit", string? Reason = null, nint FocusWindow = 0, uint Duration = 0, int FocusLoss = 0,
        bool YieldsToCombat = false);
    private readonly record struct CueEvent(long Ms, uint Id, string Source, string Outcome, string Reason, uint Duration,
        long Started, uint Issued);
    // Both cursors wrap as unsigned integers. Capacities are powers of two.
    private sealed class CommandBuffer(int capacity)
    {
        internal readonly Command[] Items = new Command[capacity];
        internal uint Read, Written;
        internal CommandBuffer? Next;
    }

    internal DualSenseOutput(int strength, bool vibration, bool xbox, Action<string> log, Action<bool> enableFrame)
        : this(strength, vibration, xbox, log, enableFrame, MotionSettings.Read(100)) { }

    internal DualSenseOutput(int strength, bool vibration, bool xbox, Action<string> log, Action<bool> enableFrame, MotionSettings settings)
        : this(strength, vibration, xbox, log, DualSenseSdl.ForegroundGameWindow, DualSenseSdl.Load, enableFrame,
            clock: null, settings: settings, openAudio: MotionWasapi.Open, foregroundHwnd: DualSenseSdl.IsForeground) { }

    internal DualSenseOutput(int strength, bool vibration, bool xbox, Action<string> log,
        Func<nint, nint> foreground, Func<ISdlPadApi?> load, Action<bool>? enableFrame = null, Func<long>? clock = null)
        : this(strength, vibration, xbox, log, foreground, load, enableFrame, clock, null, null) { }

    internal DualSenseOutput(int strength, bool vibration, bool xbox, Action<string> log,
        Func<nint, nint> foreground, Func<ISdlPadApi?> load, Action<bool>? enableFrame, Func<long>? clock,
        MotionSettings? settings, Func<string, IMotionSink?>? openAudio, Func<nint, bool>? foregroundHwnd = null)
    {
        _read = _write = new(128);
        _appliedSelection = _selection;
        _enableFrame = enableFrame;
        _clock = clock ?? (static () => Environment.TickCount64);
        _foreground = foreground;
        _motionSettings = settings ?? MotionSettings.Read(100);
        _openAudio = openAudio;
        _foregroundHwnd = foregroundHwnd;
        _log = log;
        _worker = new Thread(() => Run(strength, vibration, xbox, log, load, foreground))
        {
            IsBackground = true,
            Name = "Twin Cells pad feedback",
        };
        _worker.Start();
    }

    internal long Status => ReferenceEquals(_appliedSelection, _selection) ? Volatile.Read(ref _status) : 0;
    internal static PadFeedback FeaturesOf(long status) => (PadFeedback)(status & 0xFF);
    internal long Now => _clock();
    internal bool Stopped => Volatile.Read(ref _stopped) != 0;
    internal bool SelectionAcknowledged => Stopped || ReferenceEquals(_appliedSelection, _selection);
    internal bool MayHaveEffects => Volatile.Read(ref _effectPosted) > Volatile.Read(ref _effectCleared) || _clock() < Volatile.Read(ref _motionMotorUntil);
    internal void EnableMovement(bool enabled)
    {
        enabled &= _motionSettings.Percent > 0;
        if (_movementEnabled == enabled) return;
        _movementEnabled = enabled;
        if (!enabled) _motion?.Reset();
    }

    internal void ResetMovement() => _motion?.Reset();

    private ClipCoverageLog? _coverage;
    internal void ReportClipCoverage(int level, int captured, int fallback, int silent)
    {
        Volatile.Read(ref _coverage)?.Post(level, captured, fallback, silent);
    }

    // Independent of SDL: even a blocked driver cannot delay level receipts. Only level
    // boundaries touch the mailbox. The game thread fills a preallocated slot and signals.
    internal sealed class ClipCoverageLog : IDisposable
    {
        private readonly (int Level, int Captured, int Fallback, int Silent)[] _rows = new (int, int, int, int)[64];
        private readonly object _writer = new();
        private readonly AutoResetEvent _ready = new(false);
        private readonly RegisteredWaitHandle _wait;
        private readonly Action<string> _log;
        private uint _write, _read;
        private bool _closed;

        internal ClipCoverageLog(Action<string> log)
        {
            _log = log;
            _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(_ready,
                static (state, _) => ((ClipCoverageLog)state!).Drain(), this, Timeout.Infinite, false);
        }

        internal void Post(int level, int captured, int fallback, int silent)
        {
            lock (_rows)
            {
                while (!_closed && unchecked(_write - _read) == _rows.Length) Monitor.Wait(_rows);
                if (_closed) return;
                bool wake = _write == _read;
                _rows[_write++ & 63] = (level, captured, fallback, silent);
                if (wake) _ready.Set();
            }
        }

        private void Drain()
        {
            lock (_writer)
            {
                while (true)
                {
                    (int level, int captured, int fallback, int silent) row;
                    lock (_rows)
                    {
                        if (_read == _write) return;
                        row = _rows[_read++ & 63];
                        Monitor.Pulse(_rows);
                    }
                    _log($"clip coverage level={row.level} captured={row.captured} fallback={row.fallback} silent={row.silent}");
                }
            }
        }

        public void Dispose()
        {
            lock (_rows) { _closed = true; Monitor.PulseAll(_rows); }
            _wait.Unregister(null);
            Drain();
            _ready.Dispose();
        }
    }

    internal MotionSession? MovementCandidate => !SceneOnly && _movementEnabled && _motionSettings.Movement && !_selection.Preview ? _motion : null;
    internal MotionSession? Movement() => _motionSettings.Movement && !_selection.Preview ? FeedbackSession() : null;
    internal MotionSession? AudioOwner => _motion is { Route: MotionRoute.Hd } m ? m : null;
    internal MotionSession? DoorCandidate => !SceneOnly && _movementEnabled && _motionSettings.Environment && !_selection.Preview ? _motion : null;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal MotionSession? ActionCandidate(CatalogueCue action) =>
        _movementEnabled && !_selection.Preview && Admitted(action) && _motionSettings.Allows(action) ? _motion : null;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal MotionSession? ActionSession(CatalogueCue action) =>
        Admitted(action) && _motionSettings.Allows(action) && !_selection.Preview ? ActiveSession() : null;
    internal bool EnvironmentSounds => _motionSettings.Environment;
    internal bool SoundHooks => _motionSettings.Mode != HapticMode.Motors && _motionSettings.Sound.Enabled && _openAudio != null;
    internal bool SceneMarkers => _motionSettings.Mode != HapticMode.Motors && _motionSettings.World && _openAudio != null;
    internal bool OwnsAudio(uint id) => _motion is { Route: MotionRoute.Opening or MotionRoute.Hd } m && m.PadId == id;
    internal MotionSession? FeedbackSession() => SceneOnly ? null : ActiveSession();
    private MotionSession? ActiveSession()
    {
        var m = _motion;
        var selection = _selection;
        if ((selection.Preview ? _clock() >= Volatile.Read(ref _previewUntil) : !_movementEnabled) || m == null || m.PadId != selection.Id ||
            !ReferenceEquals(selection, _appliedSelection) || !ReferenceEquals(_watch, _motionWatch)) return null;
        nint hwnd = Volatile.Read(ref _movementWindow);
        if (hwnd != 0 && (_foregroundHwnd?.Invoke(hwnd) ?? _foreground(selection.Window) == hwnd)) return m;
        if (Interlocked.Exchange(ref _movementWindow, 0) != 0) m.Reset();
        return null;
    }
    internal void HdStock(uint id, MotorPulse pulse, bool preview)
    {
        if (preview && _selection is { Preview: true } s && s.Id == id && _motion is { Route: MotionRoute.Hd } m &&
            m.PadId == id && ReferenceEquals(_watch, _motionWatch) && Focused(s.Window))
        {
            // The options widget emits the preview synchronously, sometimes before SDL acknowledges
            // this new selection. Render rechecks the acknowledged selection and its current epoch.
            Volatile.Write(ref _previewUntil, Now + pulse.DurationMs);
            m.Combat(HdCue.Stock, pulse, 0);
        }
        else if (!preview) FeedbackSession()?.Combat(HdCue.Stock, pulse, 0);
    }

    internal int FocusLoss => Volatile.Read(ref _focusLoss);
    internal nint CueWindow(uint id)
    {
        var selection = _selection;
        if (id == 0 || selection.Id != id)
            return 0;
        nint window = _foreground(selection.Window);
        if (window == 0)
            Interlocked.Increment(ref _focusLoss);
        return window;
    }
    internal bool Selected(uint id) => id != 0 && _selection.Id == id;
    internal bool PreviewSelected(uint id) => _selection is { Preview: true } selected && selected.Id == id;
    internal bool Focused(nint window) => window != 0 && _foreground(window) != 0;

    internal PadFeedback Eligibility(uint id) => _eligible.GetValueOrDefault(id);
    internal bool NeedsFrame
    {
        get
        {
            var watch = _watch;
            var eligible = _eligible;
            if (watch.Selected != 0)
                return Array.IndexOf(watch.Ids, watch.Selected) >= 0 && eligible.ContainsKey(watch.Selected);
            foreach (uint id in watch.Ids)
                if (eligible.ContainsKey(id))
                    return true;
            return false;
        }
    }

    internal void WatchPads(uint[] devices, uint gameSelection)
    {
        if (_motion is { } m)
        {
            if (m.PadId != gameSelection || Array.IndexOf(devices, m.PadId) < 0) m.Close();
            else m.Reset();
        }
        if (_selection.Id != 0 && (_selection.Id != gameSelection || Array.IndexOf(devices, _selection.Id) < 0))
            Select(0, 0);
        _watch = new(devices, gameSelection);
        Signal();
    }

    internal void GameSelection(uint id)
    {
        if (_selection.Id != 0 && _selection.Id != id)
            Select(0, 0);
        _watch = new(_watch.Ids, id);
        Signal();
    }

    internal void Select(uint id, nint window, bool preview = false)
    {
        var prior = _selection;
        if (prior.Id == id && prior.Window == window && prior.Preview == preview)
            return;
        EnableMovement(false);
        Volatile.Write(ref _previewUntil, 0);
        _motion?.Reset();
        var selection = new Selection(id, window, preview);
        _selection = selection;
        Post(new(Operation.Select, selection));
    }

    internal void ClaimStock(uint id)
    {
        _stockClaim = id == 0 ? null : new StockClaim(id);
        Post(new(Operation.Claim, Claim: _stockClaim));
    }

    internal bool StockClaimed => _stockClaim is { Route: not StockRoute.Pending };
    internal bool GamepadOnly(uint id) => _stockClaim is { Route: StockRoute.GamepadOnly } claim && claim.Id == id;
    internal bool MotorConfirmed => ReferenceEquals(_motorConfirmed, _selection);

    // Reserve before calling the native game function. Older custom commands yield even if the worker was stalled.
    internal long BeginNativeStock() => Interlocked.Increment(ref _stockPosted);

    internal void ObserveNativeStock(uint id, uint duration, long ticket, double strength, MotorPulse? mirror = null,
        nint focusWindow = 0, string? reason = null) =>
        PostStock(id, duration, ticket, strength, mirror, focusWindow, reason, FocusLoss);

    internal void PostStock(uint id, uint duration, long ticket, double strength, MotorPulse? mirror,
        nint focusWindow, string? reason, int focusLoss)
    {
        bool starts = mirror is { IsSilent: false };
        long effect = starts ? ++_effectPosted : _effectPosted;
        if (!Post(new(Operation.NativeStock, _selection, Id: id, Ticket: ticket, Stamp: _clock(), Duration: duration,
            Status: Status, Strength: strength, Motor: mirror, Effect: effect, Source: "stock", Reason: reason,
            FocusWindow: focusWindow, FocusLoss: focusLoss)) && starts)
            --_effectPosted;
    }

    internal bool StockRumbling(long now) =>
        Volatile.Read(ref _stockPosted) != Volatile.Read(ref _stockApplied) || now < Volatile.Read(ref _stockUntil);

    internal long RequestReset()
    {
        EnableMovement(false);
        StartExitDeadline();
        var selection = new Selection(0, 0);
        _selection = selection;
        long ticket = ++_resetPosted;
        Post(new(Operation.Reset, selection, Ticket: ticket));
        return ticket;
    }

    internal bool ResetAcknowledged(long ticket) => Volatile.Read(ref _resetApplied) >= ticket || (Stopped && !MayHaveEffects);
    internal bool ExitReady(long ticket)
    {
        if (ResetAcknowledged(ticket))
            return true;
        if (RemainingExitMs > 0)
            return false;
        ReportExitTimeout();
        return true;
    }

    internal void Resume()
    {
        if (Volatile.Read(ref _closing) != 0)
            return;
        Volatile.Write(ref _exitDeadline, 0);
        Volatile.Write(ref _exitReported, 0);
        Post(new(Operation.Resume));
    }

    // yieldsToCombat marks a managed sample that VibrationPolicy ranks below combat (bow draw, release).
    internal void Publish(long status, TriggerChange triggers, MotorPulse? motor, bool stopMotor, string source = "hit", nint focusWindow = 0,
        bool yieldsToCombat = false) =>
        PostOutput(Operation.Publish, status, triggers, motor, stopMotor, source, focusWindow, FocusLoss, yieldsToCombat);

    internal void PublishCombat(long status, MotorPulse pulse, string source, nint focusWindow) =>
        PostCombat(status, pulse, source, focusWindow, FocusLoss);

    internal void PostCombat(long status, MotorPulse pulse, string source, nint focusWindow, int focusLoss, float pan = 0, SoundClip? clip = null) =>
        PostOutput(Operation.Combat, status, default, pulse, false, source, focusWindow, focusLoss, pan: pan, clip: clip);

    // The game disables vibration without a stock call. No start posted before this observation may reach the motors.
    internal void RetireMotorStarts()
    {
        Volatile.Write(ref _previewUntil, 0);
        _motion?.Reset();
        Volatile.Write(ref _optionOffEffect, _effectPosted);
    }

    private void PostOutput(Operation kind, long status, TriggerChange triggers, MotorPulse? motor, bool stopMotor, string source, nint focusWindow,
        int focusLoss, bool yieldsToCombat = false, float pan = 0, SoundClip? clip = null)
    {
        if ((motor.HasValue || stopMotor) && OwnsAudio(_selection.Id))
        {
            if (status == Status && focusLoss == FocusLoss && FeedbackSession() is { Route: MotionRoute.Hd } hd)
            {
                if (stopMotor || motor is { IsSilent: true }) hd.Combat(HdCue.StopDraw, default, 0);
                if (motor is { IsSilent: false } pulse)
                {
                    HdCue cue = source switch
                    {
                        "damage" => HdCue.Damage, "hit" => HdCue.Hit, "draw" => HdCue.Draw,
                        "release" => HdCue.Release, _ => HdCue.Life
                    };
                    hd.Combat(cue, pulse, pan, clip);
                }
            }
            motor = null;
            stopMotor = false;
        }
        if ((triggers.Sides != TriggerSides.None || motor.HasValue || stopMotor) &&
            ((status == Status && FeaturesOf(status) != PadFeedback.None) || (focusWindow != 0 && motor.HasValue)))
        {
            // Reserve a ticket before the worker can start an effect. A clear-only
            // command carries the last ticket and cannot make an idle exit wait.
            bool startsEffect = triggers.Stiff != TriggerSides.None || motor is { IsSilent: false };
            long effect = startsEffect ? ++_effectPosted : _effectPosted;
            if (!Post(new(kind, _selection, Ticket: Volatile.Read(ref _stockPosted), Stamp: _clock(),
                Status: status, Triggers: triggers, Motor: motor, Stop: stopMotor, Effect: effect, Source: source,
                FocusWindow: focusWindow, FocusLoss: focusLoss, YieldsToCombat: yieldsToCombat)) && startsEffect)
                --_effectPosted;
        }
        else if (motor is { IsSilent: false })
            TraceCue(_selection.Id, source, "not-focused");
    }

    internal void TraceCue(uint id, string source, string reason) =>
        Post(new(Operation.Cue, Id: id, Source: source, Reason: reason, Stamp: _clock()));

    internal void TraceWorld(uint id, string state, string inputs) =>
        Post(new(Operation.World, Reason: $"id={id} state={state} {inputs}"));

    private void RecordCue(uint id, string source, string reason, long stamp, uint duration = 0, SdlPadSession? pad = null)
    {
        string outcome = reason is SdlPadSession.Accepted or SdlPadSession.NativeAccepted ? "played" :
            reason == "native-stock" || (source == "stock" && reason is "original" or "damage-event") ? "forwarded" : "dropped";
        var key = (id, source, outcome, reason);
        _cues.TryGetValue(key, out var tally);
        tally.Count++;
        tally.Last = stamp;
        long now = _clock();
        if (tally.Count == 1 || now - tally.At >= 30_000)
        {
            LogCue(key, tally.Count, stamp);
            tally.Reported = tally.Count;
            tally.At = now;
        }
        _cues[key] = tally;
        ref var slot = ref _history[_sequence % HistorySize];
        long displaced = _sequence - HistorySize + 1;
        if (displaced > _flushed && slot.Outcome == "dropped")
            SaveOlderMiss(displaced, slot);
        bool issued = reason == SdlPadSession.Accepted && pad != null;
        slot = new(stamp, id, source, outcome, reason, duration, issued ? pad!.LastStartAt : 0,
            issued ? pad!.LastStartDuration : 0);
        _sequence++;
        _missPending |= outcome == "dropped";
        if (_missPending && now >= _nextHistory)
            FlushHistory(now, false);
    }

    // Keep individual misses that leave the context ring before the next permitted log write.
    // Contiguous identical misses in the same millisecond can share an inclusive sequence range.
    private void SaveOlderMiss(long sequence, CueEvent cue)
    {
        var misses = _olderMisses ??= new();
        if (misses.Count != 0)
        {
            var last = misses[^1];
            if (last.Last + 1 == sequence && last.Cue == cue)
            {
                misses[^1] = (last.First, sequence, cue);
                return;
            }
        }
        misses.Add((sequence, sequence, cue));
    }

    private static void AppendCue(StringBuilder line, long sequence, CueEvent cue)
    {
        line.Append(" | seq=").Append(sequence).Append(" ms=").Append(cue.Ms).Append(" id=").Append(cue.Id)
            .Append(" source=").Append(cue.Source).Append(" outcome=").Append(cue.Outcome)
            .Append(" reason=").Append(cue.Reason).Append(" durationMs=").Append(cue.Duration);
        if (cue.Issued != 0)
            line.Append(" driverAtMs=").Append(cue.Started).Append(" issuedMs=").Append(cue.Issued);
    }

    private void FlushHistory(long now, bool exit)
    {
        if (_flushed == _sequence)
            return;
        long first = Math.Max(_flushed, _sequence - HistorySize);
        var line = new StringBuilder("history flush=").Append(exit ? "exit" : "miss").Append(" overflow=").Append(first - _flushed);
        if (_olderMisses != null)
        {
            foreach (var miss in _olderMisses)
            {
                AppendCue(line, miss.First, miss.Cue);
                if (miss.Last > miss.First) line.Append(" throughSeq=").Append(miss.Last);
            }
            _olderMisses = null;
        }
        for (long i = first; i < _sequence; i++)
            AppendCue(line, i + 1, _history[i % HistorySize]);
        _flushed = _sequence;
        _missPending = false;
        _nextHistory = now + HistoryIntervalMs;
        _log(line.ToString());
    }

    private void LogCue((uint Id, string Source, string Outcome, string Reason) key, long count, long last) =>
        _log($"id={key.Id} cue={key.Source} outcome={key.Outcome} reason={key.Reason} count={count} lastMs={last}");

    private bool Post(Command command)
    {
        if (Volatile.Read(ref _closing) != 0 || Stopped)
            return false;
        var buffer = _write;
        uint end = buffer.Written;
        uint count = unchecked(end - Volatile.Read(ref buffer.Read));
        if (buffer.Items.Length == BurstCapacity && count >= BurstCapacity - 64)
        {
            // Diagnostics may shed load. Reserve the tail for controls, including reset.
            if (command.Kind is Operation.Cue or Operation.World) return false;
            if (count == BurstCapacity)
            {
                // A stuck driver exhausted even the control reserve. Neutralize via the
                // worker's shutdown path instead of silently losing an ordered release.
                Interlocked.Exchange(ref _closing, 1);
                Signal();
                return false;
            }
        }
        if (count == buffer.Items.Length)
        {
            var next = Interlocked.Exchange(ref _reserve, null) ?? new CommandBuffer(BurstCapacity);
            Volatile.Write(ref buffer.Next, next);
            _write = buffer = next;
            end = 0;
        }
        buffer.Items[end & (buffer.Items.Length - 1)] = command;
        Volatile.Write(ref buffer.Written, unchecked(end + 1));
        Signal();
        return true;
    }

    private bool TryRead(out Command command)
    {
        var buffer = _read;
        // Observe the link before the published tail so a racing growth cannot skip old slots.
        var next = Volatile.Read(ref buffer.Next);
        uint count = unchecked(Volatile.Read(ref buffer.Written) - buffer.Read);
        if (count == 0 && next != null)
        {
            _read = buffer = next;
            count = unchecked(Volatile.Read(ref buffer.Written) - buffer.Read);
        }
        if (count == 0)
        {
            command = default;
            return false;
        }
        // Provision burst capacity on the SDL worker once a backlog forms. A steady or dormant
        // pad needs only the small initial ring. A blocked driver never blocks the producer.
        if (buffer.Items.Length < BurstCapacity && count >= buffer.Items.Length / 8 && next == null && Volatile.Read(ref _reserve) == null)
            Volatile.Write(ref _reserve, new CommandBuffer(BurstCapacity));
        uint start = buffer.Read;
        ref var slot = ref buffer.Items[start & (buffer.Items.Length - 1)];
        command = slot;
        slot = default;
        Volatile.Write(ref buffer.Read, unchecked(start + 1));
        return true;
    }

    private void Signal()
    {
        // 0 processing, 1 parked or about to park, 2 work published.
        if (Interlocked.Exchange(ref _wakeState[0], 2) != 1) return;
        if (_fallbackWake == null)
        {
            WakeByAddressSingle(ref _wakeState[0]);
            return;
        }
        try { _fallbackWake.Set(); }
        catch (ObjectDisposedException) { } // The worker already finished.
    }

    private void WaitForWork(int milliseconds)
    {
        // Nearby game callbacks often follow the preceding write immediately. Give the
        // producer this short window to publish without a kernel wake. Idle polls never arm it.
        if (_spinForNextCommand && Volatile.Read(ref _wakeState[0]) == 0)
        {
            _spinForNextCommand = false;
            long until = Stopwatch.GetTimestamp() + BurstSpinTicks;
            while (Volatile.Read(ref _wakeState[0]) == 0 && Stopwatch.GetTimestamp() < until)
                Thread.SpinWait(16);
        }
        if (Interlocked.CompareExchange(ref _wakeState[0], 1, 0) == 0)
        {
            if (_fallbackWake != null)
                _fallbackWake.WaitOne(milliseconds);
            else
            {
                int waiting = 1;
                WaitOnAddress(ref _wakeState[0], ref waiting, sizeof(int), unchecked((uint)milliseconds));
            }
        }
        Interlocked.Exchange(ref _wakeState[0], 0);
    }

    [DllImport("api-ms-win-core-synch-l1-2-0.dll", ExactSpelling = true)]
    private static extern void WakeByAddressSingle(ref int address);

    [DllImport("api-ms-win-core-synch-l1-2-0.dll", ExactSpelling = true)]
    private static extern int WaitOnAddress(ref int address, ref int compare, nuint size, uint milliseconds);

    public void Dispose()
    {
        _motion?.Close();
        StartExitDeadline();
        if (Interlocked.Exchange(ref _closing, 1) == 0)
            Signal();
    }

    internal void Close()
    {
        Dispose();
        WaitForClose();
    }

    internal bool WaitForClose()
    {
        if (_worker.Join(RemainingExitMs))
        {
            _log("SDL feedback worker stopped");
            return true;
        }
        if (MayHaveEffects) ReportExitTimeout();
        else _log("SDL feedback worker cleanup timed out");
        return false;
    }

    private void StartExitDeadline() =>
        Interlocked.CompareExchange(ref _exitDeadline, Environment.TickCount64 + ExitBudgetMs, 0);

    private int RemainingExitMs => (int)Math.Clamp(Volatile.Read(ref _exitDeadline) - Environment.TickCount64, 0, ExitBudgetMs);

    private void ReportExitTimeout()
    {
        if (Interlocked.Exchange(ref _exitReported, 1) == 0)
            _log("exit reset unconfirmed after 600 ms");
    }

    private void SetStatus(PadFeedback features)
    {
        if (FeaturesOf(_status) != features)
            Volatile.Write(ref _status, ((_status & ~0xFFL) + 0x100L) | (long)features);
    }

    private void Run(int strength, bool vibration, bool xbox, Action<string> log, Func<ISdlPadApi?> load,
        Func<nint, nint> foreground)
    {
        SdlPadSession? pad = null;
        List<Thread>? audioWorkers = null;
        Watch? scanned = null;
        Selection? active = null;
        long scanAt = 0, pausedFor = 0, appliedEffect = 0;
        nint hwnd = 0;
        StockClaim? claimed = null;
        long retryStockAt = 0;
        // Ticket of the latest stock original that may have replaced the motors. Every attempt advances
        // _stockPosted before the original runs; a refusal reported by the selected controller does not count.
        long replacedByStock = 0;
        bool motorQueueReady = false;
        TriggerSides stiff = TriggerSides.None;
        Command sending = default;
        Func<string?> validateStart = () => Check(sending, true);
        MotionSession? motorOwner = null;
        int motorEpoch = 0;
        CatalogueCue motorAction = default;
        Func<string?> validateMotion = () => ActionSession(motorAction) == motorOwner && motorOwner?.Epoch == motorEpoch &&
            !StockRumbling(_clock()) && ReferenceEquals(scanned, _watch) ? null : "stopped";
        var tails = new PriorityQueue<Command, long>();

        void Scan(Watch watch)
        {
            if (!ReferenceEquals(scanned, watch))
                pad!.ForgetRemoved(watch.Ids);
            var eligible = new Dictionary<uint, PadFeedback>();
            bool poll = false;
            foreach (uint candidate in watch.Ids)
            {
                var features = pad!.Probe(candidate);
                if (features != PadFeedback.None)
                    eligible[candidate] = features;
                poll |= !pad.IsBlocked(candidate);
            }
            pad!.KeepSteamStock(eligible);
            if (ReferenceEquals(watch, _watch) && Volatile.Read(ref _closing) == 0)
            {
                _eligible = eligible;
                if (_motion is { } motion && (!eligible.ContainsKey(motion.PadId) ||
                    (watch.Selected != 0 && watch.Selected != motion.PadId)))
                {
                    motion.Close();
                    _motion = null;
                }
                _motionWatch = watch;
                if (NeedsFrame)
                    _enableFrame?.Invoke(true);
            }
            scanned = watch;
            scanAt = poll ? _clock() + DevicePollMs : long.MaxValue;
        }

        void RefreshFocus(Selection selected)
        {
            nint focused = foreground(selected.Window);
            if (focused != hwnd)
            {
                _motion?.Reset();
                if (hwnd != 0)
                    Interlocked.Increment(ref _focusLoss);
                log($"focus id={selected.Id} hwnd=0x{focused:X}");
                pad!.Release();
                Volatile.Write(ref _stockUntil, pad.StockUntil);
                SetStatus(PadFeedback.None);
                stiff = TriggerSides.None;
                hwnd = focused;
            }
            if (hwnd != 0 && !pad!.IsBlocked(selected.Id))
            {
                if (pad.Id == 0)
                    pad.Acquire(selected.Id, selected.Preview);
                else
                    pad.CheckConnection();
            }
            var features = pad!.Id == selected.Id && hwnd != 0 ? pad.Features : PadFeedback.None;
            if (!motorQueueReady && (features & PadFeedback.Motors) != 0)
            {
                // Reserve the first large burst here, before the game can observe motor readiness.
                // This covers a starved worker as well as a driver blocked inside a native call.
                if (Volatile.Read(ref _reserve) == null)
                    Volatile.Write(ref _reserve, new CommandBuffer(BurstCapacity));
                motorQueueReady = true;
            }
            SetStatus(features);
            Volatile.Write(ref _movementWindow, hwnd);
            _motorConfirmed = pad.MotorConfirmed && pad.Id == selected.Id ? selected : null;
            _appliedSelection = selected;
        }

        string? Check(Command command, bool motor)
        {
            // A hot-plug edge is a reason to identify the peers, not to discard the selected
            // pad's only cooldown transition. Recheck selection after every potentially slow scan.
            while (!ReferenceEquals(scanned, _watch) && pad != null && Volatile.Read(ref _closing) == 0)
                Scan(_watch);
            if (Volatile.Read(ref _closing) != 0 || pausedFor != 0)
                return "paused";
            if (active == null || !ReferenceEquals(command.Selection, _selection) || !ReferenceEquals(command.Selection, active))
                return "other-pad-selected";
            if (active.Preview && command.Kind != Operation.NativeStock)
                return "options";
            if (command.Motor is { IsSilent: false } && command.FocusLoss != Volatile.Read(ref _focusLoss))
                return "stale-focus";
            if (motor && command.Motor is { IsSilent: false } && command.Effect <= Volatile.Read(ref _optionOffEffect))
                return "option-off";
            if (hwnd != 0 && foreground(active.Window) != hwnd)
            {
                Interlocked.Increment(ref _focusLoss);
                return "not-focused";
            }
            if (hwnd == 0 || (command.FocusWindow != 0 && command.FocusWindow != hwnd))
                return "not-focused";
            if (command.Status != _status && !(command.FocusWindow != 0 && FeaturesOf(command.Status) == PadFeedback.None))
                return "stale-focus";
            if (pad?.Id != active.Id || pad.Features == PadFeedback.None)
                return "unavailable";
            if (motor && OwnsAudio(active.Id)) return "hd-owned";
            if (motor && command.Kind != Operation.Combat && pad.Route != StockRoute.GamepadOnly && StockReplaced(command.Ticket))
                return "stock";
            return null;
        }

        // A stock original posted after this ticket was accepted, left unconfirmed, or is still running.
        bool StockReplaced(long ticket)
        {
            long posted = Volatile.Read(ref _stockPosted);
            return ticket < replacedByStock || (posted != _stockApplied && posted != ticket);
        }

        int MotorWait(int wait, bool stopExpired = true)
        {
            if (tails.Count == 0)
                return stopExpired ? pad?.MotorWait(wait) ?? wait : wait;
            // Decide both the handover and the old motor's stop against the same instant.
            long now = _clock();
            while (tails.TryPeek(out var tail, out long due))
            {
                long remaining = due - now;
                if (remaining > 0)
                {
                    if (wait == Timeout.Infinite || remaining < wait) wait = (int)remaining;
                    break;
                }
                // A stock original began after the caller's check. Its reported result decides this tail.
                if (Volatile.Read(ref _stockPosted) != _stockApplied)
                    return wait;
                tails.Dequeue();
                sending = tail;
                string result = tail.Ticket < replacedByStock ? "stock" :
                    Check(tail, true) ?? pad!.ApplyMotor(tail.Motor, false, tail.Stamp, validateStart, combat: true);
                RecordCue(tail.Selection!.Id, tail.Source, result, tail.Stamp, tail.Motor!.Value.DurationMs, pad);
                now = _clock();
            }
            return stopExpired ? pad?.MotorWait(wait, now) ?? wait : wait;
        }

        try
        {
            if (SoundHooks) Volatile.Write(ref _coverage, new ClipCoverageLog(log));
            while (Volatile.Read(ref _closing) == 0)
            {
                var watch = _watch;
                if (pad == null && (watch.Ids.Length != 0 || _selection.Id != 0))
                {
                    var api = load();
                    if (api == null)
                    {
                        log("DCCM SDL3 pin or loaded module check failed");
                        break;
                    }
                    pad = new SdlPadSession(api, strength, vibration, xbox, log, _clock, () => Volatile.Read(ref _stockPosted));
                }

                while (Volatile.Read(ref _closing) == 0 && TryRead(out var command))
                {
                    _spinForNextCommand = true;
                    // A contact, a diagnostic or a trigger-only write leaves an expired motor running, so a contact
                    // queued behind it still replaces that motor in place. Any other command, or the idle wait, stops it.
                    if (Volatile.Read(ref _stockPosted) == _stockApplied)
                        MotorWait(Timeout.Infinite, stopExpired: !(command.Kind is Operation.Combat or Operation.Cue or Operation.World ||
                            (command.Kind == Operation.Publish && !command.Motor.HasValue && !command.Stop)));
                    sending = command;
                    if (command.FocusWindow != 0 && pausedFor == 0 && pad != null && active is { Id: not 0 } &&
                        ReferenceEquals(command.Selection, active) && ReferenceEquals(active, _selection))
                        RefreshFocus(active);
                    switch (command.Kind)
                    {
                        case Operation.Select:
                            pad?.Release();
                            SetStatus(PadFeedback.None);
                            stiff = TriggerSides.None;
                            hwnd = 0;
                            _motorConfirmed = null;
                            active = command.Selection;
                            if (active is { Id: not 0 })
                                log($"selected id={active.Id} sdlWindow=0x{active.Window:X} awaiting focus");
                            _appliedSelection = active;
                            break;
                        case Operation.Claim:
                            claimed = command.Claim;
                            if (claimed == null)
                                pad?.ReleaseStock(false);
                            else
                            {
                                claimed.Route = pad?.ClaimStock(claimed.Id) ?? StockRoute.Pending;
                                retryStockAt = _clock() + DevicePollMs;
                            }
                            break;
                        case Operation.NativeStock:
                            string? blocked = command.Motor.HasValue ? Check(command, true) : command.Reason;
                            string stock = OwnsAudio(command.Id) ? "hd-owned" : blocked is SdlPadSession.NativeRefused or "native-unconfirmed" ? blocked : pad?.ObserveNativeStock(command.Id, command.Stamp + command.Duration, blocked == null ? command.Motor : null,
                                _watch.Selected == command.Id && command.Ticket == Volatile.Read(ref _stockPosted) ? command.Ticket : 0,
                                command.Strength, validateStart) ?? "unavailable";
                            RecordCue(command.Id, "stock", blocked ?? stock, command.Stamp, command.Duration, pad);
                            if (blocked != SdlPadSession.NativeRefused)
                                replacedByStock = Math.Max(replacedByStock, command.Ticket);
                            FinishStock(pad, command.Ticket);
                            appliedEffect = command.Effect;
                            break;
                        case Operation.Publish:
                        case Operation.Combat:
                            string? reason = Check(command, false);
                            bool deferred = false;
                            if (reason == null)
                            {
                                pad!.CheckConnection();
                                reason = Check(command, false);
                                if (reason == null && command.Triggers.Sides != TriggerSides.None)
                                {
                                    stiff = (stiff & ~command.Triggers.Sides) | command.Triggers.Stiff;
                                    pad.ApplyTriggers(stiff);
                                }
                                if (command.Motor.HasValue || command.Stop)
                                {
                                    // A synchronous trigger write may span a selection, stock or focus edge.
                                    reason ??= Check(command, true);
                                    if (reason == null && command.Stop)
                                        while (tails.TryDequeue(out var pending, out _))
                                            RecordCue(pending.Selection!.Id, pending.Source, "stopped", pending.Stamp, pending.Motor!.Value.DurationMs);
                                    if (reason == null && command.Kind == Operation.Combat && command.Motor is { } contact &&
                                        pad.ContactTailStart(command.Stamp + contact.DurationMs) is > 0 and var due)
                                    {
                                        tails.Enqueue(command, due);
                                        deferred = true;
                                    }
                                    else reason ??= pad.ApplyMotor(command.Motor, command.Stop, command.Stamp, validateStart,
                                        command.Kind == Operation.Combat, command.YieldsToCombat);
                                }
                            }
                            if (!deferred && command.Motor is { IsSilent: false })
                            {
                                if (reason == SdlPadSession.Accepted) _motion?.Duck(pad!.LastStartAt + pad.LastStartDuration);
                                RecordCue(command.Selection!.Id, command.Source, reason!, command.Stamp, command.Motor.Value.DurationMs, pad);
                            }
                            appliedEffect = command.Effect;
                            // A contact already in the FIFO can replace an expired motor in place. If this one was
                            // refused or expired, its predecessor's stop waits for the next stopping command or the
                            // idle wait, so a later queued contact can still take over without a zero.
                            if (command.Kind == Operation.Combat && Volatile.Read(ref _stockPosted) == _stockApplied)
                                MotorWait(Timeout.Infinite, stopExpired: false);
                            break;
                        case Operation.Cue:
                            RecordCue(command.Id, command.Source, command.Reason!, command.Stamp);
                            break;
                        case Operation.World:
                            log(command.Reason!);
                            break;
                        case Operation.Reset:
                            SetStatus(PadFeedback.None);
                            stiff = TriggerSides.None;
                            active = null;
                            hwnd = 0;
                            _motorConfirmed = null;
                            _appliedSelection = command.Selection;
                            pausedFor = command.Ticket;
                            break;
                        case Operation.Resume:
                            pausedFor = 0;
                            break;
                    }
                }

                if (Volatile.Read(ref _closing) != 0)
                    break;
                if (_missPending && _clock() >= _nextHistory)
                    FlushHistory(_clock(), false);
                int historyWait = _missPending ? (int)Math.Clamp(_nextHistory - _clock(), 1, HistoryIntervalMs) : Timeout.Infinite;
                if (pausedFor != 0)
                {
                    if (RemainingExitMs == 0 && !ResetAcknowledged(pausedFor))
                        ReportExitTimeout();
                    else if (pad?.Release() != false)
                    {
                        Volatile.Write(ref _effectCleared, appliedEffect);
                        Volatile.Write(ref _resetApplied, pausedFor);
                    }
                    WaitForWork(ResetAcknowledged(pausedFor) || RemainingExitMs == 0 ? historyWait : ActivePollMs);
                    continue;
                }
                if (pad == null)
                {
                    WaitForWork(historyWait);
                    continue;
                }

                int wait = Timeout.Infinite;
                long now = _clock();
                if (motorOwner != null && (!_movementEnabled || motorOwner.Epoch != motorEpoch) &&
                    Volatile.Read(ref _stockPosted) == _stockApplied) pad.StopMovementMotor();
                if (pad.Releasing && !pad.Release())
                    wait = ActivePollMs;
                watch = _watch;
                if (!ReferenceEquals(scanned, watch) || now >= scanAt)
                    Scan(watch);
                if (scanAt != long.MaxValue)
                    wait = Math.Min(wait == Timeout.Infinite ? DevicePollMs : wait,
                        (int)Math.Clamp(scanAt - now, 1, DevicePollMs));

                if (active is { Id: not 0, Window: not 0 } && ReferenceEquals(active, _selection))
                {
                    wait = ActivePollMs;
                    RefreshFocus(active);
                    if (pad.IsBlocked(active.Id))
                    {
                        // A failed send or a disconnect can arrive without another HashLink device edge.
                        var eligible = new Dictionary<uint, PadFeedback>(_eligible);
                        eligible.Remove(active.Id);
                        _eligible = eligible;
                    }
                    if (hwnd != 0 && pad.Id == active.Id && ReferenceEquals(active, _selection) && ReferenceEquals(scanned, _watch))
                    {
                        pad.ApplyTriggers(stiff);
                        if (_movementEnabled && !active.Preview && pad.MotionCapable && (pad.Features & PadFeedback.Motors) != 0)
                        {
                            var m = _motion;
                            if ((m == null || m.PadId != pad.Id || m.Route == MotionRoute.Closed) && pad.MotorStopped && pad.MotorIdle && !StockRumbling(now))
                            {
                                m?.Close();
                                m = new MotionSession(pad.Id, _motionSettings.Percent, _clock, _motionSettings.Sound);
                                _motion = m;
                                m.Open(pad.UsbPath, _motionSettings.Mode == HapticMode.Motors ? null : _openAudio,
                                    () => ActiveSession() == m, log, _motionSettings.Mode == HapticMode.Motors);
                                if (m.Worker is { } worker)
                                {
                                    audioWorkers ??= new();
                                    audioWorkers.RemoveAll(static previous => !previous.IsAlive);
                                    audioWorkers.Add(worker);
                                }
                            }
                            if (m?.Route == MotionRoute.Motors && (_motionSettings.Movement || _motionSettings.Environment ||
                                _motionSettings.World || _motionSettings.Combat || _motionSettings.States))
                            {
                                wait = 8;
                                // Leave later contacts queued for the next SDL poll.
                                if (pad.MovementAvailable && !StockRumbling(_clock()) && m.TakeMotor(out var item))
                                {
                                    motorAction = item.Action;
                                    motorOwner = m;
                                    motorEpoch = item.Epoch;
                                    var pulse = item.Motor(_motionSettings.Percent);
                                    if (pad.ApplyMovement(pulse, validateMotion) && pad.MovementOwnsMotor)
                                    {
                                        Volatile.Write(ref _motionMotorUntil, pad.LastStartAt + pad.LastStartDuration);
                                    }
                                }
                            }
                        }
                    }
                }
                if (claimed is { Route: StockRoute.Pending })
                {
                    if (now >= retryStockAt)
                    {
                        claimed.Route = pad.ClaimStock(claimed.Id);
                        retryStockAt = _clock() + DevicePollMs;
                    }
                    if (claimed.Route == StockRoute.Pending)
                        wait = Math.Min(wait == Timeout.Infinite ? DevicePollMs : wait,
                            (int)Math.Clamp(retryStockAt - now, 1, DevicePollMs));
                }
                Volatile.Write(ref _stockUntil, pad.StockUntil);
                if (pad.CollectStock())
                    wait = wait == Timeout.Infinite ? DevicePollMs : wait;
                if (Volatile.Read(ref _stockPosted) == _stockApplied)
                    wait = MotorWait(wait);
                // A quiet motor and a confirmed neutral can precede a scheduled resistance retry.
                // Keep its producer ticket outstanding until the latest desired sides are released.
                if (appliedEffect != _effectCleared && stiff == TriggerSides.None && !pad.NeedsReset)
                    Volatile.Write(ref _effectCleared, appliedEffect);
                WaitForWork(historyWait == Timeout.Infinite || (wait != Timeout.Infinite && wait < historyWait) ? wait : historyWait);
            }
        }
        catch (Exception e)
        {
            log("SDL feedback stopped: " + e.GetType().Name);
        }
        finally
        {
            // Neutralize before draining diagnostics, even after command overload.
            StartExitDeadline();
            try
            {
                bool neutral = true;
                while (pad != null)
                {
                    try { if (pad.Release()) break; }
                    catch (Exception e) { log("SDL cleanup stopped: " + e.GetType().Name); }
                    if (RemainingExitMs == 0)
                    {
                        ReportExitTimeout();
                        neutral = false;
                        pad.Release(false);
                        break;
                    }
                    WaitForWork(Math.Min(ActivePollMs, RemainingExitMs));
                }
                if (neutral)
                    Volatile.Write(ref _effectCleared, Volatile.Read(ref _effectPosted));
            }
            catch (Exception e) { log("SDL cleanup stopped: " + e.GetType().Name); }
            try
            {
                while (tails.TryDequeue(out var tail, out _))
                    RecordCue(tail.Selection!.Id, tail.Source, "shutdown", tail.Stamp, tail.Motor!.Value.DurationMs);
                while (TryRead(out var c))
                {
                    if (c.Kind == Operation.World)
                        log(c.Reason!);
                    else if (c.Kind == Operation.Cue)
                        RecordCue(c.Id, c.Source, c.Reason!, c.Stamp);
                    else if (c.Kind == Operation.NativeStock || c.Motor is { IsSilent: false })
                        RecordCue(c.Kind == Operation.NativeStock ? c.Id : c.Selection!.Id, c.Source, "shutdown", c.Stamp,
                            c.Kind == Operation.NativeStock ? c.Duration : c.Motor!.Value.DurationMs);
                }
                FlushHistory(_clock(), true);
                foreach (var (key, tally) in _cues)
                    if (tally.Reported != tally.Count)
                        LogCue(key, tally.Count, tally.Last);
            }
            catch (Exception e) { log("SDL cleanup stopped: " + e.GetType().Name); }
            finally
            {
                _motion?.Close();
                try { pad?.ReleaseStock(true); }
                catch (Exception e) { log("SDL cleanup stopped: " + e.GetType().Name); }
                _coverage?.Dispose();
                _eligible = new();
                SetStatus(PadFeedback.None);
                Volatile.Write(ref _stopped, 1);
                _fallbackWake?.Dispose();
                if (audioWorkers != null)
                    foreach (var worker in audioWorkers)
                        if (!worker.Join(RemainingExitMs)) log("USB haptics worker cleanup timed out");
            }
        }
    }

    private void FinishStock(SdlPadSession? pad, long ticket)
    {
        Volatile.Write(ref _stockUntil, pad?.StockUntil ?? 0);
        if (ticket > _stockApplied)
            Volatile.Write(ref _stockApplied, ticket);
    }
}
