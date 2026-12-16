// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using TwinCells.Platform.Haptics;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class DualSensePolicyTests
{
    public static void TestRealBindingsAndReversedSlots(TestContext context)
    {
        var cache = new TriggerBindingCache();
        True(cache.Refresh([new(4, 7, -1, -1), new(5, -1, 6, -1)]), "initial normal profile");
        var trigger = new TriggerPolicy();
        var right = new SkillSlot(4, true, true, true);
        var left = new SkillSlot(5, true, true, false);
        Equal(new TriggerChange(TriggerSides.Right, TriggerSides.Right), trigger.Update(cache.Bindings, right, left),
            "slot index zero is the right skill, left is cooling down");

        PadBinding[] swapped = [new(4, -1, -1, 6), new(5, 7, -1, -1), new(5, -1, 7, -1)];
        True(!cache.Refresh(swapped), "unnotified data cannot replace the cached bindings");
        cache.Invalidate();
        cache.Invalidate();
        True(cache.Refresh(swapped), "coalesced apply/profile notifications");
        True(!cache.Refresh(swapped), "one rebuild");
        Equal(new TriggerChange(TriggerSides.Both, TriggerSides.Left), trigger.Update(cache.Bindings, right, left),
            "profiles switch sides and send one combined delta");

        cache.Invalidate();
        cache.Refresh([new(4, 6, -1, -1), new(2, -1, 6, -1), new(5, 7, -1, -1)]);
        Equal(new TriggerChange(TriggerSides.Left, TriggerSides.None), trigger.Update(cache.Bindings, right, left),
            "weapon collision clears the trigger");
        Equal(new TriggerBindings(null, 5), cache.Bindings, "ambiguity is per trigger");

        cache.Invalidate();
        cache.Refresh([new(3, -1, -1, 7)]);
        Equal(new TriggerBindings(null, 3), cache.Bindings, "preserve the action even when another hero uses it as a weapon");
        Equal(default(TriggerChange), trigger.Update(cache.Bindings, right, left),
            "an action without a local active slot stays neutral");

        var richter = new SkillSlot(3, true, true, true);
        Equal(new TriggerChange(TriggerSides.Right, TriggerSides.Right), trigger.Update(cache.Bindings, richter, default),
            "Richter's remapped third action matches his actual skill");
        Equal(new TriggerChange(TriggerSides.Right, TriggerSides.None),
            trigger.Update(cache.Bindings, richter with { Usable = false }, default),
            "the action stays neutral when its item refuses movement or has too few hearts");
    }

    public static void TestReadyFallbackAndNeutral(TestContext context)
    {
        var state = new TriggerPolicy();
        var bindings = new TriggerBindings(5, 4);
        var skill = new SkillSlot(5, true, true, true);
        Equal(new TriggerChange(TriggerSides.Left, TriggerSides.Left), state.Update(bindings, skill, default), "first charge");
        Equal(default(TriggerChange), state.Update(bindings, skill, default), "one charge left while refilling");
        Equal(new TriggerChange(TriggerSides.Left, 0), state.Update(bindings, skill with { Ready = false }, default), "zero uses or wind-up");
        Equal(new TriggerChange(TriggerSides.Left, TriggerSides.Left), state.Update(bindings, skill, default), "restore or ready");
        Equal(new TriggerChange(TriggerSides.Left, 0), state.Update(bindings, skill with { Usable = false }, default), "depleted or unaffordable");
        Equal(default(TriggerChange), state.Update(bindings, skill with { Equipped = false }, default), "empty");
        state.Update(bindings, skill, default);
        Equal(new TriggerChange(TriggerSides.Left, 0), state.Clear(), "first suppression");
        Equal(default(TriggerChange), state.Clear(), "repeated suppression");
        Equal(new TriggerChange(TriggerSides.Left, TriggerSides.Left), state.Update(bindings, skill, default), "resample on return");
        for (int i = 0; i < 10_000; i++)
            Equal(default(TriggerChange), state.Update(bindings, skill, default), "no duplicate trigger delta");
    }

    public static void TestHitPrioritiesAndScaling(TestContext context)
    {
        var state = new VibrationPolicy(100);
        Equal(new MotorPulse(11000, 27000, 20), state.Combat(100, MotorPulse.Dealt(HitWeight.Fast, false)), "fast contact");
        Equal(new MotorPulse(16500, 40500, 32), state.Combat(100, MotorPulse.Dealt(HitWeight.Fast, true)), "fast critical");
        Equal(new MotorPulse(28000, 36000, 32), state.Combat(100, MotorPulse.Dealt(HitWeight.Ordinary, false)), "ordinary contact");
        Equal(new MotorPulse(42000, 54000, 44), state.Combat(100, MotorPulse.Dealt(HitWeight.Ordinary, true)), "ordinary critical");
        Equal(new MotorPulse(42000, 27000, 52), state.Combat(100, MotorPulse.Dealt(HitWeight.Heavy, false)), "heavy contact");
        Equal(new MotorPulse(63000, 40500, 64), state.Combat(100, MotorPulse.Dealt(HitWeight.Heavy, true)), "same-frame critical contact");
        state.Released();
        Equal(new MotorPulse(36750, 18750, 59), state.Combat(100, MotorPulse.Hurt(10, 100)), "actual HP loss");
        True(!state.Take(100, out _) && !state.Take(300, out _), "pending bow release cannot interrupt hurt or leak later");
        Equal(new MotorPulse(63000, 39000, 100), state.Combat(101, MotorPulse.Hurt(99, 100)), "forty percent cap");
        True(MotorPulse.Hurt(0, 100).IsSilent, "no HP loss");

        var half = new VibrationPolicy(50);
        Equal(new MotorPulse(5500, 13500, 20), half.Combat(100, MotorPulse.Dealt(HitWeight.Fast, false)), "scale both motors only");
        var muted = new VibrationPolicy(0);
        muted.Released();
        True(!muted.Take(0, out _), "zero strength does not dispatch");
        True(muted.Combat(100, MotorPulse.Hurt(99, 100)).IsSilent, "zero strength mutes even capped HP loss");
    }

    public static void TestRollingWindowsAndDiscard(TestContext context)
    {
        var state = new VibrationPolicy(100);
        for (int i = 0; i < 6; i++)
        {
            state.Released();
            Expect(state, i * 90, new(15000, 54000, 26), "six releases in the action window");
            state.Released();
            True(!state.Take(i * 90 + 89, out _), "action minimum spacing");
        }
        state.Released();
        True(!state.Take(540, out _), "release shares action quota");
        for (int i = 0; i < 12; i++)
        {
            Equal(new MotorPulse(36750, 18750, 59), state.Combat(540, MotorPulse.Hurt(10, 100)), "every HP loss within a frame");
            Equal(new MotorPulse(11000, 27000, 20), state.Combat(540, MotorPulse.Dealt(HitWeight.Fast, false)), "every contact within a frame");
        }
        state.Reset();
        state.Released();
        Expect(state, 1000, new(15000, 54000, 26), "at exactly one second an action slot reopens");
        True(!state.Take(1540, out _), "combat cannot leak later");
    }

    public static void TestDrawSequenceAndReset(TestContext context)
    {
        var state = new VibrationPolicy(100);
        state.BeginDraw();
        state.DrawProgress(0.25);
        Expect(state, 0, new(4375, 1875, 60), "smoothstep direct game progress");
        state.DrawProgress(0.5);
        True(!state.Take(39, out _), "draw refresh cap");
        Expect(state, 40, new(14000, 6000, 60), "draw builds");
        state.DrawProgress(10);
        Expect(state, 80, new(28000, 12000, 60), "clamp progress");
        state.EndDraw();
        Expect(state, 81, default, "interrupt stops a live draw");
        state.BeginDraw();
        state.DrawProgress(1);
        Expect(state, 100, new(28000, 12000, 60), "next draw");
        state.Combat(110, MotorPulse.Hurt(20, 100));
        state.Life(LifeFeedback.Downed);
        Expect(state, 110, new(62000, 23000, 100), "downed preempts hurt/draw");
        True(!state.Take(284, out _), "downed silence");
        state.Life(LifeFeedback.Revived);
        Expect(state, 285, new(47000, 10000, 150), "downed second pulse before the revive");
        Expect(state, 435, new(11000, 39000, 45), "revived first pulse");
        True(!state.Take(534, out _), "revived silence");
        Expect(state, 535, new(19000, 50000, 65), "revived second pulse");

        state.Life(LifeFeedback.Downed);
        state.Released();
        state.Reset();
        for (int i = 0; i < 10_000; i++)
            True(!state.HasWork && !state.Take(600 + i, out _), "invalidated output stays silent");
    }

    private static void Expect(VibrationPolicy state, long now, MotorPulse expected, string what)
    {
        True(state.Take(now, out var pulse), what + " dispatched");
        Equal(expected, pulse, what);
    }
}
