// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.hxd.fmt.pak;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.level._LevelAudio;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;
using Level = dc.pr.Level;
using Math = System.Math;

internal sealed partial class DualSenseFeedback
{
    internal MotionSession? BodyCandidate => _output?.MovementCandidate;
    internal bool CurrentSoundLevel(LevelAudio? level) => Same(_soundLevel, level);

    internal bool InstallSound => _output?.SoundHooks == true;
    internal bool InstallMarkers => InstallSound || _output?.WorldEnabled == true;
    internal bool InstallSoundMarkers => InstallSound || _output?.SceneMarkers == true;
    internal MotionSession? SoundOwner => _output?.AudioOwner;
    private readonly PendingSound[] _pendingSounds = new PendingSound[32];
    private readonly PendingSound[] _pendingActions = new PendingSound[16];
    private int _pendingCount, _pendingActionCount;
    internal LevelAudio? Committing;
    internal PendingSound Nominee, PairedFoot;
    internal struct PendingSound
    {
        internal Event Event;
        internal Sound Sound;
        internal MotionSession Owner;
        internal SoundClip? Clip;
        internal SoundFamily Family;
        internal long Stamp;
        internal int Epoch, Ride, Pickup, Episode;
        internal double Height;
        internal float Pan, Gain;
        internal ChannelGroup Group;
        internal CatalogueCue Action;
    }

    private static long ResourceKey(PakEntry entry)
    {
        var file = entry.file;
        return file == null ? 0 : (long)(uint)file.dataPosition << 32 | (uint)file.checksum;
    }

    // Borrow game resources weakly. A reused native address or managed hash collision
    // must pass managed reference identity before it can hit this lookup.
    private const int FastTags = 128;
    // Three jumps, three rolls and two ledge sounds in SoundCatalog.MatchAction.
    // Keep one weak identity per movement file as well as the shared fast tag.
    private const int MovementTags = 8;
    private readonly WeakReference<Sound>[] _sounds = MakeSoundRefs();
    private readonly long[] _soundKeys = new long[FastTags + MovementTags];
    private readonly SoundFamily[] _soundFamilies = new SoundFamily[FastTags];
    private readonly CatalogueCue[] _materials = new CatalogueCue[FastTags];
    private LevelAudio? _soundLevel;
    private readonly WeakReference<Level> _coverageLevel = new(null!);
    private bool _coverageActive;
    private int _levelNumber, _captured, _fallback, _silent;
    private int _soundThread;
    private double _heroX, _heroY, _invHalfWidth, _invHalfHeight;
    private static WeakReference<Sound>[] MakeSoundRefs()
    {
        var table = new WeakReference<Sound>[FastTags + MovementTags];
        for (int i=0; i<table.Length; i++) table[i] = new(null!);
        return table;
    }

    private long SoundKey(Sound sound, out SoundFamily family, long deadline = long.MaxValue)
    {
        int slot = RuntimeHelpers.GetHashCode(sound) & (FastTags - 1);
        if (_sounds[slot].TryGetTarget(out var known) && ReferenceEquals(sound, known))
        {
            family = _soundFamilies[slot];
            return _soundKeys[slot];
        }
        family = SoundFamily.None;
        // The metadata graph is also made of independently locked references.
        // Never start the next traversal after the callback's deadline expired.
        if (sound.entry is not PakEntry entry || Expired(deadline)) return 0;
        long key = ResourceKey(entry);
        if (key != 0 && !Expired(deadline) && entry.parent is { } dir && !Expired(deadline) &&
            dir.parent is { } root && !Expired(deadline))
        {
            Span<char> a = stackalloc char[4], b = stackalloc char[8], c = stackalloc char[96];
            var rootName = a[..Name(root.name, a)];
            if (Expired(deadline)) return 0;
            var folder = b[..Name(dir.name, b)];
            if (Expired(deadline)) return 0;
            var leaf = c[..Name(entry.name, c)];
            family = SoundCatalog.Match(rootName, folder, leaf);
            if (family == SoundFamily.None) family = SoundCatalog.MatchAction(rootName, folder, leaf);
            if (family != SoundFamily.None)
                _materials[slot] = family == SoundFamily.Step ? SoundCatalog.StepMaterial(leaf) :
                    family == SoundFamily.Climb ? SoundCatalog.ClimbMaterial(leaf) : 0;
        }
        if (family != SoundFamily.None)
        {
            _sounds[slot].SetTarget(sound);
            _soundFamilies[slot] = family;
            _soundKeys[slot] = key;
            if (family == SoundFamily.Scroll) _scrollKey = key;
            if (family is SoundFamily.Jump or SoundFamily.Roll or SoundFamily.Ledge)
            {
                for (int i = FastTags; i < _soundKeys.Length; i++)
                {
                    if (_soundKeys[i] != 0 && _soundKeys[i] != key) continue;
                    _sounds[i].SetTarget(sound);
                    _soundKeys[i] = key;
                    break;
                }
            }
        }
        return key;
    }

