// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod.Interaction;
using TwinCells.Modes.SharedLoot;
using TwinCells.Platform.Haptics;
using Event = dc.level._LevelAudio.Event;

internal sealed partial class DualSenseFeedback : ILocalPickupObserver
{
    // Game thread only. No game object goes into a motion ring. Native success,
    // a local SL5 commit and sound admission can arrive in different orders.
    private struct Grant
    {
        internal string? Id, Request, Lease;
        internal Entity? Actor;
        internal MotionSession? Owner;
        internal int Epoch, Token, Credits;
        internal CatalogueCue Cue;
        internal SoundClip? Clip;
    }

    private struct Pickup
    {
        internal MotionSession? Owner;
        internal CatalogueCue Cue;
        internal int Epoch, Token, Before, Combo;
        internal Sound? Sound;
        internal Event? Event;
        internal SoundClip? Clip;
        internal bool Requested;
    }

    private readonly Grant[] _grants = new Grant[LootWire.OutstandingClaims];
    private readonly Pickup[] _pickups = new Pickup[4];
    private int _grantCount, _serial, _depth;
    private Game? _pickupGame;
    private GameData? _wallet;
    private InventItem? _item;
    private int _itemUid;
    private Pickup _choice;
    private UpgradeShrine? _lastShrine;
    private int _shrineUid;
    private long _scrollKey;

