// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeadCellsMultiplayerMod;
using dc.en;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.tool.atk;
using HSprite = dc.libs.heaps.slib.HSprite;
using Type = System.Type;

// NET13-XFIXB. The strikes that are open when a room changes its owner. HitVerdictChecks supplies the two peers, the native order of
// a strike and the subscribed hooks. The world around it (who is announced where) is Test-RoomOwners' part.
public static partial class PetDamageChecks
{
    static readonly MethodInfo? takeRoom = ms.GetMethod("BeginOwnedRoom", Any), leaveRoom = ms.GetMethod("EndOwnedRoom", Any);
    static void HostLeaves() { Close(); Use(world.Client); Invoke(takeRoom ?? throw new MissingMethodException("BeginOwnedRoom"), null, world.Client.Level); }
    static void HostReturns(ulong index) { Use(world.Client); Invoke(leaveRoom!, null); Admit(world.Client, index); Use(world.Host); Admit(world.Host, index); }
    static int HeldHits => (int)FieldOf(ms, "s_heldClientHitCount").GetValue(null)!;
    static int GuestDeaths => nativeDies.Count(m => ReferenceEquals(m, replica));

    static void Handover()
    {
        Case("MaskedKill", () =>
        {
            Begin();
            Strike(150);
            bool waiting = replica.life == 1 && Masked && GuestDeaths == 0;
            HostLeaves();
            // Without the mask nothing remembers the kill. The enemy has one HP left and the next strike ends it.
            if (!mask) Strike(1);
            Expect("MaskedKill", waiting && replica.onDieDone && GuestDeaths == 1 && Left() == "0/0", "an enemy that the guest has killed dies for good, waiting=" + waiting);
            Use(world.Client); GuestFrame();
            Expect("MaskedKill", GuestDeaths == 1, "once");
        });
        Case("OpenStrikes", () =>
        {
            Begin();
            Strike(30);
            HostLeaves();
            Fixed(); Fixed();
            Expect("OpenStrikes", replica.life == 70 && Left() == "0/0" && replica._targetable, "the damage on the bar is final");
            Strike(20); Fixed();
            Expect("OpenStrikes", replica.life == 50 && HeldHits == 0 && Left() == "0/0", "and so is the next strike");
            ToHost();
            Expect("OpenStrikes", Sent(), "nothing of it is a question to the host");
            Strike(60);
            Expect("OpenStrikes", replica.onDieDone && GuestDeaths == 1, "the last one kills");
        });
        Case("HeldStrikes", () =>
        {
            Begin(hp: 200);
            Close();
            Strike(30); Strike(20);
            bool held = replica.life == 200 && HeldHits == 2;
            HostLeaves();
            Expect("HeldStrikes", held && replica.life == 150 && HeldHits == 0, "strikes that waited for the host count now, held=" + held);
            Begin();
            Close();
            Strike(150);
            HostLeaves();
            Expect("HeldStrikes", replica.onDieDone && GuestDeaths == 1 && HeldHits == 0, "a killing one kills");
        });
        Case("Elite", () =>
        {
            Begin(elite: true);
            HostLeaves();
            Strike(60); Strike(60);
            Expect("Elite", replica.onDieDone && GuestDeaths == 1, "nothing keeps it at one HP");
        });
        Case("ForeignStrike", () =>
        {
            Begin(twin: true);
            void Foreign() { var a = Swing(20, source: twins.Guest); Use(world.Client); Hit(a, replica); }
            Foreign();
            int before = replica.life;
            HostLeaves();
            Foreign();
            Expect("ForeignStrike", before == 100 && replica.life == 80, $"a strike that the host would simulate is the guest's now ({before} > {replica.life})");
        });
        Case("HostEffects", () =>
        {
            Begin();
            Use(world.Client);
            AffectsOf(replica).Add(33); // its constructor has set this one on both PCs
            // Ice, fire, a mark, and 28: the shield that a Shielder gives its neighbours. Every strike on it is blocked.
            foreach (int affect in new[] { 23, 88, 42, 28, 33 }) Invoke(ms.GetMethod("ApplySyncedAffectPresence", Any)!, null, replica, affect);
            GuestSets(90);
            bool before = AffectsOf(replica).SetEquals(new[] { 23, 28, 33, 42, 88, 90 });
            HostLeaves();
            Expect("HostEffects", before && AffectsOf(replica).SetEquals(new[] { 33, 90 }),
                $"what a keyframe has installed ends, what belongs to the enemy and the guest's own stays: {before} {string.Join(",", AffectsOf(replica).OrderBy(x => x))}");
            Strike(30);
            Expect("HostEffects", replica.life == 70, "nothing blocks the guest's strikes");
            // A keyframe has taken the shield away again. Then a neighbour on the guest's PC gives a short one, and that stays.
            Begin();
            Use(world.Client);
            Invoke(ms.GetMethod("ApplySyncedAffectPresence", Any)!, null, replica, 28);
            Invoke(ms.GetMethod("PruneMissingSyncedAffects", Any)!, null, replica, new HashSet<int>(), 0);
            bool gone = AffectsOf(replica).Count == 0;
            AffectsOf(replica).Add(28);
            HostLeaves();
            Expect("HostEffects", gone && AffectsOf(replica).Contains(28), "a native effect ends by its own time");
        });
        Case("HostTarget", () =>
        {
            Begin();
            replica.aTarget = world.Client.Partner; replica.nemesisTarget = world.Client.Partner;
            HostLeaves();
            bool forgot = replica.aTarget == null && replica.nemesisTarget == null;
            Begin();
            replica.aTarget = world.Client.Hero;
            HostLeaves();
            Expect("HostTarget", forgot && ReferenceEquals(replica.aTarget, world.Client.Hero), "nobody hunts the avatar of a host who has left, forgot=" + forgot);
        });
        Case("Boss", () =>
        {
            Begin(typeof(dc.en.mob.boss.Behemoth), hp: 100);
            Strike(30);
            HostLeaves();
            Strike(150);
            Expect("Boss", replica.life == 100 && !replica.onDieDone && GuestDeaths == 0, "a boss never changes hands");
        });
        Case("Return", () =>
        {
            Begin();
            HostLeaves();
            Strike(40);
            HostReturns(2);
            enemy.life = 60; // the guest's report
            GuestFrame();
            Strike(20); Round();
            Expect("Return", Sent("20") && Answered("2:20>40") && Bar(40, 40), "the host decides again");
            Strike(150); Round();
            Expect("Return", Answered("2:40>0") && replica.onDieDone && GuestDeaths == 1);
        });
        Case("HostClip", () =>
        {
            // The last thing the host's enemy did is what the replica shows without an end.
            foreach (var (clip, walks) in new[] { ("idle", true), ("walk", false) })
            {
                Begin(); Watch(walks);
                HostAnimates(clip);
                bool shown = Rendered(5) == clip;
                HostLeaves(); OwnUpdate();
                string pose = Rendered(1);
                Expect("HostClip", shown && pose == (walks ? "walk" : "idle"), $"the host's {clip} gives way to what the enemy does now, shown={shown} pose={pose}");
            }
            Begin(); Watch(walks: true);
            HostAnimates("walk");
            var same = Clip;
            HostLeaves(); OwnUpdate();
            Expect("HostClip", Rendered(5) == "walk" && ReferenceEquals(Clip, same), "a clip that fits goes on without a restart");
            walking = false;
            Expect("HostClip", Rendered(1) == "idle", "and ends with the walk");
            // A registered transition plays in front of the loop.
            Begin(); Watch(walks: false);
            HostAnimates("walk"); Stack.Insert(0, NewClip("startWalk", 1));
            HostLeaves(); OwnUpdate();
            Expect("HostClip", Rendered(2) == "idle", "also behind a transition: " + Shown);
        });
        Case("OtherClips", () =>
        {
            Begin(); Watch(walks: true);
            HostAnimates("atkA"); Clip!.plays = 1;
            HostLeaves(); OwnUpdate();
            Expect("OtherClips", Shown == "atkA" && Rendered(2) == "walk", "an attack that runs ends by itself");
            Begin(); Watch(walks: false);
            HostAnimates("walk"); Stack.Clear(); Stack.Add(NewClip("hidden", 999999));
            HostLeaves(); OwnUpdate();
            Expect("OtherClips", Rendered(5) == "hidden", "what the enemy's own script loops stays: " + Shown);
        });
        Case("ClipOfAnOldVisit", () =>
        {
            Begin(); Watch(walks: false);
            HostAnimates("walk");
            Use(world.Client);
            Invoke(ms.GetMethod("ResetMobTrackingLocked", Any)!, null, "room"); // the guest has left the room and comes back alone
            HostLeaves(); OwnUpdate();
            Expect("ClipOfAnOldVisit", Rendered(1) == "idle", "the clip from his last visit does not last: " + Shown);
        });
        Case("ClipOfTheReturn", () =>
        {
            Begin(); Watch(walks: true);
            HostAnimates("walk"); HostLeaves(); OwnUpdate();
            walking = false; Rendered(1);
            HostReturns(2); Lock(replica, 1e5);
            Expect("ClipOfTheReturn", HostAnimates("walk") && Rendered(5) == "walk", "the host's first word is shown, also if it was his last one: " + Shown);
        });
    }