    private static bool Expired(long deadline) => deadline != long.MaxValue && Stopwatch.GetTimestamp() >= deadline;

    internal bool Whitelisted(SoundBank bank, Sound? sound, SoundFamily expected, out SoundClip? clip)
    {
        clip = null;
        if (sound == null) return false;
        long key = SoundKey(sound, out var family);
        if (family != expected) return false;
        clip = bank.Find(key);
        if (clip?.Family != expected) clip = null;
        return true;
    }

    internal void EndCoverage()
    {
        if (!_coverageActive) return;
        _output?.ReportClipCoverage(_levelNumber, _captured, _fallback, _silent);
        _coverageLevel.SetTarget(null!);
        _coverageActive = false;
        _captured = _fallback = _silent = 0;
    }

    private void ObserveCoverageLevel(Level level)
    {
        if (_coverageActive && _coverageLevel.TryGetTarget(out var prior) && Same(prior, level)) return;
        EndCoverage();
        _coverageLevel.SetTarget(level);
        _coverageActive = true;
        _levelNumber++;
    }

    private void CountClip(SoundClip? clip, SoundFamily family)
    {
        if (clip != null) _captured++;
        else if (family == SoundFamily.Explosion) _silent++;
        else _fallback++;
    }

    internal void UpdateSoundView()
    {
        _soundThread = Environment.CurrentManagedThreadId;
        _soundLevel = null;
        _invHalfWidth = _invHalfHeight = 0;
        if (SoundOwner == null || _hero == null || _level?.viewport is not { } view) return;
        int w = view.wid, h = view.hei;
        if (w <= 0 || h <= 0) return;
        _soundLevel = _level.lAudio;
        _heroX = (_hero.cx + _hero.xr) * 24;
        _heroY = (_hero.cy + _hero.yr) * 24;
        _invHalfWidth = 2d / w;
        _invHalfHeight = 2d / h;
    }

    // PakEntry's constructor assigns File.name directly. Use three bounded path components
    // without forming strings or calling the recursive native get_path on a gameplay callback.
    private static int Name(dc.String? name, Span<char> destination)
    {
        if (name == null) return 0;
        int n = name.length;
        if (n < 1 || n > destination.Length) return 0;
        nint address = name.bytes;
        if (address == 0) return 0;
        // A wide read covers four UTF-16 code units. The final zero to three use exact-width reads.
        int i = 0;
        for (; i + 4 <= n; i += 4)
        {
            long word = Marshal.ReadInt64(address, i * 2);
            destination[i] = (char)word;
            destination[i + 1] = (char)(word >> 16);
            destination[i + 2] = (char)(word >> 32);
            destination[i + 3] = (char)(word >> 48);
        }
        for (; i < n; i++) destination[i] = (char)Marshal.ReadInt16(address, i * 2);
        return n;
    }