    private void ResetPickups()
    {
        Array.Clear(_grants);
        _grantCount = 0;
        Array.Clear(_pickups);
        _choice = default;
        _item = null;
        _lastShrine = null;
        _pickupGame = null;
        _wallet = null;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private MotionSession? Candidate(Hero hero, CatalogueCue cue) =>
        !Faulted && !InteractionSync.InRemoteHapticAction && LocalFeedbackActor(hero)
            ? _output?.ActionCandidate(cue) : null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool Current(MotionSession owner, int epoch, CatalogueCue cue)
    {
        if (_hero == null || !LocalFeedbackActor(_hero) || _movementOptions?.gamepadRumble != true ||
            _hero.life <= 0 || InteractionSync.InRemoteHapticAction) return false;
        CheckMovementConnection();
        return _output?.ActionSession(cue) == owner && owner.Epoch == epoch;
    }

    void ILocalPickupObserver.Granted(Entity actor, Hero hero, in LootRecord grant)
    {
        if (Faulted || grant.Action != ClaimAction.PickUp) return;
        try
        {
            CatalogueCue cue = actor is GenericCell ? CatalogueCue.Cell :
                actor is ItemDrop ? CatalogueCue.Item : CatalogueCue.Gold;
            for (int i = 0; i < _grants.Length; i++)
            {
                ref var slot = ref _grants[i];
                if (slot.Id != null) continue;
                // Keep even an ineligible grant fenced until Release. An option
                // toggled mid-grant must not turn it into an ordinary pickup.
                var owner = _movementOptions?.gamepadRumble == true && hero.life > 0 ? Candidate(hero, cue) : null;
                slot = new() { Id = grant.Id, Request = grant.Request, Lease = grant.Lease, Actor = actor,
                    Cue = cue, Owner = owner, Epoch = owner?.Epoch ?? 0, Token = NextToken(i) };
                _grantCount++;
                return;
            }
        }
        catch (Exception ex) { Fault(ex); }
    }

    private int NextToken(int slot)
    {
        if (++_serial > int.MaxValue / _grants.Length - 1) _serial = 1;
        return _serial * _grants.Length + slot;
    }

    void ILocalPickupObserver.Confirmed(in LootRecord commit)
    {
        if (_grantCount == 0 || Faulted || commit.Action != ClaimAction.PickUp || commit.Op != LootOp.Commit) return;
        try
        {
            foreach (ref var slot in _grants.AsSpan())
            {
                if (slot.Id != commit.Id || slot.Request != commit.Request || slot.Lease != commit.Lease) continue;
                int token = slot.Token;
                slot.Token = 0; // consume before dispatch, including on overflow
                if (token == 0 || slot.Owner is not { } owner || !Current(owner, slot.Epoch, slot.Cue)) return;
                if (slot.Cue == CatalogueCue.Cell && slot.Credits != commit.Cells) return;
                if (slot.Credits > 0)
                    owner.Action(slot.Cue, 0, 1, slot.Clip, expectedEpoch: slot.Epoch, credits: slot.Credits);
                else if (slot.Cue == CatalogueCue.Item && _choice.Token == token)
                    _choice.Token = 0; // COMMIT inside onAfterPickItem, before our observer returns
                else if (slot.Cue == CatalogueCue.Gold)
                    for (int i = 0; i < _pendingActionCount; i++)
                        if (_pendingActions[i].Pickup == token) _pendingActions[i].Pickup = 0;
                return;
            }
        }
        catch (Exception ex) { Fault(ex); }
    }

    void ILocalPickupObserver.Released(string id)
    {
        if (_grantCount == 0) return;
        foreach (ref var slot in _grants.AsSpan())
        {
            if (slot.Id != id) continue;
            if (slot.Token != 0 && slot.Token == _choice.Token) { _choice = default; _item = null; }
            slot = default;
            _grantCount--;
            return;
        }
    }

    private int BoundGrant(Entity actor, MotionSession owner, int epoch)
    {
        if (_grantCount != 0)
            foreach (ref var slot in _grants.AsSpan())
                if (Same(slot.Actor, actor))
                    return slot.Owner == owner && slot.Epoch == epoch && slot.Token != 0 ? slot.Token : -1;
        return 0;
    }

    private void Credit(int token, MotionSession owner, int epoch, CatalogueCue cue, SoundClip? clip, int credits)
    {
        if (token == 0)
        {
            owner.Action(cue, 0, 1, clip, expectedEpoch: epoch, credits: credits);
            return;
        }
        ref var slot = ref _grants[token % _grants.Length];
        if (slot.Token != token || slot.Owner != owner || slot.Epoch != epoch || slot.Cue != cue) return;
        slot.Credits = credits;
        slot.Clip = clip;
    }

    // Observe independently of PAIR installation (a solo player can go straight
    // into the game). A deferred contact cannot pass the post-call delta test.
    // Partner cell awards use addCells directly and never open this scope.
    internal void BeginPickup(Entity actor, Hero hero, CatalogueCue cue)
    {
        if (++_depth > _pickups.Length) return;
        ref var p = ref _pickups[_depth - 1];
        p = default;
        try
        {
            if (Candidate(hero, cue) is not { } owner || !Same(actor._level, _level)) return;
            int epoch = owner.Epoch;
            int token = BoundGrant(actor, owner, epoch);
            if (token < 0) return;
            if (cue == CatalogueCue.Gold)
            {
                _wallet ??= _pickupGame?.data;
                if (_wallet == null) return;
                p.Before = _wallet.money;
                p.Combo = hero.goldCombo;
            }
            else if (cue == CatalogueCue.Cell) p.Before = hero.cells;
            p.Owner = owner;
            p.Epoch = epoch;
            p.Cue = cue;
            p.Token = token;
        }
        catch (Exception ex) { Fault(ex); }
    }

    internal void EndNumeric(bool completed)
    {
        if (--_depth >= _pickups.Length) return;
        ref var p = ref _pickups[_depth];
        try
        {
            if (!completed || p.Owner is not { } owner) return;
            if (p.Cue == CatalogueCue.Gold)
            {
                if (_wallet!.money <= p.Before && _hero!.goldCombo <= p.Combo) return;
                if (p.Requested)
                {
                    // Admission checks focus, category, life and option in CommitSound.
                    if (p.Event != null && owner.Epoch == p.Epoch && _hero != null && LocalFeedbackActor(_hero) &&
                        !InteractionSync.InRemoteHapticAction)
                        QueueSound(p.Event, p.Sound!, owner, null, 0, 0, 1, SoundFamily.Gold, p.Cue, p.Epoch, pickup: p.Token);
                    return;
                }
                if (Current(owner, p.Epoch, p.Cue)) Credit(p.Token, owner, p.Epoch, p.Cue, null, 1);
            }
            else if (Current(owner, p.Epoch, p.Cue))
            {
                int cells = _hero!.cells - p.Before;
                if (cells > 0 && (!p.Requested || p.Sound != null))
                    Credit(p.Token, owner, p.Epoch, p.Cue, p.Clip, cells);
            }
        }
        catch (Exception ex) { Fault(ex); }
        finally { p = default; }
    }

    // Only the accepted arm of closure #18933 executes applyItemPickEffect.
    // Its common tail calls onAfterPickItem even on cancellation.
    internal void EndEffect(InventItem item, bool completed)
    {
        if (--_depth >= _pickups.Length) return;
        ref var p = ref _pickups[_depth];
        try
        {
            if (!completed || p.Owner == null || item == null || p.Requested && p.Sound == null) return;
            _itemUid = item.__uid;
            _item = item;
            _choice = p;
        }
        catch (Exception ex) { Fault(ex); }
        finally { p = default; }
    }

    internal void FinishItem(Hero hero, InventItem item, bool completed)
    {
        if (_item == null || !LocalFeedbackActor(hero) || !Same(item, _item) || _itemUid != item.__uid) return;
        _item = null;
        var p = _choice;
        _choice = default;
        if (completed && Current(p.Owner!, p.Epoch, CatalogueCue.Item))
            Credit(p.Token, p.Owner!, p.Epoch, CatalogueCue.Item, p.Clip, 1);
    }

    internal bool InPickup => _depth is > 0 and <= 4;

    internal void PickupRequest(LevelAudio audio, Sound sound, Event? ev, double? volume)
    {
        ref var p = ref _pickups[_depth - 1];
        if (p.Cue != CatalogueCue.Gold || p.Requested || p.Owner is not { Route: MotionRoute.Hd, Sound.Enabled: true }) return;
        p.Requested = true;
        p.Sound = sound;
        if ((volume ?? 1) > 0 && CurrentSoundLevel(audio)) p.Event = ev;
    }

    internal void PickupPlayed(Sound sound, Channel? channel, bool? loop, double? volume, ChannelGroup group)
    {
        ref var p = ref _pickups[_depth - 1];
        if (p.Cue is not (CatalogueCue.Cell or CatalogueCue.Item) || p.Requested ||
            p.Owner is not { Route: MotionRoute.Hd, Sound.Enabled: true } owner) return;
        p.Requested = true;
        if (channel == null || loop == true || !((volume ?? 1) > 0) || group == null || group.mute || !(group.volume > 0)) return;
        var family = p.Cue == CatalogueCue.Cell ? SoundFamily.Cell : SoundFamily.Item;
        p.Sound = sound;
        p.Clip = FindActionClip(owner, sound, family, p.Cue);
        CountClip(p.Clip, family);
    }

    internal MotionSession? ScrollStart(UpgradeShrine shrine, Hero hero, out int uid)
    {
        uid = 0;
        if (Candidate(hero, CatalogueCue.Scroll) is not { } owner || _pickupGame == null ||
            _pickupGame.curCine != null || !Same(shrine._level, _level) || shrine.item == null) return null;
        uid = shrine.__uid;
        return _shrineUid == uid && Same(_lastShrine, shrine) ? null : owner;
    }

    internal void ScrollUsed(UpgradeShrine shrine, MotionSession owner, int epoch, int uid)
    {
        if (_pickupGame?.curCine is not (TierItemFound or TierItemFoundScoring or TwitchUpItemFound)) return;
        _lastShrine = shrine;
        _shrineUid = uid;
        if (!Current(owner, epoch, CatalogueCue.Scroll)) return;
        // The cinematic schedules pick_power after activation. Use its already
        // converted resource at the accepted edge, never at the later UI callback.
        SoundClip? clip = _scrollKey != 0 ? owner.Bank?.Find(_scrollKey) : null;
        owner.Action(CatalogueCue.Scroll, 0, 1, clip?.Family == SoundFamily.Scroll ? clip : null, expectedEpoch: epoch);
    }
}

internal static partial class DualSenseHooks
{
    private static void AroundGold(Hook_GoldOre.orig_pickUp orig, GoldOre ore, Hero hero)
    {
        var f = Active;
        f?.BeginPickup(ore, hero, CatalogueCue.Gold);
        bool completed = false;
        try { orig(ore, hero); completed = true; }
        finally { f?.EndNumeric(completed); }
    }

