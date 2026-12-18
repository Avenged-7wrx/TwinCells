// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using dc;
using dc.en;
using dc.en.inter;
using dc.hxd;
using dc.hxd.res;
using dc.level;
using dc.libs;
using dc.pr;
using dc.ui;
using DeadCellsMultiplayerMod;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.Difficulty;
using TwinCells.UI;

namespace TwinCells.CoopGuide;

internal sealed class CoopGuide : Npc
{
    private readonly Room _room;
    private readonly CoopGuideQueue _queue = new();
    private CoopGuidePart? _owner;
    private Saying? _bubble;
    private bool _greeted;
    private bool _speechDeckUnavailable;
    private CoopGuideCancelReason _teardownReason = CoopGuideCancelReason.Teardown;

    internal bool HasGuideVisuals { get; private set; }

    internal CoopGuide(Level level, Room room, CoopGuidePart owner)
        : base(level, new NpcId.Sign())
    {
        _room = room;
        _owner = owner;
    }

    public override void initGfx()
    {
        var owner = _owner;
        long start = Stopwatch.GetTimestamp();
        string stage = "base-gfx";
        try
        {
            base.initGfx();
            owner?.Stage(stage, true, "base.initGfx");

            stage = "atlas";
            var group = "architectIdle".AsHaxeString();
            var atlas = Assets.Class.lib?.get("atlas/architect.atlas".AsHaxeString());
            if (atlas?.groups?.exists(group) != true)
                throw new InvalidOperationException("atlas/architect.atlas lacks architectIdle");
            owner?.Stage(stage, true, "atlas/architect.atlas group=architectIdle");

            stage = "sprite";
            initSprite(atlas, group, null, null, null, null, null, null);
            var sprite = spr ?? throw new InvalidOperationException("initSprite left spr null");
            owner?.Stage(stage, true, "initSprite assigned spr");

            stage = "animation";
            var animation = sprite.get_anim() ?? throw new InvalidOperationException("get_anim returned null");
            animation.registerStateAnim(group, 0, 0.15, null, default(Ref<bool>), null);
            HasGuideVisuals = true;
            owner?.Stage(stage, true, "group=architectIdle speed=0.15");
            owner?.Log($"visuals group=architectIdle ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
        }
        catch (Exception error)
        {
            owner?.StageFailed(stage, error);
            throw;
        }
    }

    public override void initSpeechDeck()
    {
        if (_speechDeckUnavailable)
            return;

        var owner = _owner;
        long start = Stopwatch.GetTimestamp();
        string step = "create-deck";
        try
        {
            var deck = new RandDeck(null, Ref<int>.Null);
            step = "get-loader";
            var loader = Res.Class.get_loader() ?? throw new InvalidOperationException("resource loader is null");
            for (int i = 1; i <= 8; i++)
            {
                step = $"load-architect{i}";
                var resource = loader.loadCache($"sfx/npc/npc_speech_architect{i}.wav".AsHaxeString(), Sound.Class);
                if (resource is not Sound sound || sound.HashlinkPointer == IntPtr.Zero)
                    throw new InvalidOperationException($"loadCache did not return a live Sound ({resource?.GetType().FullName ?? "null"})");
                step = $"push-architect{i}";
                deck.push(sound, Ref<int>.Null);
            }

            step = "shuffle-and-set";
            deck.shuffle();
            speechSfxDeck = deck;
            owner?.Stage("speech-deck", true, "architect sounds=8");
            owner?.Log($"speech deck sounds=8 ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
        }
        catch (Exception error)
        {
            owner?.StageFailed("speech-deck", error, step);
            try
            {
                base.initSpeechDeck();
                owner?.Stage("speech-deck-fallback", true, "base.initSpeechDeck");
            }
            catch (Exception fallback)
            {
                _speechDeckUnavailable = true;
                owner?.StageFailed("speech-deck-fallback", fallback);
            }
        }
    }

    // Native registration calls shouldSave during the base constructor.
    public override bool shouldSave() => false;
    public override bool prepareSave() => false;

    public override bool canGreet(Hero hero)
    {
        if (_greeted)
            return false;
        try { return CanTalk(hero); }
        catch (Exception error) { InteractionFault("greet-check", error); return false; }
    }

    public override void onGreet(Hero hero)
    {
        try
        {
            if (_greeted || !CanTalk(hero))
                return;
            base.onGreet(hero);
            _owner?.Stage("greet", true, "base.onGreet");
            StartTalk("greet");
        }
        catch (Exception error) { SpeechFault("greet", error); }
    }

    // Inherit Npc.onFocus for the native Talk prompt.
    public override bool canBeActivated(Hero hero)
    {
        if (_owner is not { Running: true } || _queue.IsActive)
            return false;
        try { return base.canBeActivated(hero) && CanTalk(hero); }
        catch (Exception error) { InteractionFault("activate-check", error); return false; }
    }

    public override void onActivate(Hero by, bool lp)
    {
        try
        {
            if (!CanTalk(by) || (requireNoMobAround && by.inDanger()))
                return;

            h = by;
            _owner?.Stage("activate", true, "local hero accepted");
            StartTalk("talk");
        }
        catch (Exception error) { SpeechFault("activate", error); }
    }

    private bool CanTalk(Hero hero)
    {
        if (_owner is not { Running: true } owner || destroyed || _queue.IsActive)
            return false;

        var game = _level?.game;
        return game != null && !game.destroyed && CoopGuidePart.Same(game.hero, hero) &&
            ListenerStatus(game, hero) == CoopGuideCancelReason.None && owner.HasPartner;
    }

    private CoopGuideCancelReason ListenerStatus(Game game, Hero? hero)
    {
        if (hero == null || hero.destroyed || hero.life <= 0 || ModEntry.IsLocalPlayerDowned())
            return CoopGuideCancelReason.Downed;
        if (game.curCine != null)
            return CoopGuideCancelReason.Cinematic;
        if (!CoopGuidePart.Same(_level, hero._level) ||
            !CoopGuidePart.Same(_level.map.getRoomAt(hero.cx, hero.cy), _room))
            return CoopGuideCancelReason.RoomExit;

        int x = hero.cx - cx, y = hero.cy - cy;
        const int range = CoopGuideRules.ConversationRange;
        return x * x + y * y > range * range ? CoopGuideCancelReason.OutOfRange : CoopGuideCancelReason.None;
    }

    private void StartTalk(string source)
    {
        bool ru = GameLanguage.IsRussian();
        if (!_queue.Start(ru, CoopDifficultyHooks.Session.RunMode))
            return;

        var owner = _owner;
        owner?.Log($"start source={source} language={(ru ? "ru" : "en")} mode={(_queue.SharedLoot ? "shared" : "ordinary")}");
        ShowLine();

        if (!_greeted)
        {
            _greeted = true;
            greetDistance = -1;
        }
    }

    private void ShowLine()
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            var prior = lastSay;
            say(_queue.Text.AsHaxeString(), null, null, null);
            var bubble = lastSay;
            if (bubble == null || bubble.HashlinkPointer == IntPtr.Zero || bubble.destroyed ||
                CoopGuidePart.Same(prior, bubble))
                throw new InvalidOperationException("say did not assign a new live lastSay");
            _bubble = bubble;
        }
        catch (Exception error)
        {
            _owner?.StageFailed("say", error, $"id={_queue.LineId}");
            throw;
        }
        _owner?.Stage("say", true, $"lastSay assigned id={_queue.LineId}");
        _owner?.Log($"line shown id={_queue.LineId} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
        _owner?.LineShown(_queue.Slot);
    }

    internal void Tick(Game game)
    {
        if (destroyed || !_queue.IsActive)
            return;

        string stage = "bubble-listener";
        try
        {
            var reason = ListenerStatus(game, game.hero);
            if (reason != CoopGuideCancelReason.None)
            {
                Cancel(reason, true);
                return;
            }

            stage = "bubble-progress";
            var bubble = _bubble;
            var current = lastSay;
            if (bubble == null || (current != null && !CoopGuidePart.Same(bubble, current)))
            {
                _owner?.Stage(stage, false, "lastSay was replaced or the guide bubble is missing");
                Cancel(CoopGuideCancelReason.SpeechUnavailable, closeNative: false);
                return;
            }

            if (current != null && !bubble.destroyed)
            {
                int charCount = bubble.chars?.length ?? 0;
                double charId = bubble.charId;
                if (charCount <= 0 || !double.IsFinite(charId))
                    throw new InvalidOperationException("live Saying has no valid character progress");
                if (charId >= charCount - 1 && _queue.MarkFullyRevealed())
                {
                    _owner?.Stage(stage, true, $"full reveal id={_queue.LineId}");
                    _owner?.Log($"line revealed id={_queue.LineId}");
                    _owner?.LineRevealed(_queue.HighestFullyRevealed);
                }
                return;
            }

            stage = "bubble-advance";
            _owner?.Stage(stage, true, $"native close id={_queue.LineId}");
            _bubble = null;
            _queue.CompleteLine();
            if (_queue.IsActive)
                ShowLine();
            else
                _owner?.Log("complete");
        }
        catch (Exception error) { SpeechFault(stage, error); }
    }

    private void SpeechFault(string where, Exception error)
    {
        var owner = _owner;
        InteractionFault(where, error);
        try { Cancel(CoopGuideCancelReason.SpeechUnavailable, !destroyed); }
        catch (Exception cleanup) { owner?.Fault("close-say", cleanup); }
    }

    private void InteractionFault(string stage, Exception error)
    {
        _owner?.StageFailed(stage, error);
        _owner?.Fault(stage, error);
    }

    private void Cancel(CoopGuideCancelReason reason, bool closeNative)
    {
        var bubble = _bubble;
        _bubble = null;
        if (!_queue.Cancel(reason))
            return;
        _owner?.Log($"cancel reason={reason} revealed={_queue.HighestFullyRevealed}");
        if (!closeNative)
            return;

        try
        {
            // A different native speaker action may already have replaced our handle.
            if (CoopGuidePart.Same(lastSay, bubble))
            {
                closeSay();
                _owner?.Stage("close-say", true, $"reason={reason}");
            }
        }
        catch (Exception error)
        {
            _owner?.StageFailed("close-say", error);
            throw;
        }
    }

    public override void onReload()
    {
        var owner = _owner;
        try
        {
            Retire(CoopGuideCancelReason.Reload);
            owner?.Stage("reload", true, "runtime-only actor retired");
        }
        catch (Exception error)
        {
            owner?.StageFailed("reload", error);
            owner?.Fault("reload", error);
        }
    }

    internal void Retire(CoopGuideCancelReason reason)
    {
        var owner = _owner;
        _teardownReason = reason;
        bool removeNow;
        try { removeNow = !destroyed && _level is { destroyed: false }; }
        catch (Exception error)
        {
            owner?.StageFailed("retire", error, $"reason={reason}");
            removeNow = false;
        }
        try { Cancel(reason, removeNow); }
        finally
        {
            if (removeNow)
            {
                try
                {
                    destroy();
                    owner?.Stage("destroy", true, $"reason={reason}");
                }
                catch (Exception error)
                {
                    owner?.StageFailed("destroy", error, $"reason={reason}");
                    throw;
                }
            }
        }
    }

    public override void dispose()
    {
        var owner = _owner;
        try
        {
            Cancel(_teardownReason, false);
            owner?.Disposed(this);
            owner?.Log($"teardown reason={_teardownReason}");
        }
        catch (Exception error)
        {
            owner?.StageFailed("dispose-state", error, $"reason={_teardownReason}");
            owner?.Fault("dispose-state", error);
        }
        finally
        {
            _owner = null;
            try
            {
                base.dispose();
                owner?.Stage("dispose", true, $"reason={_teardownReason}");
            }
            catch (Exception error)
            {
                owner?.StageFailed("dispose", error, $"reason={_teardownReason}");
                owner?.Fault("dispose", error);
            }
        }
    }
}