    internal void Capture(Manager manager, dc.hxd.snd.Buffer buffer)
    {
        if (_soundThread != Environment.CurrentManagedThreadId || buffer == null ||
            SoundOwner is not { Sound.Enabled: true, Bank: { Available: true } bank } m) return;
        // A game-owned reference getter may wait while its managed wrapper is being updated.
        // Include that first read in the deadline and stop before touching any more resources after a timeout.
        long firstReadDeadline = SoundBank.CopyDeadline();
        if (buffer.sound is not { } sound) return;
        long deadline = SoundBank.RemainingUploadDeadline(firstReadDeadline);
        if (deadline == 0) return;
        long key = SoundKey(sound, out var family, deadline);
        if (!m.Sound.Allows(family) || bank.Find(key) != null || Expired(deadline) ||
            manager.cachedBytes is not { } bytes || Expired(deadline) ||
            manager.targetFormat is not { } format || Expired(deadline)) return;
        int channels = manager.targetChannels, rate = buffer.sampleRate, type = (int)format.Index;
        if (type is < 0 or > 2 || channels is < 1 or > 2) return;
        long size = (long)buffer.samples * channels * (1 << type);
        // Preserve the calibrated C2 fallback for an incomplete PCM buffer.
        int capacity = bytes.length;
        if (size > capacity)
        {
            if (family == SoundFamily.Step) _materials[RuntimeHelpers.GetHashCode(sound) & (FastTags-1)] = 0;
            return;
        }
        if (size > 0 && size <= int.MaxValue) bank.Capture(key, family, bytes.b, (int)size, capacity, type, channels, rate, deadline);
    }

    internal float SourcePan(Entity? source)
    {
        if (source == null || _invHalfWidth <= 0) return 0;
        double dx = ((source.cx + source.xr) * 24 - _heroX) * _invHalfWidth;
        return double.IsFinite(dx) ? (float)Math.Clamp(dx, -1, 1) : 0;
    }

    internal bool ExplosionSource(LevelAudio level, Grenade grenade, Sound sound, double x, double y, out float pan, out float gain)
    {
        pan = gain = 0;
        if (_invHalfWidth == 0 || _output?.EnvironmentSounds != true || _downed || _hero == null ||
            MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext ||
            !Same(level, _soundLevel) || !grenade.isOnScreen || !Same(grenade.explodeSound, sound)) return false;
        var emitter = grenade.parent;
        if (!Same(emitter, _hero) && !(emitter is dc.en.Mob && emitter is not GhostKing)) return false;
        double dx = (x - _heroX) * _invHalfWidth;
        double dy = (y - _heroY) * _invHalfHeight;
        double q = 1 - Math.Sqrt(dx * dx + dy * dy);
        if (!(q > 0) || !double.IsFinite(q)) return false;
        pan = (float)Math.Clamp(dx, -1, 1); gain = (float)(q * q);
        return true;
    }

    internal void QueueSound(Event ev, Sound sound, MotionSession owner, SoundClip? clip, double height, float pan, float gain,
        SoundFamily family = SoundFamily.Explosion, CatalogueCue action = default, int? expectedEpoch = null, int ride = 0, int pickup = 0, int episode = 0)
    {
        var records = action == CatalogueCue.None ? _pendingSounds : _pendingActions;
        ref var count = ref (action == CatalogueCue.None ? ref _pendingCount : ref _pendingActionCount);
        if (count == records.Length) return;
        records[count++] = new() { Event = ev, Sound = sound, Owner = owner, Epoch = expectedEpoch ?? owner.Epoch,
            Family = clip?.Family ?? family, Stamp = owner.Now, Clip = clip, Height = height, Pan = pan, Gain = gain, Action = action, Ride = ride, Pickup = pickup, Episode = episode };
    }

    internal bool HasPending(LevelAudio level) => ((_pendingCount | _pendingActionCount) != 0 ||
        _ride.LoopEvent != null || _ride.StartEvent != null) && Same(_soundLevel, level);
    internal void EndSoundBatch()
    {
        System.Array.Clear(_pendingSounds, 0, _pendingCount);
        System.Array.Clear(_pendingActions, 0, _pendingActionCount);
        _pendingCount = _pendingActionCount = 0;
        if (_ride.Arrived) _ride = default; // A rejected stop is consumed with this batch.
        _ride.StartEvent = _ride.LoopEvent = null;
        _ride.StartSound = _ride.LoopSound = null;
        Committing = null;
        Nominee = PairedFoot = default;
    }

