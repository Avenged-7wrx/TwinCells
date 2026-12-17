// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using dc;
using dc.en;
using dc.hl.types;
using dc.libs.heaps;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.hero;
using dc.tool.hero.activeSkills;
using dc.tool.skill;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    internal const string Disable = "TC_DUALSENSE_DISABLE";

    private readonly int _triggerStrength = ReadStrength("TC_DUALSENSE_TRIGGER_STRENGTH", 1, 8, 4);
    private readonly int _motorStrength = ReadStrength("TC_DUALSENSE_VIBRATION_STRENGTH", 0, 100, 100);
    private readonly bool _xbox = Environment.GetEnvironmentVariable("TC_DUALSENSE_XBOX_RUMBLE") == "1";
    private readonly TriggerBindingCache _bindings = new();
    private readonly TriggerPolicy _triggers = new();
    private readonly VibrationPolicy _vibration;
    private readonly Dictionary<Weapon, WeaponFeedback> _weaponFeedback = new(8);
    private DualSenseOutput? _output;
    private Hero? _hero;
    private nint _heroPointer;
    private Options? _movementOptions;
    private NetNode? _movementNet;
    private bool _netAlive;
    internal bool InLanding;
    private Level? _level;
    private HeroActiveSkillsManager? _manager;
    private ActiveSlot _left, _right;
    private GamePad? _gamePad;
    private uint _gamePadId, _selected;
    private GamePad? _stockPad;
    private uint _stockPadId;
    private long _exitTicket;
    private PadFeedback _hookFeatures;
    private Task? _hookWork;
    private int _hookStep;
    private bool _detaching, _undoing;
    private nint _windowPointer;
    private long _nextPoll, _status;
    private bool _loadoutDirty = true, _readinessDirty, _downed, _motorEnabled, _stopMotor, _optionOn;
    private GameplayInputs? _worldInputs;
    private bool? _reportedMotorOption;
    private BaseBow? _drawing;
    private WeaponSkill? _drawingSkill;
    private bool _fullChargeDraw;
    internal BaseBow? ExecutingBow;
    internal bool Fired;
    internal bool ReplacingHurtRumble;
    internal Hero? DamageHero;
    internal (bool Active, bool Stock, bool Native, double Strength, double Seconds, string? Result) DamageEvent;
    internal bool PreviewOnEnable;
    private dc.sdl.GameController? _nativeDevice;
    private string? _nativeResult;
    internal bool Faulted { get; private set; }

    internal DualSenseFeedback() => _vibration = new VibrationPolicy(_motorStrength);
    private void TraceDrop(string source, string reason) => _output?.TraceCue(_stockPadId, source, reason);
    internal bool WantsVibration => _motorEnabled && _output?.Status == _status;
    internal bool HasTriggerOutput => _selected != 0 && (DualSenseOutput.FeaturesOf(_status) & PadFeedback.Triggers) != 0;

    private static int ReadStrength(string key, int min, int max, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= min && value <= max ? value : fallback;

    internal void BindingsChanged()
    {
        _bindings.Invalidate();
        _loadoutDirty = _readinessDirty = true;
        _nextPoll = 0;
    }

    internal void PollSoon() => _nextPoll = 0;

    internal void WatchController(Controller? controller)
    {
        var pads = controller?.activeGamepads;
        if (pads == null || pads.length == 0)
        {
            _output?.WatchPads([], 0);
            PollSoon();
            return;
        }

        uint[] devices = new uint[pads.length];
        int count = 0;
        for (int i = 0; i < devices.Length; i++)
            if (pads.getDyn(i) is GamePad pad && PadId(pad) is > 0 and var id)
                devices[count++] = id;
        Array.Resize(ref devices, count);
        if (count != 0)
            _output ??= new DualSenseOutput(_triggerStrength, _motorStrength != 0, _xbox,
                static line => PadFixLog.Info("[DualSense] " + line),
                static enabled => ModuleHost.SetFrameEnabled(ModuleId.Pad, enabled), MotionSettings.Read(_motorStrength));
        _output?.WatchPads(devices, PadId(controller!.gc));
        PollSoon();
    }

    private static uint PadId(GamePad? pad)
    {
        var device = pad?.device;
        int index = device?.connected == true ? device.index : 0;
        return index > 0 ? (uint)index : 0;
    }

    internal bool RemovingSelectedPad(Controller controller, GamePad pad) =>
        Same(_gamePad, pad) || Same(controller.gc, pad);

    internal void ForgetSelection()
    {
        SuspendWorld();
        _worldInputs = null;
        _gamePad = null;
        _gamePadId = 0;
        if (_hookFeatures != PadFeedback.None)
        {
            _detaching = true;
            ModuleHost.SetFrameEnabled(ModuleId.Pad, true);
        }
        PollSoon();
    }

    internal void MarkSkills(HeroActiveSkillsManager manager, bool loadout)
    {
        if (!Same(_manager, manager))
            return;
        _loadoutDirty |= loadout;
        _readinessDirty = true;
        if (loadout)
        {
            StopHeld();
            _weaponFeedback.Clear();
        }
    }

    internal void MarkHudSkill(dc.ui.hud.Skill hud)
    {
        if (!HasTriggerOutput)
            return;
        var item = hud.getItem();
        int side = (Same(_left.Item, item) ? 1 : 0) | (Same(_right.Item, item) ? 2 : 0);
        if (side != 0)
        {
            if (side != 3 && !MobsSynchronization.IsHapticHitReplay && !KingWeaponSupport.IsInKingContext &&
                !DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction)
                _hudReady |= side;
            _readinessDirty = true;
        }
    }

    internal void Frame()
    {
        var output = _output;
        if (output == null || _exitTicket != 0)
            return;
        long now = Environment.TickCount64;
        long status = output.Status;
        bool due = now >= _nextPoll;
        bool installing = _hookFeatures != PadFeedback.None && _hookStep < DualSenseHooks.NativeFeedbackSteps;
        if (!due && !_detaching && !installing && !_readinessDirty && status == _status && !_vibration.HasWork && !_stopMotor)
            return;

        if (!_detaching && _hookFeatures != PadFeedback.None && output.Eligibility(_gamePadId) == PadFeedback.None)
            ForgetSelection();
        if (_detaching)
        {
            FinishDetach(output);
            return;
        }
        if (installing)
        {
            AdvanceHooks(output);
            return;
        }
        if (Faulted)
        {
            DisarmFrame(output);
            return;
        }
        if (due)
        {
            _nextPoll = now + 34;
            PollGame(output);
            status = output.Status;
        }
        ObserveOutputStatus(status);
        if (_selected == 0 || DualSenseOutput.FeaturesOf(status) == PadFeedback.None)
        {
            _readinessDirty = false;
            return;
        }

        TriggerChange triggers = default;
        if ((due || _readinessDirty) && HasTriggerOutput)
            triggers = output.SceneOnly ? _triggers.Clear() : RefreshTriggers();
        _readinessDirty = false;

        if (due)
            UpdateMotorOption();
        MotorPulse? motor = null;
        if (_motorEnabled && _vibration.HasWork)
        {
            if (output.StockRumbling(now))
                _vibration.YieldMotors();
            else if (_vibration.Take(output.OwnsAudio(_selected) ? output.Now : now, out var pulse))
            {
                if (!due)
                    UpdateMotorOption();
                if (_motorEnabled)
                    motor = pulse;
                else
                    TraceDrop("feedback", "option-off");
            }
        }
        if (triggers.Sides != TriggerSides.None || motor.HasValue || _stopMotor)
            output.Publish(status, triggers, motor, _stopMotor, output.OwnsAudio(_selected) ? _vibration.CueName : "feedback", yieldsToCombat: _vibration.YieldsToCombat);
        _stopMotor = false;
    }

    internal void ObserveOutputStatus(long status)
    {
        if (_status == status)
            return;
        ClearManagedOutput();
        _status = status;
        if (HasTriggerOutput)
        {
            // Equip and profile changes can occur while the same manager is suspended.
            _loadoutDirty = _readinessDirty = true;
            _bindings.Invalidate();
        }
    }

    private void AdvanceHooks(DualSenseOutput output)
    {
        if (_hookWork is { IsCompleted: false })
            return;
        _hookWork?.GetAwaiter().GetResult();
        _hookWork = null;
        // Keep the switch as the sole eligibility list. Motors alone skip empty cases,
        // but the first real event add still ends this frame's installation work.
        while (!DualSenseHooks.InstallFeedbackHooks(_hookFeatures, _hookStep) &&
            _hookFeatures == PadFeedback.Motors && _hookStep + 1 < DualSenseHooks.NativeFeedbackSteps)
            _hookStep++;
        // The controller-result observer is already in place, so the first claimed stock call reports its return.
        if (_hookStep == DualSenseHooks.StockHookStep && (_hookFeatures & PadFeedback.Motors) != 0)
        {
            _stockPad = _gamePad;
            _stockPadId = _gamePadId;
            output.ClaimStock(_stockPadId);
        }
        if (++_hookStep == DualSenseHooks.NativeFeedbackSteps)
        {
            ModuleHost.SetPadCapability(_hookFeatures, ModuleHost.PadInstallState.Ready);
            PollSoon();
        }
    }

    private void FinishDetach(DualSenseOutput output)
    {
        if (_hookWork is { IsCompleted: false } || !output.SelectionAcknowledged)
            return;
        if (!_undoing)
        {
            DualSenseHooks.ClearObservers();
            // Preparation can have failed after installing one of the life hooks.
            _ = _hookWork?.Exception;
            if (!ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: true))
            {
                Faulted = true;
                PadFixLog.Warn("[DualSense] could not detach a native feedback hook");
            }
            _stockPad = null;
            _stockPadId = 0;
            output.ClaimStock(0);
            if ((_hookFeatures & PadFeedback.Motors) != 0)
            {
                _undoing = true;
                _hookWork = Task.Run(static () => ModuleHost.ReleaseLateHooks(ModuleId.Pad, native: false));
                return;
            }
        }
        if (_hookWork is Task<bool> work && (work.IsCompletedSuccessfully ? !work.Result : true))
        {
            _ = work.Exception;
            Faulted = true;
            PadFixLog.Warn("[DualSense] could not detach a managed feedback hook");
        }
        _hookFeatures = PadFeedback.None;
        _hookWork = null;
        _hookStep = 0;
        _detaching = _undoing = false;
        ModuleHost.SetPadCapability(PadFeedback.None, Faulted ? ModuleHost.PadInstallState.Failed : null);
        if (Faulted || !output.NeedsFrame)
            DisarmFrame(output);
        PollSoon();
    }

    private void DisarmFrame(DualSenseOutput output)
    {
        ModuleHost.SetFrameEnabled(ModuleId.Pad, false);
        // A probe may have published eligibility concurrently with the removal.
        if (!Faulted && output.NeedsFrame)
            ModuleHost.SetFrameEnabled(ModuleId.Pad, true);
    }

    private void PollGame(DualSenseOutput output, bool fromCue = false)
    {
        if (!fromCue) CheckMovementConnection();
        var boot = Boot.Class.ME;
        var controller = boot?.controller;
        var pad = controller?.gc;
        uint id = PadId(pad);
        if (id != _gamePadId)
        {
            bool lostSelection = _gamePadId != 0 && id == 0;
            ForgetSelection();
            _gamePad = pad;
            _gamePadId = id;
            output.GameSelection(id);
            if (lostSelection)
                WatchController(controller);
            if (_detaching)
                return;
        }
        var features = output.Eligibility(id);
        if (features == PadFeedback.None)
        {
            if (!output.NeedsFrame)
                DisarmFrame(output);
            return;
        }
        if (_hookFeatures == PadFeedback.None)
        {
            _hookFeatures = features;
            ModuleHost.SetPadCapability(features, ModuleHost.PadInstallState.Pending);
            var installFeatures = features;
            _hookWork = Task.Run(() => DualSenseHooks.PrepareFeedbackHooks(installFeatures));
            return;
        }

        // The native hero's attached level is also what CoopDiag observes in solo and sublevels.
        // The multiplayer hero cache and the main-level load notification have independent lifetimes.
        var game = Game.Class.ME;
        bool hasGame = game?.destroyed == false;
        var hero = hasGame ? game!.hero : null;
        bool hasHero = hero?.destroyed == false;
        var level = hasHero ? hero!._level : null;
        bool hasLevel = level?.destroyed == false;
        var map = hasLevel ? level!.map : null;
        var exclusive = controller?.exclusiveId;
        nint pointer = boot?.engine?.window?.window?.win ?? 0;
        var inputs = new GameplayInputs(hasGame, hasHero, hasLevel,
            map != null, game?.paused == true, game?.curCine is dc.cine.LevelTransition, dc.ui.Options.Class.ME != null,
            game?.hud?.minimap?.isFullscreen == true, exclusive != null && exclusive != hero?.controller?.id,
            ModEntry.IsLocalPlayerDowned(), hero?.life > 0, pointer != 0);
        bool changedWorld = map != null && (!Same(_hero, hero) || !Same(_level, level));
        if (fromCue && _selected == id && pointer == _windowPointer && !changedWorld &&
            inputs.Downed == _downed && inputs.State == "local gameplay")
            return;
        if (_worldInputs != inputs || changedWorld)
        {
            _worldInputs = inputs;
            var coop = ModEntry.me;
            var mainLevel = game?.curLevel;
            output.TraceWorld(id, inputs.State, $"game={inputs.Game} hero={inputs.Hero} level={inputs.Level} " +
                $"loaded={inputs.Loaded} paused={inputs.Paused} transition={inputs.Transition} options={inputs.Options} " +
                $"mapOpen={inputs.MapOpen} exclusive={inputs.Exclusive} downed={inputs.Downed} alive={inputs.Alive} " +
                $"window={inputs.Window} coopHero={(coop == null ? "missing" : Same(coop, hero) ? "local" : "other")} " +
                $"mainLevel={(mainLevel == null ? "missing" : Same(mainLevel, level) ? "current" : "other")}");
        }
        // The vibration option is also reachable with gameplay paused or no level loaded.
        // Keep only the selected gamepad motors available to its explicit preview.
        if (inputs.Options && pointer != 0 && output.GamepadOnly(id))
        {
            ObserveMotorOption();
            SuspendGameplay(id, pointer);
            return;
        }
        if (_intro != null)
        {
            if (inputs is { Game:true, Window:true, Options:false, MapOpen:false, Transition:false, Downed:false } &&
                SelectIntro(output,game!,id,pointer)) return;
            EndIntro(_intro);
        }
        if (map == null)
        {
            SuspendWorld();
            return;
        }
        if (changedWorld)
        {
            if (output.SoundHooks) ObserveCoverageLevel(level!);
            SuspendWorld();
            _hero = hero;
            _heroPointer = hero!.HashlinkPointer;
            _level = level;
            _pickupGame = game;
        }
        if (inputs.Downed != _downed)
        {
            _downed = inputs.Downed;
            output.EnableMovement(false);
            _vibration.Reset();
            _drawing = null;
            _drawingSkill = null;
            _stopMotor = _motorEnabled;
            _readinessDirty = true;
        }

        bool service = _panel != null && inputs is { Game:true, Loaded:true, Hero:true, Window:true, Alive:true,
            Transition:false, Options:false, MapOpen:false, Downed:false } && (inputs.Paused || inputs.Exclusive);
        if (!service && inputs.State != "local gameplay")
        {
            Suspend();
            return;
        }
        SelectScene(output,service);
        if (_selected != id || pointer != _windowPointer)
        {
            _selected = id;
            _windowPointer = pointer;
            output.Select(id, pointer);
        }
        if (service) return;
        if (!fromCue) UpdateSoundView();
        if (!fromCue && _drawing is { } bow)
            SampleDraw(bow);
    }

    private readonly record struct GameplayInputs(bool Game, bool Hero, bool Level, bool Loaded, bool Paused,
        bool Transition, bool Options, bool MapOpen, bool Exclusive, bool Downed, bool Alive, bool Window)
    {
        internal string State => !Game ? "no-game" : !Hero ? "no-local-hero" : !Loaded ? "no-loaded-level" :
            Paused ? "paused" : Transition ? "level-transition" : Options ? "options" : MapOpen ? "fullscreen-map" :
            Exclusive ? "exclusive-controller" : !Downed && !Alive ? "dead" : !Window ? "no-window" : "local gameplay";
    }

    private void SelectScene(DualSenseOutput output, bool exclusive)
    {
        if (output.SceneOnly == exclusive) return;
        output.SceneOnly = exclusive;
        if (!exclusive) _loadoutDirty = true;
        output.ResetMovement();
        EndSoundBatch();
        _vibration.Reset();
        _drawing = null;
        _drawingSkill = null;
        _stopMotor = _motorEnabled;
    }

    internal void Suspend() => SuspendGameplay(0, 0);

    private void SuspendGameplay(uint previewPad, nint pointer)
    {
        if (_output != null) _output.SceneOnly = false;
        _output?.Select(previewPad, pointer, preview: previewPad != 0);
        if (previewPad != 0)
            _windowPointer = pointer;
        if (_selected == 0)
            return;
        _selected = 0;
        ClearManagedOutput();
    }

    internal bool AllowExit()
    {
        var output = _output;
        if (_exitTicket != 0)
            return output!.ExitReady(_exitTicket);
        if (output == null || !output.MayHaveEffects)
            return true;
        _exitTicket = output.RequestReset();
        SuspendWorld();
        if (!DualSenseExitPump.Start(DualSenseHooks.RetryExit))
            return true;
        return false;
    }

    internal nint ExitWindow => _windowPointer;

    internal bool PollExit() => _exitTicket != 0 && _output!.ExitReady(_exitTicket);

    internal void ExitDeclined()
    {
        if (_exitTicket == 0)
            return;
        _exitTicket = 0;
        _output?.Resume();
        if (_output is { NeedsFrame: false } output && !_detaching)
            DisarmFrame(output);
        PollSoon();
    }

    internal void SuspendWorld()
    {
        Suspend();
        ClearWorld();
    }

    private void ClearWorld()
    {
        _ride = default;
        ResetPickups();
        if (_partnerId != 0) ForgetPartner();
        ResetFlask();
        ResetTraversal();
        ForgetStates();
        ClearContacts();
        ResetEncounter();
        ResetWeather();
        ResetWarnings();
        ClosePanel(null);
        EndIntro(_intro);
        _vendor = null;
        ForgetTraps();
        StopHeld();
        _nextCharge = 0;
        _parried = null;
        _portalKey = _chestKey = null;
        _hero = null;
        _heroPointer = 0;
        _level = null;
        _manager = null;
        _left = _right = default;
        _loadoutDirty = true;
        _weaponFeedback.Clear();
    }

    internal DualSenseOutput? BeginClose()
    {
        EndCoverage();
        Faulted = true;
        _output?.Dispose();
        ModuleHost.SetFrameEnabled(ModuleId.Pad, false);
        return _output;
    }

    internal void Fault(Exception error)
    {
        if (Faulted)
            return;
        EndCoverage();
        Faulted = true;
        ModuleHost.SetPadCapability(_hookFeatures, ModuleHost.PadInstallState.Failed);
        ForgetSelection();
        _output?.Dispose();
        if (!_detaching)
            ModuleHost.SetFrameEnabled(ModuleId.Pad, false);
        PadFixLog.Warn("[DualSense] stopped for this session: " + error.GetBaseException().GetType().Name);
    }

    private void ClearManagedOutput()
    {
        EndSoundBatch();
        _output?.EnableMovement(false);
        _triggers.Clear();
        _vibration.Reset();
        _drawing = null;
        _drawingSkill = null;
        _motorEnabled = _stopMotor = false;
    }

    private void UpdateMotorOption()
    {
        bool enabled = (DualSenseOutput.FeaturesOf(_status) & PadFeedback.Motors) != 0 && _output?.StockClaimed == true &&
            ObserveMotorOption();
        if (_reportedMotorOption != enabled)
        {
            _reportedMotorOption = enabled;
            PadFixLog.Info($"[DualSense] id={_selected} customMotors={enabled} strength={_motorStrength}%");
        }
        if (_motorEnabled && !enabled)
        {
            _vibration.Reset();
            _drawing = null;
            _drawingSkill = null;
            _stopMotor = true;
        }
        _motorEnabled = enabled;
        _output?.EnableMovement(enabled && _selected != 0);
    }

    // The Options widget disables vibration without a stock call. Any producer read of the off edge
    // retires every start still queued for the worker, including an enabling preview.
    internal bool ObserveMotorOption()
    {
        _movementOptions = Main.Class.ME?.options;
        bool on = _movementOptions?.gamepadRumble == true;
        if (_optionOn && !on)
        {
            _output?.EnableMovement(false);
            _output?.RetireMotorStarts();
        }
        _optionOn = on;
        return on;
    }

    // Called only for an event. A newly focused window may precede both periodic polls.
    private string? CueBlock(out nint refocus, bool allowPreview = false)
    {
        refocus = 0;
        var output = _output;
        // Death, detachment, a cinematic or a modal can precede this frame's scheduled poll.
        // Read the same live inputs without sampling skills or the bow on the event path.
        if (_exitTicket != 0 || Faulted)
            return "shutdown";
        if (output == null || _detaching || _stockPadId == 0 || _stockPadId != _gamePadId)
            return "other-pad-selected";
        bool resuming = _selected == 0;
        PollGame(output, fromCue: true);
        if (output.SceneOnly) return "exclusive-controller";
        if (allowPreview && output.PreviewSelected(_stockPadId))
        {
            if (!ObserveMotorOption())
                return "option-off";
            refocus = output.CueWindow(_stockPadId);
            return refocus != 0 ? null : "not-focused";
        }
        if (_selected == 0)
            return _detaching || (_gamePadId != 0 && _gamePadId != _stockPadId) ? "other-pad-selected" :
                _worldInputs?.State ?? "no-local-hero";
        if (_selected != _stockPadId || !output.Selected(_selected))
            return "other-pad-selected";
        nint window = output.CueWindow(_selected);
        if (window == 0)
            return "not-focused";
        if (resuming)
            refocus = window;
        long status = output.Status;
        if (status != _status)
        {
            ObserveOutputStatus(status);
            UpdateMotorOption();
        }
        if ((DualSenseOutput.FeaturesOf(status) & PadFeedback.Motors) == 0)
        {
            if ((output.Eligibility(_selected) & PadFeedback.Motors) == 0 || !output.StockClaimed)
                return "unavailable";
            if (!ObserveMotorOption())
                return "option-off";
            refocus = window;
            return null;
        }
        if (!_motorEnabled)
            UpdateMotorOption();
        return _motorEnabled ? null : "option-off";
    }

    private void SendCombat(MotorPulse pulse, string source, nint window, int focusLoss, float pan = 0, SoundClip? clip = null,
        bool whitelisted = false)
    {
        if (!ObserveMotorOption())
        {
            TraceDrop(source, "option-off");
            return;
        }
        if (whitelisted) CountClip(clip, SoundFamily.Hit);
        _output!.PostCombat(_status, _vibration.Combat(_output.OwnsAudio(_selected) ? _output.Now : Environment.TickCount64, pulse), source, window, focusLoss, pan, clip);
    }

    private TriggerChange RefreshTriggers()
    {
        if (_downed || _hero == null)
            return _triggers.Clear();

        if (_bindings.NeedsRefresh && !RefreshBindings())
            return _triggers.Clear();
        var bindings = _bindings.Bindings;
        if (bindings == default)
            return _triggers.Clear();

        var manager = _hero.activeSkillsManager;
        if (_loadoutDirty || !Same(_manager, manager))
        {
            _manager = manager;
            ForgetReady();
            _left = _right = default;
            _loadoutDirty = false;
            var slots = manager?.activeSkills;
            if (slots != null)
                for (int i = 0, count = slots.length; i < count; ++i)
                    if (slots.getDyn(i) is HeroActiveSkill slot)
                    {
                        int key = slot.key;
                        if (key == bindings.Left)
                            _left = ReadSlot(_hero, slot, key);
                        else if (key == bindings.Right)
                            _right = ReadSlot(_hero, slot, key);
                    }
        }

        var left = Sample(_left);
        var right = Sample(_right);
        ReadyEdge(bindings, left, right);
        return _triggers.Update(bindings, left, right);
    }

    private bool RefreshBindings()
    {
        var profile = Boot.Class.ME?.controller?.get_bindings();
        var actions = Options.Class.inGameAction;
        if (profile == null || actions == null)
            return false;
        var a = profile.padA;
        var b = profile.padB;
        var c = profile.padC;
        int length = actions.length;
        // The v35 action table is small and immutable.
        if (length < 0 || length > 128)
            return false;
        Span<PadBinding> rows = stackalloc PadBinding[length];
        for (int i = 0; i < length; i++)
        {
            int action = ReadCode(actions, i);
            rows[i] = new PadBinding(action, ReadCode(a, action), ReadCode(b, action), ReadCode(c, action));
        }
        _bindings.Refresh(rows);
        return true;
    }

    private static int ReadCode(ArrayBytes_Int? array, int index) =>
        array != null && (uint)index < (uint)array.length && array.getDyn(index) is int code ? code : -1;

    private static ActiveSlot ReadSlot(Hero hero, HeroActiveSkill slot, int action)
    {
        int position = slot.posId;
        var item = hero.inventory?.getActiveOn(position);
        return new ActiveSlot(action, position, slot.skill, item,
            item?.hasTag("NoUse".AsHaxeString()) == true, item?.hasTag("MoveHero".AsHaxeString()) == true);
    }

    private SkillSlot Sample(ActiveSlot slot)
    {
        if (slot.Item == null || slot.Skill == null)
            return default;
        // Native canUseActiveSkill plays refusal UI/FX. Sample its movement and control predicates separately.
        bool usable = !slot.NoUse && (!slot.MovesHero || _hero?.moveBlocked() == false) &&
            (_manager?.skillControlLocks?.get(slot.Position) as ArrayObj)?.length is not > 0;
        if (usable && _manager is RichterActiveSkillsManager richter)
            usable = richter.hearts >= richter.getHeartsCost(slot.Position);
        return new SkillSlot(slot.Action, true, usable, usable && slot.Skill.isReady());
    }

    internal bool LocalHero(Hero? hero) => hero != null && Same(Game.Class.ME?.hero, hero);

    internal MotionSession? LocalMovement(Hero hero) => LocalMovementForSound(hero, movement: true);
    internal bool MovementActor(Hero hero) => !InLanding && LocalFeedbackActor(hero);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool LocalFeedbackActor(Hero hero) =>
        _motorEnabled && !_downed && _hero != null &&
        (ReferenceEquals(_hero, hero) || (_heroPointer != 0 && hero.HashlinkPointer == _heroPointer)) &&
        !MobsSynchronization.IsHapticHitReplay && !KingWeaponSupport.IsInKingContext;

    private MotionSession? LocalMovementForSound(Hero hero, bool movement = false)
    {
        if (!MovementActor(hero)) return null;
        if (hero.life <= 0 || _movementOptions?.gamepadRumble != true)
        {
            _output?.EnableMovement(false);
            return null;
        }
        CheckMovementConnection();
        return movement ? _output?.Movement() : _output?.FeedbackSession();
    }

    private void CheckMovementConnection()
    {
        var net = ModEntry._net;
        bool alive = net?.IsAlive == true;
        if (ReferenceEquals(net, _movementNet) && alive == _netAlive) return;
        if (_partnerId != 0) ForgetPartner();
        _movementNet = net;
        _netAlive = alive;
        _output?.ResetMovement();
    }

    internal void MovementDeath(Hero hero)
    {
        if (ReferenceEquals(hero, _hero) || (_heroPointer != 0 && hero.HashlinkPointer == _heroPointer))
        {
            ForgetStates();
            _output?.EnableMovement(false);
        }
    }
    internal void OtherHeroDamage() => TraceDrop("damage", "other-hero");
    internal void NativeRumbleResult(dc.sdl.GameController device, bool accepted)
    {
        if (Same(_nativeDevice, device))
            _nativeResult = accepted ? SdlPadSession.NativeAccepted : SdlPadSession.NativeRefused;
    }

    internal void RouteStockRumble(Hook_GamePad.orig_rumble original, GamePad pad, double strength, double seconds)
    {
        var output = _output;
        uint id = _stockPadId;
        if (output == null || id == 0 || !Same(_stockPad, pad))
        {
            original(pad, strength, seconds);
            output?.TraceCue(id, "stock", "other-pad-selected");
            return;
        }
        if (output.OwnsAudio(id))
        {
            HdStock(output, strength, seconds);
            return;
        }
        bool gamepadOnly = output.GamepadOnly(id);
        bool hurtStock = ReplacingHurtRumble && DamageEvent.Active;
        if (hurtStock)
        {
            DamageEvent = (true, true, !gamepadOnly, strength, seconds, null);
            if (gamepadOnly)
            {
                original(pad, strength, seconds);
                output.TraceCue(id, "stock", "damage-event");
                return;
            }
        }
        nint refocus = 0;
        int focusLoss = output.FocusLoss;
        var previousDevice = _nativeDevice;
        var previousResult = _nativeResult;
        string? reason;
        try
        {
            bool preview = PreviewOnEnable && !DamageEvent.Active && strength == 1 && seconds == .1;
            if (preview) PreviewOnEnable = false;
            reason = gamepadOnly ? CueBlock(out refocus, preview) : null;
            if (gamepadOnly && reason == null && !ObserveMotorOption()) reason = "option-off";
            _nativeDevice = gamepadOnly ? null : pad.device?.d;
            _nativeResult = null;
        }
        catch (Exception e)
        {
            Fault(e);
            original(pad, strength, seconds);
            return;
        }
        _vibration.YieldMotors();
        _stopMotor = false;
        long ticket = output.BeginNativeStock();
        try { original(pad, strength, seconds); }
        finally
        {
            if (!gamepadOnly)
            {
                reason = _nativeResult ?? "native-unconfirmed";
                if (hurtStock) DamageEvent.Result = reason;
            }
            _nativeDevice = previousDevice;
            _nativeResult = previousResult;
            FinishStock(output, id, strength, seconds, gamepadOnly, ticket, reason, refocus, focusLoss);
        }
    }

    private void HdStock(DualSenseOutput output, double strength, double seconds)
    {
        if (MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext ||
            (ReplacingHurtRumble && DamageEvent.Active)) return;
        bool preview = PreviewOnEnable && strength == 1 && seconds == .1;
        if (preview) PreviewOnEnable = false;
        if (CueBlock(out _, preview) != null || !ObserveMotorOption() || !(strength > 0) || !(seconds > 0)) return;
        ushort level = (ushort)(System.Math.Min(1, strength) * ushort.MaxValue);
        var pulse = new MotorPulse(level, level, (uint)System.Math.Clamp(seconds * 1000, 1, 1000)).Scale(_motorStrength);
        output.HdStock(_stockPadId, pulse, preview);
    }

    internal bool TakeHdNative(dc.sdl.GameController device, double strength, int duration)
    {
        if (_output is not { } output || !output.OwnsAudio(_stockPadId) || !Same(device, _stockPad?.device?.d)) return false;
        HdStock(output, strength, duration / 1000d);
        return true;
    }

    private void FinishStock(DualSenseOutput output, uint id, double strength, double seconds, bool gamepadOnly,
        long ticket, string? reason, nint refocus, int focusLoss)
    {
        uint duration = seconds > 0 ? (uint)System.Math.Min(seconds * 1000, int.MaxValue) : 0;
        MotorPulse? mirror = null;
        if (gamepadOnly && reason == null && strength > 0 && duration != 0)
        {
            ushort magnitude = (ushort)(System.Math.Min(1, strength) * ushort.MaxValue);
            mirror = new MotorPulse(magnitude, magnitude, duration).Scale(_motorStrength);
        }
        output.PostStock(id, duration, ticket, strength, mirror, refocus, reason, focusLoss);
    }

    internal void LifeChanged(Hero? hero, bool downed, NetNode? rescue = null)
    {
        if (!LocalHero(hero) || downed == _downed || ModEntry.IsLocalPlayerDowned() != downed)
            return;
        _downed = downed;
        ForgetStates();
        _output?.ResetMovement();
        _readinessDirty = true;
        _drawing = null;
        _drawingSkill = null;
        _vibration.EndDraw();
        if (!downed && rescue != null && Rescued(hero!,rescue)) return;
        if (WantsVibration)
            _vibration.Life(downed ? LifeFeedback.Downed : LifeFeedback.Revived);
    }

    private bool ForeignAttacker(Entity? actor) => actor is DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing ||
        actor is Hero hero && !Same(_hero, hero);

    internal void Hurt(int before, int maximum, Hero self, AttackData? attack = null)
    {
        // The enclosing hook validated the hero before calling the game. A confirmed
        // status tick uses the same local session as onAffectChange and avoids a
        // second full game poll or a duplicate stock damage pulse.
        if (StateDamage(self, attack, before)) return;
        if (!LocalHero(self) || self.destroyed || MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext ||
            (_output?.OwnsAudio(_selected) == true && (ForeignAttacker(attack?.carrier) || ForeignAttacker(attack?.source))))
            return;
        if (DamageEvent.Native)
        {
            _output?.TraceCue(_stockPadId, "damage", DamageEvent.Result ?? "native-stock");
            return;
        }
        int lost = before - self.life;
        int focusLoss = _output?.FocusLoss ?? 0;
        string? reason = CueBlock(out nint refocus);
        if (lost > 0 && !_downed && reason == null)
        {
            SendCombat(MotorPulse.Hurt(lost, maximum), "damage", refocus, focusLoss,
                _output!.OwnsAudio(_selected) ? SourcePan(attack?.carrier ?? attack?.source) : 0);
        }
        else
        {
            TraceDrop("damage", reason ?? (_downed ? "downed" : "zero-loss"));
            if (DamageEvent.Stock && _output is { } output)
            {
                _vibration.YieldMotors();
                FinishStock(output, _stockPadId, DamageEvent.Strength, DamageEvent.Seconds, true, output.BeginNativeStock(), reason, refocus, focusLoss);
            }
        }
    }

    internal void Dealt(AttackData? attack, Mob? target = null)
    {
        if (attack == null || MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext)
        {
            TraceDrop("hit", attack == null ? "no-attack" : "remote-replay");
            return;
        }
        var weapon = attack.sourceWeapon;
        var local = Game.Class.ME?.hero;
        if (local == null || (weapon != null ? !Same(local, weapon.owner) || weapon is KingWeapon || KingWeaponSupport.IsKingWeapon(weapon)
            : !Same(local, attack.source) && !Same(local, attack.carrier)))
        {
            TraceDrop("hit", local == null ? "no-local-hero" : "other-source");
            return;
        }
        int focusLoss = _output?.FocusLoss ?? 0;
        string? reason = CueBlock(out nint refocus);
        if (reason != null || _downed || attack.inflictedDmg <= 0)
        {
            TraceDrop("hit", reason ?? (_downed ? "downed" : "zero-damage"));
            return;
        }
        var weight = weapon == null ? HitWeight.Ordinary : Traits(weapon).Weight;
        float pan = 0;
        SoundClip? clip = null;
        bool whitelisted = false;
        if (_output!.OwnsAudio(_selected))
        {
            pan = SourcePan(target);
            if (weapon != null && _output.FeedbackSession() is { Sound.Enabled: true, Sound.Hits: true, Bank: { } bank }
                && !weapon.disableSounds && !weapon.customSoundManagement)
                whitelisted = Whitelisted(bank, weapon.get_curSkill()?.sfxHit, SoundFamily.Hit, out clip);
        }
        SendCombat(MotorPulse.Dealt(weight, attack.hitResult?.Index == HitResult.Indexes.Critical), "hit", refocus, focusLoss, pan, clip, whitelisted);
    }

    internal bool IsLocalBow(BaseBow bow) =>
        WantsVibration && !_downed && !MobsSynchronization.IsHapticHitReplay && !KingWeaponSupport.IsInKingContext && LocalHero(bow.owner) &&
        !KingWeaponSupport.IsKingWeapon(bow) && Traits(bow).Bow != BowKind.None;

    internal void StartDraw(BaseBow bow)
    {
        if (!IsLocalBow(bow))
            return;
        _drawingSkill = bow.get_curSkill();
        const int fullChargeKind = 3;
        _fullChargeDraw = bow.get_curSkillInf()?.dynamicCharge == fullChargeKind;
        _drawing = bow;
        _vibration.BeginDraw();
    }

    private void SampleDraw(BaseBow bow)
    {
        var skill = _drawingSkill;
        double remaining = skill?.chargeF ?? 0;
        if (!(remaining > 0))
        {
            EndDraw(bow);
            return;
        }

        // BaseBow uses elapsed seconds for full charge and OldSkill's ratio for other draws.
        double progress = 1;
        if (_fullChargeDraw)
            progress = bow.getFullChargeRatio();
        else if (remaining > 0.01)
            progress -= remaining / (skill!.chargeMaxF * skill.chargeMul);
        _vibration.DrawProgress(progress);
    }

    internal void EndDraw(BaseBow bow)
    {
        if (!Same(_drawing, bow))
            return;
        _drawing = null;
        _drawingSkill = null;
        _vibration.EndDraw();
    }

    internal void BowInterrupted(BaseBow bow)
    {
        if (Same(_drawing, bow) && !bow.isCharging())
            EndDraw(bow);
    }

    internal void SkillInterrupted(OldSkill skill)
    {
        StopHeld(skill);
        if (_drawing != null && Same(_drawingSkill, skill) && !skill.isCharging())
            EndDraw(_drawing);
    }

    internal void Shot(Weapon weapon)
    {
        if (Fired || ExecutingBow == null)
            return;
        if (Same(ExecutingBow, weapon) ||
            (Traits(ExecutingBow).Bow == BowKind.FrostOffhand && LocalHero(weapon.owner) &&
             !KingWeaponSupport.IsKingWeapon(weapon) && Traits(weapon).Bow == BowKind.FrostMain))
            Fired = true;
    }

    internal void EndExecute(BaseBow bow, bool fired)
    {
        EndDraw(bow);
        if (fired && WantsVibration)
            _vibration.Released();
    }

    private WeaponFeedback Traits(Weapon weapon)
    {
        if (_weaponFeedback.TryGetValue(weapon, out var cached))
            return cached;
        var id = weapon.itemInf?.id?.ToString();
        var bow = id switch
        {
            "FrostCrossBow" => BowKind.FrostMain,
            "FrostCrossBowOffHand" => BowKind.FrostOffhand,
            "StartBow" or "DualBow" or "InfiniteBow" or "LongBow" or "CloseCombatBow" or "FrostBow" or "MarkBow" or
            "HeavyBow" or "MagicBow" or "CrossBow" or "ExplosiveCrossBow" or "MultiCrossBow" or "MultiCrossBowOffHand" or
            "FastBow" or "SonicCrossbow" or "PreciseBow" => BowKind.Bow,
            _ => BowKind.None,
        };
        var item = weapon.item;
        var weight = item?.hasTag("HeavyWeapon".AsHaxeString()) == true ? HitWeight.Heavy :
            item?.hasTag("RapidFire".AsHaxeString()) == true || weapon.get_curSkillInf()?.charge is > 0 and <= 0.15 ? HitWeight.Fast : HitWeight.Ordinary;
        // Weapons shared across a run (including short-lived or backpack weapons) need bounded retention.
        if (_weaponFeedback.Count == 8)
            _weaponFeedback.Clear();
        _weaponFeedback.Add(weapon, new WeaponFeedback(weight, bow));
        return new WeaponFeedback(weight, bow);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool Same(HaxeObject? a, HaxeObject? b) =>
        a != null && b != null && (ReferenceEquals(a, b) || a.HashlinkPointer != 0 && a.HashlinkPointer == b.HashlinkPointer);

    private readonly record struct ActiveSlot(int Action, int Position, OldSkill? Skill, InventItem? Item, bool NoUse, bool MovesHero);
    private enum BowKind : byte { None, Bow, FrostMain, FrostOffhand }
    private readonly record struct WeaponFeedback(HitWeight Weight, BowKind Bow);
}
