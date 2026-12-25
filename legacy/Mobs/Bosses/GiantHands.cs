using System;
using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    internal static class GiantHands
    {
        private const int Full = 3; // #7859 chooses the super attack here. #7855 already stops a secondary hand here.

        internal static void Install()
        {
            Hook_Hand.doSuperCharge += (orig, hand, info, skill) =>
            {
                // #7867:0-2 unconditionally increments before any call. Leave room even for a
                // repeated execution. Keep the native cooldown, reset and release sound.
                int before = hand.superCharges;
                if (before < 0 || before >= Full) hand.superCharges = Math.Clamp(before, 0, Full - 1);
                orig(hand, info, skill);
            };
            Hook_Giant.updateSuperCharges += Update;
        }

        // #7839 reads the old count to index the burst points. It also captures the new
        // count in #29633 and writes the field that #7837 reads later to name both sprites.
        // This includes initGfx on Continue, before both hands necessarily exist.
        private static void Update(Hook_Giant.orig_updateSuperCharges orig, Giant giant, bool right, int count, Ref<bool> fx)
        {
            int previous = right ? giant.rightSuperCharges : giant.leftSuperCharges;
            if (previous is < 0 or > Full)
            {
                if (right) giant.rightSuperCharges = Math.Clamp(previous, 0, Full);
                else giant.leftSuperCharges = Math.Clamp(previous, 0, Full);
            }
            count = Math.Clamp(count, 0, Full);
            var hand = right ? giant.rightHand : giant.leftHand;
            if (hand != null && !hand.destroyed)
            {
                if (hand.superCharges != count) hand.superCharges = count;
                // #7866 sets Grounded before painting. Its confirmation can arrive after
                // the entire grounded animation, even on a different managed wrapper.
                if (hand.curAction?.Index == GHAction.Indexes.GH_Grounded &&
                    RegisteredReplica(hand) is HandBase owner && Observed.TryGetValue(owner, out var seen) &&
                    seen.Life > 0 && seen.Life < seen.Max) seen.Predicted = true;
            }
            orig(giant, right, count, fx);
        }

        private sealed class Health
        {
            internal int Life, Max;
            internal bool Predicted;
        }

        private static readonly ConditionalWeakTable<HandBase, Health> Observed = new();
        internal static void Reset() => Observed.Clear();

        // Compare accepted host HP only. The local value can dip and recover every frame
        // during prediction. A first observation, a new scale or a repeated repair is no hit.
        internal static void Observe(HandBase hand, int life, int max)
        {
            var seen = Observed.GetOrCreateValue(hand);
            int before = seen.Life;
            bool refill = life == max && max == seen.Max && before > 0 && before < max && !seen.Predicted;
            if (life == max || max != seen.Max || life <= 0) seen.Predicted = false;
            (seen.Life, seen.Max) = (life, max);
            if (!refill || !hand.initDone || hand.destroyed || hand.onDieDone ||
                hand.curAction?.Index == GHAction.Indexes.GH_Grounded || IsMobCulledLocally(hand) ||
                ModEntry.IsLocalBossIntroCineActive()) return;

            var giant = hand.giant;
            if (giant == null || !giant.initDone || giant.destroyed || giant.onDieDone || giant.life <= 0 ||
                giant.leftHand == null || giant.rightHand == null || giant.eye == null || giant.hands == null) return;
            if (hand is Hand && !SameActor(hand, hand.right ? giant.rightHand : giant.leftHand)) return;

            // #7764 is a refill, not a death. #7866 also grounds the hand, exposes the eye
            // and debits this side once. #12055 instead sends a secondary hand home.
            // #1070 requires non-null AttackData but accepts a null source. Never hit again.
            hand.tryToPreventDeath(new AttackData(), before);
        }

        // #7901 and #7889 keep affect 5 while the eye is closed. #7888 removes it.
        // A join can miss the whole falling hand. Affect presence alone does not set
        // poppedOut, which both #7885 and #7886 require for the guest to strike the eye.
        internal static void FollowEye(Eye eye, string payload)
        {
            if (!eye.initDone || eye.life <= 0 || eye.onDieDone || ModEntry.IsLocalBossIntroCineActive()) return;
            var giant = eye.giant;
            if (giant == null || !giant.ready || giant.destroyed || giant.onDieDone || !SameActor(eye, giant.eye)) return;
            bool closed = ParseAffectStatePayload(payload).Contains(5);
            if (closed && eye.poppedOut) eye.popIn();
            else if (!closed && !eye.poppedOut && giant.leftEyePoint != null && giant.rightEyePoint != null)
            {
                // #7827:9..26 takes the side where the fallen hand lies, not which hand it is.
                // Without one the idle eye may still be parked on the opposite side at admission.
                double x;
                if (giant.lastGroundedHand is { } down) x = GetWorldX(down);
                else lock (Sync) x = clientMobTargets.TryGetValue(eye, out var target) ? target.X : GetWorldX(eye);
                eye.popOut(x > GetWorldX(giant));
            }
        }
    }
}