    internal void Nominate(LevelAudio level, Event ev, ChannelGroup group)
    {
        Nominee = PairedFoot = default;
        if (Committing == null || !Same(Committing, level)) return;
        if ((_ride.LoopEvent != null || _ride.StartEvent != null) && NominateLift(ev, group)) return;
        for (int i = 0; i < _pendingCount; i++)
        {
            ref var item = ref _pendingSounds[i];
            if (item.Event == null || !Same(item.Event, ev)) continue;
            if (!(ev.volume > 0)) return;
            // A batched channel may represent both local feet. Require independently
            // attributed contacts for every member before using that channel.
            if (ev.target == null && ev.holdCond == null && ev.next is { } next && EqualGroup(ev.group, next.group))
            {
                if (item.Family != SoundFamily.Step || next.next is { } third && EqualGroup(next.group, third.group)) return;
                for (int j = 0; j < _pendingCount; j++)
                {
                    ref var other = ref _pendingSounds[j];
                    if (j == i || other.Family != SoundFamily.Step || other.Owner != item.Owner ||
                        other.Epoch != item.Epoch || !Same(other.Event, next)) continue;
                    PairedFoot = other;
                    other = default;
                    break;
                }
                if (PairedFoot.Owner == null) return; // A partner or unknown member makes the group ambiguous.
            }
            Nominee = item;
            Nominee.Group = group;
            item = default;
            return;
        }
        for (int i = 0; i < _pendingActionCount; i++)
        {
            ref var item = ref _pendingActions[i];
            if (item.Event == null || !Same(item.Event, ev)) continue;
            // The chosen coin or stomp already has its own local credit/contact.
            // One representative sound is enough for the native batch. Never
            // promote another member whose own event did not pass attribution.
            if (!(ev.volume > 0) || item.Action is not (CatalogueCue.Gold or CatalogueCue.Stomp or CatalogueCue.EnemyBlock) &&
                ev.target == null && ev.holdCond == null && ev.next is { } next && EqualGroup(ev.group, next.group))
                return;
            Nominee = item; Nominee.Group = group; item = default; return;
        }
    }

    private static bool EqualGroup(dc.String? a, dc.String? b)
    {
        if (a == null || b == null) return a == b;
        if (ReferenceEquals(a, b) || a.bytes == b.bytes) return true;
        int n = a.length;
        if (n != b.length) return false;
        if (n > 96) return true;
        nint ap = a.bytes, bp = b.bytes;
        for (int i = 0; i < n; i++) if (Marshal.ReadInt16(ap, 2*i) != Marshal.ReadInt16(bp, 2*i)) return false;
        return true;
    }

    private CatalogueCue Material(Sound resource, SoundFamily family)
    {
        int slot = RuntimeHelpers.GetHashCode(resource) & (FastTags-1);
        return _soundFamilies[slot] == family && _sounds[slot].TryGetTarget(out var known) &&
            ReferenceEquals(known,resource) ? _materials[slot] : 0;
    }

    private SoundClip? ActionClip(in PendingSound item) =>
        item.Clip ?? FindActionClip(item.Owner, item.Sound, item.Family, item.Action);