    // ---- the clip on a sprite ----
    // AnimManager: play (#1182) starts an explicit clip that runs once, loop (#1186) gives it 999,999 plays. Every rendered frame
    // applyStateAnims (#1209) looks for the pose of the enemy's state, unless the first clip of the stack is an explicit one. The walk
    // of an Archer (#27410) and of some twenty other kinds is no pose of an enemy whose brain is locked.
    static bool walking;
    static List<object> Stack => Fields<List<object>>.Get(replica.spr._animManager.stack, "items");
    static AnimInstance? Clip => Stack.Count == 0 ? null : (AnimInstance)Stack[0];
    static string Shown => Clip is { } clip ? Fields<string>.Get(clip.group, "text") : "nothing";
    static void Watch(bool walks)
    {
        walking = walks;
        Use(world.Client);
        var animations = Blank<AnimManager>(); animations.stack = Blank<dc.hl.types.ArrayObj>();
        Fields<List<object>>.Set(animations.stack, new(), "items");
        replica.spr._animManager = animations;
        Lock(replica, 1e5); // as the host's replica
    }
    static bool HostAnimates(string group) { Use(world.Client); return (bool)Ms("ApplyAnimPayload", replica, group + "~0~1")!; }
    static void OwnUpdate() { Use(world.Client); Ms("UpdateClientMobAiAuthority", replica); }
    static AnimInstance NewClip(string group, int plays, bool pose = false)
    {
        var clip = Blank<AnimInstance>();
        clip.group = (dc.String)Blank(typeof(dc.String)); Fields<string>.Set(clip.group, group, "text");
        clip.plays = plays; clip.isStateAnim = pose; clip.speed = 1;
        return clip;
    }
    static string Rendered(int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            if (Clip is { isStateAnim: false } running) { if (running.plays <= 1) Stack.RemoveAt(0); continue; }
            string pose = walking && Fields<double>.Get(replica, "ailock") <= 0 ? "walk" : "idle";
            if (Shown == pose) continue;
            Stack.Clear(); Stack.Add(NewClip(pose, 999999, pose: true));
        }
        return Shown;
    }
    static void Lock(Mob mob, double seconds) => Fields<double>.Set(mob, seconds, "ailock");
    static bool LockAi(Mob __instance, double __0) { Lock(__instance, __0); return false; }
    static bool UnlockAi(Mob __instance) { Lock(__instance, 0); return false; }
    static bool AiLock(Mob __instance, ref double __result) { __result = Fields<double>.Get(__instance, "ailock"); return false; }
    static bool PlayClip(AnimManager __instance, ref AnimManager __result)
    { var stack = Fields<List<object>>.Get(__instance.stack, "items"); stack.Clear(); stack.Add(NewClip(lastWord, 1)); __result = __instance; return false; }
    static bool LoopClip(AnimManager __instance, ref AnimManager __result)
    { ((AnimInstance)Fields<List<object>>.Get(__instance.stack, "items")[^1]).plays = 999999; __result = __instance; return false; }
    static bool StackLength(object __instance, ref int __result) { if (Fields<List<object>>.Get(__instance, "items") is not { } items) return true; __result = items.Count; return false; }
    static bool Spoken(object __instance, ref string __result) { if (Fields<string>.Get(__instance, "text") is not { } text) return true; __result = text; return false; }
    static bool KnowsGroup(ref bool __result) { __result = true; return false; }
    static void InstallClips()
    {
        FieldsOn(typeof(HSprite), "_animManager groupName");
        FieldsOn(typeof(AnimManager), "stack");
        FieldsOn(typeof(AnimInstance), "group plays isStateAnim reverse speed animCursor frames");
        Replace(typeof(AnimManager).GetMethod("play"), nameof(PlayClip));
        Replace(typeof(AnimManager).GetMethod("loop"), nameof(LoopClip));
        Replace(typeof(dc.hl.types.ArrayBase).GetProperty("length")!.GetMethod, nameof(StackLength));
        Replace(typeof(HaxeProxy.Runtime.HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes), nameof(Spoken));
        Replace(ms.GetMethod("SpriteHasAnimGroup", Any), nameof(KnowsGroup));
        Replace(typeof(Mob).GetMethod("lockAiS"), nameof(LockAi));
        Replace(typeof(Mob).GetMethod("unlockAi"), nameof(UnlockAi));
        Replace(typeof(Mob).GetMethod("getAiLockS"), nameof(AiLock));
    }

    static bool Target(Mob __instance, dc.Entity __0) { __instance.aTarget = __0; return false; }
    static bool Nemesis(Mob __instance, dc.Entity __0) { __instance.nemesisTarget = __0; return false; }
    public static int RoomHandoverTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        Replace(typeof(Mob).GetMethod("setAttackTarget"), nameof(Target));
        Replace(typeof(Mob).GetMethod("setNemesisTarget"), nameof(Nemesis));
        popNumber = PopNumber;
        InstallClips();
        Handover();
        Console.WriteLine($"RoomHandover mask={(mask ? "on" : "off")} cases={passed + failed} failures={failed}");
        return failed;
    }
}