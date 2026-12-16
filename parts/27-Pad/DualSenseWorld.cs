// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.en;
using dc.en.inter;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using DeadCellsMultiplayerMod.Interaction;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback
{
    internal MotionSession? WorldOwner(Entity source, Hero actor) =>
        !InteractionSync.InRemoteHapticAction && LocalFeedbackActor(actor) &&
        _output?.DoorCandidate is { } owner && Same(source._level, _level) ? owner : null;

    // These are two immutable GetGlobal strings, not instance names. Only reuse
    // an exact wrapper, never an address. Forget both when the world is suspended.
    private dc.String? _portalKey, _chestKey;
    internal bool MatchesWorldPath(dc.String path, CatalogueCue cue)
    {
        if (path == null) return false;
        ref var known = ref (cue == CatalogueCue.Teleport ? ref _portalKey : ref _chestKey);
        if (ReferenceEquals(path, known)) return true;
        string expected = cue == CatalogueCue.Teleport ? "sfx/inter/portal_use1.wav" : "sfx/inter/chest_open1.wav";
        Span<char> name = stackalloc char[25];
        if (Name(path, name) != expected.Length || !name[..expected.Length].SequenceEqual(expected)) return false;
        known = path;
        return true;
    }

    internal void FinishUse(Entity source, in DualSenseHooks.DoorContact use)
    {
        var owner = use.Owner!;
        if (owner.Epoch != use.Epoch || InteractionSync.InRemoteHapticAction) return;
        // The deferred chest channel repeats these checks at admission in CommitSound.
        if (_hero == null || !LocalFeedbackActor(_hero) || _hero.life <= 0 || _movementOptions?.gamepadRumble != true) return;
        if (use.Requested && use.Sound == null) return;
        if (use.Cue == CatalogueCue.Chest && use.Requested)
        {
            if (use.Event != null)
                QueueSound(use.Event, use.Sound!, owner, null, 0, use.Pan, 1, SoundFamily.Chest, use.Cue, use.Epoch);
            return;
        }
        CheckMovementConnection();
        if (_output?.ActionSession(use.Cue) != owner) return;
        SoundClip? clip = null;
        if (use.Sound != null)
        {
            // Both teleport cinematics play the entry sound synchronously on the UI channel.
            // There is no LevelAudio event to wait for here.
            clip = FindActionClip(owner, use.Sound, SoundFamily.Teleport, use.Cue);
            CountClip(clip, SoundFamily.Teleport);
        }
        owner.Action(use.Cue, use.Cue == CatalogueCue.Chest ? SourcePan(source) : 0, 1, clip, expectedEpoch: use.Epoch);
    }
}

internal static partial class DualSenseHooks
{
    // Independent from doors: chest loot and cinematic logic can nest other callbacks.
    [ThreadStatic] private static DoorContact s_use;

    private static void AroundTeleport(Hook_Teleport.orig_startTeleport orig, Teleport portal, Hero hero, Entity to)
    {
        var previous = s_use;
        s_use = default;
        var f = Active;
        try
        {
            if (to != null && f != null)
                try
                {
                    if (f.WorldOwner(portal, hero) is { } owner)
                        s_use = new() { Owner = owner, Epoch = owner.Epoch, Cue = CatalogueCue.Teleport };
                }
                catch (Exception ex) { f.Fault(ex); }
            orig(portal, hero, to);
            if (s_use.Owner != null && f != null)
                try { f.FinishUse(portal, in s_use); }
                catch (Exception ex) { f.Fault(ex); }
        }
        finally { s_use = previous; }
    }

    private static void AroundChest(Hook_TreasureChest.orig_open orig, TreasureChest chest, Hero actor)
    {
        var previous = s_use;
        s_use = default;
        var f = Active;
        try
        {
            if (f != null)
                try
                {
                    if (!chest.isOpen && f.WorldOwner(chest, actor) is { } owner)
                        s_use = new() { Owner = owner, Epoch = owner.Epoch, Cue = CatalogueCue.Chest };
                }
                catch (Exception ex) { f.Fault(ex); }
            orig(chest, actor);
            if (s_use.Owner != null && f != null)
                try { if (chest.isOpen) f.FinishUse(chest, in s_use); }
                catch (Exception ex) { f.Fault(ex); }
        }
        finally { s_use = previous; }
    }

    private static void ObserveUseResource(dc.String path, Resource resource)
    {
        ref var use = ref s_use;
        if (use.Owner is { Route: MotionRoute.Hd, Sound.Enabled: true } &&
            !use.Requested && Active is { } f && f.MatchesWorldPath(path, use.Cue))
        {
            use.Requested = true;
            use.BreakResource = resource;
        }
    }

    private static void ObserveChest(DualSenseFeedback feedback, LevelAudio audio, Sound sound, Event? ev, double x, double? volume)
    {
        ref var use = ref s_use;
        if (use.Cue != CatalogueCue.Chest || !DualSenseFeedback.Same(use.BreakResource, sound)) return;
        use.Sound = sound;
        use.Event = (volume ?? 1) > 0 && feedback.CurrentSoundLevel(audio) ? ev : null;
        use.Pan = feedback.DoorPan(x);
    }

    private static void ObservePortal(Sound sound, Channel channel, bool? loop, double? volume, ChannelGroup group)
    {
        if (channel != null && loop != true && (volume ?? 1) > 0 && group != null && !group.mute && group.volume > 0 &&
            DualSenseFeedback.Same(s_use.BreakResource, sound)) s_use.Sound = sound;
    }
}