    private SoundClip? FindActionClip(MotionSession owner, Sound sound, SoundFamily expected, CatalogueCue cue)
    {
        // fillSoundBuffer classified the exact game-owned resource. A truly cold
        // action uses synthesis. Never parse a path or convert PCM here.
        int slot = RuntimeHelpers.GetHashCode(sound) & (FastTags - 1);
        SoundClip? clip = null;
        var family = _soundFamilies[slot];
        bool matched = family == expected || (cue is CatalogueCue.DoorOpen or CatalogueCue.DoorKick &&
            family is SoundFamily.DoorKick or SoundFamily.DoorOpen);
        if (matched && _sounds[slot].TryGetTarget(out var known) && ReferenceEquals(known, sound))
            clip = owner.Bank?.Find(_soundKeys[slot]);
        if (clip?.Family != family) clip = null;
        // Movement has no native metadata reads at playback, even after a
        // hash collision. Same-family variants must not borrow each other's clip.
        if (clip == null && cue < CatalogueCue.DoorOpen)
        {
            for (int i = FastTags; i < _soundKeys.Length && _soundKeys[i] != 0; i++)
            {
                if (!_sounds[i].TryGetTarget(out var saved) || !ReferenceEquals(saved, sound)) continue;
                clip = owner.Bank?.Find(_soundKeys[i]);
                return clip?.Family == expected ? clip : null;
            }
            return null;
        }
        if (clip == null && sound.entry is PakEntry entry)
        {
            // A direct-map collision evicts only the fast tag. The sealed clip is still in the bank.
            clip = owner.Bank?.Find(ResourceKey(entry));
            if (cue is CatalogueCue.DoorOpen or CatalogueCue.DoorKick
                ? clip?.Family is not (SoundFamily.DoorOpen or SoundFamily.DoorKick) : clip?.Family != expected) clip = null;
        }
        return clip;
    }

    internal void CommitSound(in PendingSound item, bool playedSound = true)
    {
        // An admitted chain only selects a timbre. The passenger tick owns every
        // actual pulse, with the live actor, controller, focus and option checks.
        if (item.Action == CatalogueCue.LiftChain)
        {
            if (DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction ||
                MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext) return;
            var chain = ActionClip(in item);
            if (AdmitLift(in item, chain)) CountClip(chain, item.Family);
            return;
        }
        CheckMovementConnection();
        if (_downed || !_motorEnabled || _movementOptions?.gamepadRumble != true || item.Owner.Epoch != item.Epoch ||
            item.Owner.Route != MotionRoute.Hd || MobsSynchronization.IsHapticHitReplay || KingWeaponSupport.IsInKingContext) return;
        // Movement() checks the category, preview, selected generation and foreground in one admission.
        if (item.Owner != (item.Action == CatalogueCue.None ? _output?.FeedbackSession() : _output?.ActionSession(item.Action))) return;
        if (item.Action != CatalogueCue.None)
        {
            if (item.Action is CatalogueCue.Splat or CatalogueCue.Alive)
            {
                if (IntroActive() && item.Episode == _introGeneration)
                    item.Owner.Action(item.Action,0,1,ActionClip(in item),item.Stamp,item.Epoch);
                return;
            }
            if (DeadCellsMultiplayerMod.Interaction.InteractionSync.InRemoteHapticAction || _hero == null || _hero.life <= 0) return;
            var clip = ActionClip(in item);
            if (item.Ride != 0)
            {
                if (AdmitLift(in item, clip)) CountClip(clip, item.Family);
                return;
            }
            if (playedSound) CountClip(clip, item.Family);
            if (item.Action == CatalogueCue.Flask)
            {
                Drink(item.Owner,item.Epoch,item.Episode,item.Stamp,clip);
                return;
            }
            if (item.Pickup != 0)
            {
                Credit(item.Pickup, item.Owner, item.Epoch, item.Action, clip, 1);
                return;
            }
            var cue = item.Action;
            if (cue == CatalogueCue.Climb && clip == null)
            {
                var material = Material(item.Sound,SoundFamily.Climb);
                if (material != 0) cue = material;
            }
            item.Owner.Action(cue, item.Pan, item.Gain, clip, item.Stamp, item.Epoch);
            return;
        }
        if (playedSound) CountClip(item.Clip, item.Family);
        switch (item.Family)
        {
            case SoundFamily.Step:
                item.Owner.Step(item.Clip,item.Stamp,item.Clip == null ? Material(item.Sound,SoundFamily.Step) : 0);
                break;
            case SoundFamily.Land: item.Owner.Land(item.Height, item.Clip, item.Stamp); break;
            case SoundFamily.Explosion when item.Clip != null: item.Owner.Explosion(item.Clip, item.Pan, item.Gain, item.Stamp); break;
        }
    }
}