    private static void AroundCell(Hook_GenericCell.orig_pickUp orig, GenericCell cell, Hero hero)
    {
        var f = Active;
        f?.BeginPickup(cell, hero, CatalogueCue.Cell);
        bool completed = false;
        try { orig(cell, hero); completed = true; }
        finally { f?.EndNumeric(completed); }
    }

    private static void AroundGem(Hook_Gem.orig_pickUp orig, Gem gem, Hero hero)
    {
        var f = Active;
        f?.BeginPickup(gem, hero, CatalogueCue.Gold);
        bool completed = false;
        try { orig(gem, hero); completed = true; }
        finally { f?.EndNumeric(completed); }
    }

    private static void AroundItemEffect(Hook_Hero.orig_applyItemPickEffect orig, Hero hero, Entity source, InventItem item)
    {
        var f = Active;
        if (f == null || source is not ItemDrop || item == null) { orig(hero, source, item); return; }
        f.BeginPickup(source, hero, CatalogueCue.Item);
        bool completed = false;
        try { orig(hero, source, item); completed = true; }
        finally { f.EndEffect(item, completed); }
    }

    private static void AfterItemPickup(Hook_Hero.orig_onAfterPickItem orig, Hero hero, InventItem item)
    {
        bool completed = false;
        try { orig(hero, item); completed = true; }
        finally
        {
            if (Active is { } f)
                try { f.FinishItem(hero, item, completed); }
                catch (Exception ex) { f.Fault(ex); }
        }
    }

    private static void AroundScroll(Hook_UpgradeShrine.orig_onActivate orig, UpgradeShrine shrine, Hero hero, bool lp)
    {
        var f = Active;
        MotionSession? owner = null;
        int uid = 0;
        try { owner = f?.ScrollStart(shrine, hero, out uid); }
        catch (Exception ex) { f?.Fault(ex); }
        int epoch = owner?.Epoch ?? 0;
        orig(shrine, hero, lp);
        if (owner != null)
            try { f!.ScrollUsed(shrine, owner, epoch, uid); }
            catch (Exception ex) { f!.Fault(ex); }
    }
}