internal static partial class DualSenseHooks
{
    // Actor scopes have dynamic extent. Nested local/remote actions restore the outer scope even on an exception.
    [ThreadStatic] private static ContactScope s_contact;
    [ThreadStatic] private static Grenade? s_grenade;
    internal struct ContactScope { internal SoundFamily Family; internal Sound? Sound; internal Event? Event; internal LevelAudio? Level; internal MotionSession? Owner; internal int Epoch, Before; }

    private static void AfterFill(Hook_Manager.orig_fillSoundBuffer orig, Manager self, dc.hxd.snd.Buffer buffer,
        dc.hxd.snd.Data data, Ref<bool> mono)
    {
        orig(self, buffer, data, mono);
        var f = Active;
        if (f == null) return;
        try { f.Capture(self, buffer); } catch (Exception ex) { f.Fault(ex); }
    }

    private static Event AfterSoundRequest(Hook_LevelAudio.orig_playEvent orig, LevelAudio self, Sound sound,
        double? volume, double? pitch, dc.String group)
    {
        var e = orig(self, sound, volume, pitch, group);
        if (s_introTick != null && e != null && (volume ?? 1) > 0 && Active is { } intro)
            try { intro.IntroSound(s_introTick,self,sound,e); }
            catch (Exception ex) { intro.Fault(ex); }
        if (s_holding && e != null && (volume ?? 1) > 0) s_holdSound = sound;
        if (e != null && !s_foreignBell && (volume ?? 1) > 0 && Active is { } scene &&
            (s_clockScene != null || scene.PendingThunder))
            try { scene.SceneSound(self,sound,e,s_clockScene); }
            catch (Exception ex) { scene.Fault(ex); }
        if (Active is { InPickup: true } f)
            try { f.PickupRequest(self, sound, e, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_contact.Family != SoundFamily.None && s_contact.Event == null && e != null && (volume ?? 1) > 0)
        {
            s_contact.Level = self;
            s_contact.Sound = sound;
            s_contact.Event = e;
        }
        return e!;
    }

    private static void AroundGrenade(Hook_Grenade.orig_fixedUpdate orig, Grenade self)
    {
        var old = s_grenade;
        s_grenade = self;
        try { orig(self); } finally { s_grenade = old; }
    }

    private static Event AfterWorldSound(Hook_LevelAudio.orig_playEventAt orig, LevelAudio self, Sound sound,
        double x, double y, double? volume, double? pitch, dc.String group)
    {
        var e = orig(self, sound, x, y, volume, pitch, group);
        var f = Active;
        if (s_stomp.Owner != null && f != null)
            try { f.StompRequest(ref s_stomp, self, sound, e, x, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_guard.Owner != null && f != null)
            try { f.StompRequest(ref s_guard, self, sound, e, x, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_trap.Owner != null && f != null)
            try { f.StompRequest(ref s_trap, self, sound, e, x, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_bankRide != 0 && f != null && e != null && (volume ?? 1) > 0)
            try { f.BankBell(s_bankRide,self,sound); }
            catch (Exception ex) { f.Fault(ex); }
        int ride = s_liftRequest;
        if (ride != 0 && f != null)
            try { f.LiftPoint(ride, self, sound, e, x, y, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_use.Cue == CatalogueCue.Chest && f != null)
            try { ObserveChest(f, self, sound, e, x, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (s_door.Owner != null && f != null)
            try { ObserveDoorSound(ref s_door, f, self, sound, e, x, volume); }
            catch (Exception ex) { f.Fault(ex); }
        if (e == null || s_grenade == null || !(volume.GetValueOrDefault(1) > 0) || f == null) return e!;
        try
        {
            if (f.SoundOwner is { Sound.Enabled: true, Sound.Explosions: true, Bank: not null } m &&
                f.ExplosionSource(self, s_grenade, sound, x, y, out float pan, out float gain))
                f.QueueSound(e, sound, m, null, 0, pan, gain);
        }
        catch (Exception ex) { f.Fault(ex); }
        return e;
    }

    private static void AroundSoundBatch(Hook_LevelAudio.orig_postUpdate orig, LevelAudio self)
    {
        var f = Active;
        if (f == null || !f.HasPending(self)) { orig(self); return; }
        f.Committing = self;
        try { orig(self); } finally { f.EndSoundBatch(); }
    }

    private static ChannelGroup AfterGroup(Hook_LevelAudio.orig_getSfxChannelGroup orig, LevelAudio self, Event ev)
    {
        var group = orig(self, ev);
        var f = Active;
        if (f?.Committing != null)
            try { f.Nominate(self, ev, group); } catch (Exception ex) { f.Fault(ex); }
        return group;
    }

    private static bool AfterAdmission(Hook_LevelAudio.orig_canPlaySfxOn orig, LevelAudio self, ChannelGroup group)
    {
        bool ok = orig(self, group);
        if (Active is { } f && f.Nominee.Owner is { } owner)
        {
            if (!ok || !DualSenseFeedback.Same(f.Nominee.Group, group) || group.mute || !(group.volume > 0))
                f.Nominee = default;
            else if (f.Nominee.Clip == null && f.Nominee.Action == CatalogueCue.None)
            {
                // A normal upload can finish between request and admission. An uncaptured
                // whitelisted grenade retains C2's silent fallback.
                try { if (!f.Whitelisted(owner.Bank!, f.Nominee.Sound, f.Nominee.Family, out f.Nominee.Clip)) f.Nominee = default; }
                catch (Exception ex) { f.Fault(ex); }
            }
        }
        return ok;
    }

    private static Channel AfterSoundPlay(Hook_Sound.orig_play orig, Sound sound, bool? loop, double? volume,
        ChannelGroup channelGroup, SoundGroup soundGroup)
    {
        var f = Active;
        if (f is { InPickup: true })
        {
            var pickup = orig(sound, loop, volume, channelGroup, soundGroup);
            try { f.PickupPlayed(sound, pickup, loop, volume, channelGroup); }
            catch (Exception ex) { f.Fault(ex); }
            return pickup;
        }
        if (s_use.Cue == CatalogueCue.Teleport && s_use.Requested)
        {
            var entry = orig(sound, loop, volume, channelGroup, soundGroup);
            try { ObservePortal(sound, entry, loop, volume, channelGroup); }
            catch (Exception ex) { f?.Fault(ex); }
            return entry;
        }
        if (f == null || f.Nominee.Owner == null) return orig(sound, loop, volume, channelGroup, soundGroup);
        var item = f.Nominee;
        f.Nominee = default;
        // A second record exists only for a paired local footstep. Keep its
        // copy and clearing off the much more frequent single-channel path.
        if (f.PairedFoot.Owner != null)
            return PlayPaired(f, in item, orig, sound, loop, volume, channelGroup, soundGroup);
        var channel = orig(sound, loop, volume, channelGroup, soundGroup);
        if (channel != null && (loop != true || item.Action == CatalogueCue.LiftChain) && (volume ?? 1) > 0)
            try
            {
                if (DualSenseFeedback.Same(item.Sound, sound) && DualSenseFeedback.Same(item.Group, channelGroup))
                    f.CommitSound(in item);
            }
            catch (Exception ex) { f.Fault(ex); }
        return channel!;
    }

    private static Channel PlayPaired(DualSenseFeedback f, in DualSenseFeedback.PendingSound item,
        Hook_Sound.orig_play orig, Sound sound, bool? loop, double? volume, ChannelGroup channelGroup, SoundGroup soundGroup)
    {
        var paired = f.PairedFoot;
        f.PairedFoot = default;
        var channel = orig(sound, loop, volume, channelGroup, soundGroup);
        if (channel != null && (loop != true || item.Action == CatalogueCue.LiftChain) && (volume ?? 1) > 0)
        {
            try
            {
                if (DualSenseFeedback.Same(item.Sound, sound) && DualSenseFeedback.Same(item.Group, channelGroup))
                {
                    f.CommitSound(in item);
                    f.CommitSound(in paired, playedSound: false);
                }
            }
            catch (Exception ex) { f.Fault(ex); }
        }
        return channel!;
    }
}
