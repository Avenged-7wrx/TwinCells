// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using Death = dc.en.mob.boss.death.Death;
using Type = System.Type;

// NET13-FEELA. Two places where the guest's fight was not the one that he would have had offline: a boss without the shield and the roar of its
// phases, and a blow whose attack he had broken. The two seats, the link and the clocks come from HitImpulseChecks, the attack of an enemy from
// GuestEnemiesChecks. This file adds what the game does when a wind-up breaks and when a boss changes its phase. The rows compile against an older
// build too.
public static partial class PetDamageChecks
{
    // ================= a broken attack =================
    // Mob.checkForBreach (#1074) and Mob.onBreach (#1077): the attack is over (#1506), the enemy hops and is stunned for 1.4 s. It runs inside
    // Mob.onDamage of the seat that strikes. An enemy with a resistance of its own goes on.
    static readonly HashSet<Mob> tough = new(ReferenceEqualityComparer.Instance);
    static readonly List<(Mob Mob, double At)> broken = new();
    static void Breach(Mob m)
    {
        if (tough.Contains(m) || !blades.TryGetValue(m, out var blade) || !(blade.Skill.chargeF > 0)) return;
        broken.Add((m, simNow));
        blade.Skill.chargeF = -1; blade.Skill.coolDownF = blade.Skill.coolDownMaxF;
        Bump(m, 0, -.2);
        Affect(m, Stun, 1.4);
    }
    static int Broken(Mob m) => broken.Count(b => ReferenceEquals(b.Mob, m));
    static void Fights(int rtt, bool elite = false, int hp = 100_000, Type? type = null)
    {
        Link(rtt, elite, hp: hp, type: type);
        blades.Clear(); queue.Clear(); broken.Clear(); tough.Clear();
        Arm(enemy); Arm(replica);
        strikes = nobody = false;
        replica.aTarget = null!;
        insideDamage = Breach;
        // A stunned enemy starts no attack.
        onFrame = (peer, time) => { if (peer.Host && Stands(enemy)) SkillTime(peer, time); else Fight(peer, time); Age(peer, time); };
        Counters();
    }
    // The host's enemy winds up. Returns as soon as its blow has fallen on the host's PC. The guest will hear of it half a round trip later.
    static void HostBlow(int early = 0)
    {
        strikes = true; Run(1); strikes = false;
        int blows = blades[enemy].Blows.Count;
        for (int i = 0; i < 30 - early - 1; i++) Run(1);
        for (int i = 0; i < 80 && early == 0 && blades[enemy].Blows.Count == blows; i++) Run(1);
    }
    // The attacks that wait for the host's answer. An older build has no such list.
    static IList? Waiting => (IList?)ms.GetField("s_waitingCues", Static)?.GetValue(null);
    static bool Refused { get { Use(world.Client); return Waiting is { Count: 1 } list && (bool?)list[0]!.GetType().GetField("Item5")!.GetValue(list[0]) == true; } }
    static void AfterTheAnswer(int rtt, int more = 20) => Run(rtt * 60 / 1000 + more);
    static string Blows => $"host {blades[enemy].Blows.Count} blows, guest {blades[replica].Blows.Count} of them seen, {blades[replica].Hurt} hurt him";

    static void BrokenAttacks()
    {
        foreach (var (cancel, refused) in new[] { (true, false), (true, true), (false, false) })
            Case("FlyBiteAfterAnswer", () =>
            {
                // #13245. The guest loses the charge without a stun. On the host
                // it survives and finishes after the answer, before any new prepare.
                Fights(120, type: typeof(Fly));
                blades[replica].Skill.id = blades[enemy].Skill.id = NewName("cc");
                insideDamage = m =>
                {
                    if (cancel && m == replica && blades[m].Skill.chargeF > 0) blades[m].Skill.chargeF = -1;
                };
                HostBlow(early: 16);
                if (refused) AffectsOf(enemy).Add(28);
                OnGuest(() => GuestHits(20));
                Run(3);
                bool stopped = blades[replica].WindUps.Count == 1 && blades[replica].Skill.chargeF <= 0;
                Run(30);
                int hurt = blades[replica].Hurt;
                blades[enemy].Skill.coolDownF = 0; // next prepare inside the old run's 60 frames
                strikes = true; Run(1); strikes = false;
                Run(50);
                Expect("FlyBiteAfterAnswer", stopped == cancel && Outcomes().Last() == (refused ? "none" : "hit") &&
                    hurt == (cancel && !refused ? 0 : 1) && blades[replica].Hurt == hurt + 1 && blades[enemy].Blows.Count == 2,
                    $"refused={refused} stopped={stopped} late bites={hurt}, including next attack {Blows}");
            });
        foreach (int rtt in Trips)
            foreach (bool elite in new[] { false, true })
                foreach (int when in rtt == 30 ? new[] { -1 } : rtt == 120 ? new[] { -3, -1, 1 } : new[] { -6, -1, 4 })
                    Case("BrokenBlowIsGone", () =>
                    {
                        // T1-E, F and G: 4 of 124 broken attacks still hurt the guest, 28 to 96 ms after his strike. The host's enemy had struck
                        // before the strike reached it.
                        Fights(rtt, elite);
                        HostBlow(early: Math.Max(0, -when));
                        if (when > 0) Run(when);
                        int rows = GuestRows.Length;
                        OnGuest(() => GuestHits(20));
                        Run(3);
                        bool broke = Broken(replica) == 1;
                        AfterTheAnswer(rtt);
                        bool gone = blades[enemy].Blows.Count == 1 && blades[replica].Blows.Count == 0 && blades[replica].Hurt == 0;
                        bool plain = SentFrom(rows).SequenceEqual(new[] { "20:0,0:0,0,0,0" });
                        // The next attack is one like any other.
                        Run(90);
                        strikes = true; Run(1); strikes = false;
                        Run(rtt * 60 / 2000 + 60);
                        bool next = blades[replica].Blows.Count == 1 && blades[replica].Hurt == 1 && blades[replica].Unannounced == 0 && Threat() == Danger;
                        Expect("BrokenBlowIsGone", broke && gone && plain && next && Worn(replica) == "" && Outcomes().Last() == "hit",
                            $"rtt={rtt} elite={elite}, struck {when} frames from the host's blow: broken={broke} the blow is gone={gone} nothing more on the wire={plain}, the next attack hurts={next}; {Blows} {Seat}");
                    });
        foreach (int rtt in Trips)
        {
            Case("BrokenOnBothSeats", () =>
            {
                // The strike comes early enough for the host's enemy too.
                Fights(rtt);
                HostBlow(early: 28 - rtt * 60 / 2000);
                OnGuest(() => GuestHits(20));
                AfterTheAnswer(rtt, 10);
                bool both = Broken(enemy) == 1 && Broken(replica) == 1 && AffectsOf(enemy).Contains(Stun) && AffectsOf(replica).Contains(Stun);
                Run(110);
                Expect("BrokenOnBothSeats", both && blades[enemy].Blows.Count == 0 && blades[replica].Blows.Count == 0 && Worn(enemy) == "" && Worn(replica) == "" && Threat() == Danger && !AnyHold,
                    $"rtt={rtt}: broken and stunned on both={both}, afterwards {Blows} {Seat}");
            });
            Case("BrokenEnemyIsTame", () =>
            {
                Fights(rtt);
                HostBlow(early: 28 - rtt * 60 / 2000);
                string calm = Threat();
                OnGuest(() => GuestHits(20));
                Run(2);
                bool open = Left() != "0/0";
                string held = Threat();
                Run(150);
                Expect("BrokenEnemyIsTame", open && calm == Danger && held == Tame && Threat() == Danger, $"rtt={rtt}: {held} until the host has answered, then {Threat()}");
            });
            Case("RefusedBreak", () =>
            {
                // The host's enemy stands behind a shield that the guest does not see yet. The strike did nothing there, so its blow counts.
                Fights(rtt);
                HostBlow(early: rtt == 30 ? 1 : 0);
                AffectsOf(enemy).Add(28);
                double at = simNow;
                OnGuest(() => GuestHits(20));
                Run(3);
                bool broke = Broken(replica) == 1;
                AfterTheAnswer(rtt);
                double late = blades[replica].Blows.Count == 1 ? blades[replica].Blows[0] - at : double.NaN;
                Expect("RefusedBreak", broke && Outcomes().Last() == "none" && blades[replica].Hurt == 1 && late <= rtt + 80 && Worn(replica) == "" && !AnyHold,
                    $"rtt={rtt}: broken={broke}, the blow comes after all, {late:0} ms behind the strike; {Blows} {Seat}");
            });
            Case("RefusedStunningBreak", () =>
            {
                // The same with a club that stuns. The host refuses both, so the enemy is free again and its blow comes.
                Fights(rtt);
                HostBlow(early: rtt == 30 ? 1 : 0);
                AffectsOf(enemy).Add(28);
                OnGuest(() => { GuestHits(20); Affect(replica, Stun, 1.2); });
                AfterTheAnswer(rtt);
                Expect("RefusedStunningBreak", Broken(replica) == 1 && Outcomes().Last() == "none" && blades[replica].Hurt == 1 && Worn(replica) == "" && !AnyHold, $"rtt={rtt}: {Blows} {Seat}");
            });
            Case("StunningBreakCounts", () =>
            {
                Fights(rtt);
                HostBlow(early: rtt == 30 ? 1 : 0);
                OnGuest(() => { GuestHits(20); Affect(replica, Stun, 1.2); });
                AfterTheAnswer(rtt);
                Expect("StunningBreakCounts", Broken(replica) == 1 && Outcomes().Last() == "hit" && blades[enemy].Blows.Count == 1 && blades[replica].Hurt == 0, $"rtt={rtt}: {Blows} {Seat}");
            });
            Case("RefusedBreakBeforeTheBlow", () =>
            {
                // The same earlier in the wind-up. The host's answer comes in front of the blow.
                Fights(rtt);
                HostBlow(early: 28 - rtt * 60 / 2000);
                AffectsOf(enemy).Add(28);
                OnGuest(() => GuestHits(20));
                Run(60);
                Expect("RefusedBreakBeforeTheBlow", Broken(replica) == 1 && Outcomes().Last() == "none" && blades[enemy].Blows.Count == 1 && blades[replica].Hurt == 1,
                    $"rtt={rtt}: {Blows} {Seat}");
            });
            Case("UnbrokenOnTheHost", () =>
            {
                // His enemy takes the strike and goes on, and its blow falls behind the answer.
                Fights(rtt);
                tough.Add(enemy);
                HostBlow(early: 28 - rtt * 60 / 2000);
                OnGuest(() => GuestHits(20));
                Run(60);
                Expect("UnbrokenOnTheHost", Broken(replica) == 1 && Broken(enemy) == 0 && Outcomes().Last() == "hit" && blades[replica].Hurt == 1,
                    $"rtt={rtt}: {Blows} {Seat}");
            });
        }
        Case("TwoBlowsRefused", () =>
        {
            // A quick enemy strikes twice before the host's answer. The first wind-up he has seen, the second one not.
            Fights(250);
            foreach (var m in new[] { enemy, replica }) { blades[m].Skill.chargeMaxF = 5; blades[m].Skill.coolDownMaxF = 0; }
            strikes = true; Run(1); strikes = false;
            // The guest strikes in the middle of the wind-up on his screen.
            for (int i = 0; i < 40 && blades[replica].WindUps.Count == 0; i++) Run(1);
            OnGuest(() => { AffectsOf(enemy).Add(28); GuestHits(20); });
            Use(world.Host); blades[enemy].Skill.coolDownF = 0;
            strikes = true; Run(1); strikes = false;
            Run(60);
            Expect("TwoBlowsRefused", Broken(replica) == 1 && blades[enemy].Blows.Count == 2 && blades[replica].Blows.Count == 2 && blades[replica].Hurt == 1, Blows);
        });
        Case("LostBreak", () =>
        {
            Fights(120);
            HostBlow();
            lose = true;
            OnGuest(() => GuestHits(20));
            Run(12);
            lose = false;
            string held = Threat();
            SweepAt(Stopwatch.GetTimestamp() + 4 * Stopwatch.Frequency);
            Run(40);
            Expect("LostBreak", held == Tame && blades[replica].Blows.Count == 0 && Threat() == Danger && Worn(enemy) == "", $"the strike never arrives: {held}, then {Threat()}; {Blows} {Seat}");
        });
        Case("DeadBeforeTheBreak", () =>
        {
            // The host's hero kills it right after its blow. The guest's strike meets nobody.
            Fights(120, hp: 1000);
            HostBlow();
            Use(world.Host); Hit(Swing(5000, null, world.Host.Hero), enemy);
            OnGuest(() => GuestHits(20));
            Run(60);
            Expect("DeadBeforeTheBreak", enemy.onDieDone && replica.onDieDone && blades[replica].Hurt == 0, $"dead on both seats, {Blows}");
        });
        foreach (int rtt in Trips)
        {
            Case("LateRefusal", () =>
            {
                // The line stands still for 0.7 s behind the blow. An enemy that strikes a second after its broken wind-up would strike out of nowhere.
                Fights(rtt);
                HostBlow(early: rtt == 30 ? 1 : 0);
                AffectsOf(enemy).Add(28);
                OnGuest(() => GuestHits(20));
                Run(2);
                delay = _ => 700;
                Run(rtt * 60 / 2000 + 4);
                bool waits = Waiting?.Count is null or 1;
                Run(60 + rtt * 60 / 1000);
                bool gone = Outcomes().Last() == "none" && blades[replica].Hurt == 0 && Worn(replica) == "" && Waiting is null or { Count: 0 };
                string late = Count(Counters(), "broke brokeLate");
                delay = _ => 0;
                AffectsOf(enemy).Remove(28);
                Run(60);
                strikes = true; Run(1); strikes = false;
                Run(rtt * 60 / 2000 + 60);
                Expect("LateRefusal", Broken(replica) == 1 && waits && gone && late == "broke=1 brokeLate=0" && blades[replica].Hurt == 1, $"rtt={rtt}: the refusal comes 0.7 s late, waited={waits}, the blow is gone={gone} ({late}), the next one hurts; {Blows} {Seat}");
            });
            // The host refuses the strike, and before the blow is played the enemy stops being his copy. Nothing of his old attack may come any more.
            foreach (string end in new[] { "the host leaves the room", "the room is another one", "the registry begins anew" })
                Case("WaitingBlowEnds", () =>
                {
                    Fights(rtt);
                    HostBlow(early: rtt == 30 ? 1 : 0);
                    AffectsOf(enemy).Add(28);
                    OnGuest(() => GuestHits(20));
                    for (int i = 0; i < 40 && !(Waiting?.Count == 1 && toClient.Any(l => Rows(new[] { l.Line }, "hitres").Length != 0)); i++) Run(1);
                    if (toClient.FirstOrDefault(l => Rows(new[] { l.Line }, "hitres").Length != 0) is { Line: not null } answer) simNow = Math.Max(simNow, answer.Due);
                    Use(world.Client);
                    foreach (var line in Due(toClient)) Hand(world.Client, line);
                    Ms("ConsumeIncomingHostMobStates", guest); // takes the verdict, and the blow is played behind it
                    bool refused = Refused;
                    if (end.StartsWith("the host")) HostLeaves();
                    else if (end.StartsWith("the room")) FieldOf(ms, "s_levelIdentityToken").SetValue(null, Generation + 1);
                    else Ms("ResetMobTrackingLocked", "room");
                    bool empty = !end.StartsWith("the registry") || Waiting?.Count == 0;
                    Use(world.Client);
                    Ms("RunClientIncomingFrameConsume", guest);
                    Expect("WaitingBlowEnds", refused && empty && blades[replica].Blows.Count == 0 && Waiting?.Count == 0, $"rtt={rtt}, {end}: refused={refused}, {blades[replica].Blows.Count} blows of the old attack, {Waiting?.Count} still wait");
                });
        }
        Case("BrokenTwice", () =>
        {
            // The host refuses the first strike, and the second one counts.
            Fights(250);
            HostBlow();
            AffectsOf(enemy).Add(28);
            OnGuest(() => GuestHits(20));
            Run(3);
            blades[replica].Skill.chargeF = 20;
            OnGuest(() => GuestHits(30));
            for (int i = 0; i < 40 && Outcomes().Length == 0; i++) Run(1);
            AffectsOf(enemy).Remove(28);
            Run(40);
            var said = Outcomes();
            Expect("BrokenTwice", Broken(replica) == 2 && said.SequenceEqual(new[] { "none", "hit" }) && blades[replica].Hurt == 0, $"answers {string.Join(",", said)}: {Blows}");
        });
        foreach (int rtt in Trips)
            Case("BrokenLunge", () =>
            {
                // The host's enemy runs on until the strike arrives. The stunned one here does not run with it.
                Fights(rtt);
                hostWalk = .4;
                HostBlow();
                trackX.Clear();
                double from = X(replica);
                OnGuest(() => GuestHits(20));
                Run(Math.Max(2, rtt * 60 / 1000 - 2));
                double glide = trackX.Count == 0 ? 0 : trackX.Max(x => Math.Abs(x - from));
                hostWalk = 0;
                trackX.Clear(); from = X(replica);
                Run(150);
                double step = Worst(Moves(trackX, from).Select(Math.Abs));
                Expect("BrokenLunge", glide <= 12 && step < 12 && Math.Abs(Off) < 1, $"rtt={rtt}: it moves by {glide:0.#} px until the answer, afterwards at most {step:0.#} px in a step, end off={Off:0.##}");
            });
        Case("BreaksCounted", () =>
        {
            Fights(120);
            HostBlow();
            OnGuest(() => GuestHits(20));
            AfterTheAnswer(120);
            string gone = Count(Counters(), "broke brokeLate ccAttackDropped cc");
            Fights(120);
            HostBlow();
            AffectsOf(enemy).Add(28);
            OnGuest(() => GuestHits(20));
            AfterTheAnswer(120);
            string late = Count(Counters(), "broke brokeLate ccAttackDropped cc");
            Expect("BreaksCounted", gone == "broke=1 brokeLate=0 ccAttackDropped=1 cc=0" && late == "broke=1 brokeLate=1 ccAttackDropped=0 cc=0", $"g=COMBAT: {gone}, refused {late}");
        });
        insideDamage = null;
        onFrame = Age;
    }

    // ================= the phases of a boss =================
    // Boss.checkForLevelUp (#4456) in every fixed step: the level of a boss and the share of its health at which the next phase begins. Behemoth
    // (#11623), DookuBeast (#8890), Conjunctivius (#7518, her other phases end with a tentacle), Death (#10700), the eye of the Giant (#7884).
    static readonly Dictionary<Type, Dictionary<int, double>> fights = new()
    {
        [typeof(Behemoth)] = new() { [1] = .9, [2] = .8, [3] = .6, [4] = .45, [5] = .3 },
        [typeof(DookuBeast)] = new() { [1] = .65, [2] = .35 },
        [typeof(Beholder)] = new() { [1] = .9, [3] = .63, [5] = .31 },
        [typeof(Death)] = new() { [0] = .8, [1] = .6, [2] = .3 },
        [typeof(Giant)] = new() { [1] = .75, [2] = .5 }
    };
    static readonly List<(Mob Boss, double At)> roars = new(), shakes = new(), grown = new();
    static readonly Dictionary<Mob, int> skillsOf = new(ReferenceEqualityComparer.Instance);
    static bool busy; // the host's boss leaps or strikes, and its phase has to wait
    static bool freeAi; // the replica's AI is not locked, as in the fight with a second wrapper (T1-E)
    static bool eyeLate; // the keyframe of the Giant's eye has not come yet
    static bool scene; // the guest's own scene of this boss runs
    static bool Scene(ref bool __result) { __result = scene && current is { Host: false }; return false; }
    // What each class asks before it changes its phase by itself.
    static bool MayLevelUp(Peer peer, Boss boss) => peer.Host ? !busy : boss switch
    {
        // Eye.fixedUpdate (#7891) asks for the health of the eye only. This one stands for his eye too.
        Giant => !eyeLate,
        // Death.canLevelUp (#10721) does not ask for the AI. The base method (#4456) wants a target that lives, and a downed guest is none.
        Death => boss.nemesisTarget is { life: > 0 },
        // Boss.canLevelUp (#4446) and DookuBeast (#8935): a free AI, and the replica's one is locked.
        _ => freeAi
    };
    static void Roar(Boss boss) { roars.Add((boss, simNow)); shakes.Add((boss, simNow)); }
    static bool Roars(Boss __instance) { Roar(__instance); return false; }
    static bool Learns(Mob __instance) { if (__instance is Boss boss) skillsOf[boss] = boss.bossLevel; return false; }
    // Boss.bossLevelUp (#4448) with what the class adds: the shield of Behemoth (#11634) and of Death (#10718), the tentacles of Beholder (#7546).
    static bool LevelsUp(Boss __instance)
    {
        __instance.bossLevel++;
        skillsOf[__instance] = __instance.bossLevel;
        Roar(__instance);
        if (__instance is dc.en.mob.boss.Behemoth or Death) Affect(__instance, 28, 2);
        if (__instance is Beholder) grown.Add((__instance, simNow));
        return false;
    }
    static bool Longest(dc.Entity __instance, int __0, ref double __result) { __result = __instance is Mob m ? Math.Min(99999, Left(m, __0) / 60) : 0; return false; }
    static void Phases(Peer peer, double time)
    {
        Age(peer, time);
        foreach (var boss in Seats(peer).OfType<Boss>().ToArray())
        {
            if (!peer.Host) Ms("UpdateClientMobAiAuthority", boss);
            if (!fights.TryGetValue(boss.GetType(), out var steps) || !steps.TryGetValue(boss.bossLevel, out double share)) continue;
            if (boss.life > 0 && boss.life < share * boss.maxLife && MayLevelUp(peer, boss)) LevelsUp(boss);
        }
    }
    static void BossFight(int rtt, Type type, int? host = null, int? guest = null)
    {
        int first = fights.TryGetValue(type, out var steps) ? steps.Keys.First() : 1;
        onFrame = Age;
        Link(rtt, type: type);
        busy = freeAi = eyeLate = scene = false;
        enemy.nemesisTarget = world.Host.Hero; replica.nemesisTarget = world.Client.Hero;
        foreach (var (m, level) in new[] { (enemy, host ?? first), (replica, guest ?? first) }) { ((Boss)m).bossLevel = level; skillsOf[m] = level; }
        Run(30);
        roars.Clear(); shakes.Clear(); grown.Clear();
        onFrame = Phases;
    }
    static int RoarsOf(Mob m) => roars.Count(r => ReferenceEquals(r.Boss, m));
    static int LevelOf(Mob m) => ((Boss)m).bossLevel;
    static void HurtTo(double share) => OnHost(() => Hit(Swing(Math.Max(1, enemy.life - share * enemy.maxLife), null, world.Host.Hero), enemy));
    // When each boss had its shield, in frames from now, and how often it began. The last one is what is left on the guest's screen while the
    // host's has its last second.
    sealed record Shield(double Begin, double End, int Times);
    static (Shield Host, Shield Guest, double Blink) Watch(int frames)
    {
        var seen = new List<bool>[] { new(), new() };
        double blink = double.NaN;
        for (int i = 0; i < frames; i++)
        {
            Run(1);
            seen[0].Add(AffectsOf(enemy).Contains(28)); seen[1].Add(AffectsOf(replica).Contains(28));
            if (Left(enemy, 28) is > 20 and < 50 && AffectsOf(replica).Contains(28)) blink = Left(replica, 28) / 60;
        }
        Shield Of(List<bool> on) => new(on.IndexOf(true), on.LastIndexOf(true), on.Where((s, i) => s && (i == 0 || !on[i - 1])).Count());
        return (Of(seen[0]), Of(seen[1]), blink);
    }
    static bool Follows(Shield host, Shield guest, int rtt) => host.Times == 1 && guest.Times == 1 &&
        guest.Begin - host.Begin is >= 0 and var begin && begin * 1000 / 60 <= rtt / 2 + 60 && guest.End - host.End is >= 0 and var end && end * 1000 / 60 <= rtt / 2 + 180;
    static string Told(Shield s) => $"{s.Begin} to {s.End} ({s.Times}x)";

    static void BossPhases()
    {
        foreach (int rtt in Trips)
        {
            Case("ConciergePhases", () =>
            {
                // T1-E and F: 13 of 18 phases without a shield and a roar on the guest's screen, and no attack of a later phase ever hurt him.
                BossFight(rtt, typeof(Behemoth));
                var bad = new List<string>();
                var steps = fights[typeof(Behemoth)].Values.ToArray();
                for (int phase = 0; phase < steps.Length; phase++)
                {
                    HurtTo(steps[phase] - .02);
                    roars.Clear();
                    var (host, guestOne, blink) = Watch(200);
                    double late = RoarsOf(replica) == 1 ? roars.First(r => ReferenceEquals(r.Boss, replica)).At - roars.First(r => ReferenceEquals(r.Boss, enemy)).At : double.NaN;
                    if (!(Follows(host, guestOne, rtt) && RoarsOf(enemy) == 1 && RoarsOf(replica) == 1 && late <= rtt / 2 + 60 && LevelOf(replica) == phase + 2 && skillsOf[replica] == phase + 2 && blink <= 1))
                        bad.Add($"phase {phase + 2}: shield host {Told(host)} guest {Told(guestOne)}, roars {RoarsOf(replica)} after {late:0} ms, its attacks are those of phase {skillsOf[replica]}, {blink:0.##} s left in the last second");
                }
                Expect("ConciergePhases", bad.Count == 0, $"rtt={rtt}: " + (bad.Count == 0 ? "5 of 5 phases with shield, one roar and their attacks" : $"{steps.Length - bad.Count} of 5, {string.Join("; ", bad)}"));
            });
            Case("StrikesOnTheShield", () =>
            {
                // Offline a strike on the shield does nothing, and no number promises anything.
                BossFight(rtt, typeof(Behemoth));
                HurtTo(.88);
                Run(rtt * 60 / 2000 + 12);
                int rows = GuestRows.Length, shown = numbers.Count;
                for (int i = 0; i < 5; i++) { OnGuest(() => GuestHits(346)); Run(15); }
                bool quiet = GuestRows.Length == rows && numbers.Skip(shown).All(n => n.Shown == 0);
                Run(120);
                int life = enemy.life;
                OnGuest(() => GuestHits(346));
                Run(rtt * 60 / 1000 + 6);
                Expect("StrikesOnTheShield", quiet && enemy.life == life - 346 && Outcomes().LastOrDefault() == "hit", $"rtt={rtt}: numbers on the shield={string.Join(",", numbers.Skip(shown).Select(n => n.Shown))}, sent {GuestRows.Length - rows}, the first one behind it counts");
            });
            Case("PhaseByItself", () =>
            {
                // The replica has changed its phase by itself, before the host's boss was free to do so. The host then has the last word about the shield.
                BossFight(rtt, typeof(Behemoth));
                busy = true; freeAi = true;
                HurtTo(.88);
                Run(rtt * 60 / 2000 + 30);
                bool first = RoarsOf(replica) == 1 && RoarsOf(enemy) == 0;
                bool open = !AffectsOf(replica).Contains(28);
                busy = false;
                var (host, guestOne, _) = Watch(200);
                Expect("PhaseByItself", first && open && Follows(host, guestOne, rtt) && RoarsOf(enemy) == 1 && RoarsOf(replica) == 1 && LevelOf(replica) == 2,
                    $"rtt={rtt}: first={first}, no shield before the host's={open}, then host {Told(host)} guest {Told(guestOne)}, roars host {RoarsOf(enemy)} guest {RoarsOf(replica)}, phase {LevelOf(replica)}");
            });
            Case("PhaseByItselfLater", () =>
            {
                // And the other way round: its AI is free for a moment when the host has told of the phase already.
                foreach (var type in new[] { typeof(Behemoth), typeof(DookuBeast) })
                {
                    BossFight(rtt, type);
                    HurtTo(fights[type][1] - .02);
                    Run(rtt * 60 / 2000 + 30);
                    int heard = RoarsOf(replica);
                    freeAi = true;
                    Run(60);
                    Expect("PhaseByItselfLater", heard == 1 && RoarsOf(replica) == 1 && RoarsOf(enemy) == 1 && LevelOf(replica) == LevelOf(enemy), $"rtt={rtt} {type.Name}: roars {heard}, and later {RoarsOf(replica)}, phase {LevelOf(replica)}");
                }
            });
            foreach (var type in new[] { typeof(Behemoth), typeof(DookuBeast), typeof(Death), typeof(Giant) })
                foreach (bool alone in new[] { true, false })
                    Case("EachPhaseOnce", () =>
                    {
                        // Every phase of the fight, for a copy that can change it by itself and for one that cannot: a locked AI, a downed guest, an eye
                        // whose health comes later.
                        BossFight(rtt, type);
                        freeAi = alone; eyeLate = !alone;
                        if (!alone) replica.nemesisTarget = null!;
                        bool shield = type == typeof(Behemoth) || type == typeof(Death);
                        var bad = new List<string>();
                        foreach (var (level, share) in fights[type])
                        {
                            HurtTo(share - .02);
                            roars.Clear();
                            var (host, guestOne, _) = Watch(170);
                            double late = RoarsOf(replica) == 1 && RoarsOf(enemy) == 1 ? roars.First(r => ReferenceEquals(r.Boss, replica)).At - roars.First(r => ReferenceEquals(r.Boss, enemy)).At : double.NaN;
                            if (!(late <= rtt / 2 + 60 && LevelOf(replica) == level + 1 && skillsOf[replica] == level + 1 && (shield ? Follows(host, guestOne, rtt) : guestOne.Times == 0)))
                                bad.Add($"level {level + 1}: roars host {RoarsOf(enemy)} guest {RoarsOf(replica)} after {late:0} ms, the guest's level {LevelOf(replica)}, shield host {Told(host)} guest {Told(guestOne)}");
                        }
                        Expect("EachPhaseOnce", bad.Count == 0, $"rtt={rtt} {type.Name}, his copy can do it by itself={alone}: " + (bad.Count == 0 ? $"{fights[type].Count} phases with one roar each" : string.Join("; ", bad)));
                    });
            foreach (int length in new[] { 40, 200, 330 })
                Case("PhaseInAScene", () =>
                {
                    // The guest is still in the scene of this boss when the host's one changes its phase, in the longest one twice. He sees what is left
                    // of it afterwards.
                    BossFight(rtt, typeof(Behemoth));
                    scene = true;
                    HurtTo(.88);
                    int seen = 0, phases = length == 330 ? 2 : 1;
                    for (int i = 0; i < length; i++) { if (i == 130 && phases == 2) HurtTo(.78); Run(1); if (AffectsOf(replica).Contains(28)) seen++; }
                    bool quiet = RoarsOf(replica) == 0 && seen == 0 && LevelOf(replica) == 1;
                    scene = false;
                    double over = simNow;
                    var (host, guestOne, _) = Watch(200);
                    double late = RoarsOf(replica) == 1 ? roars.First(r => ReferenceEquals(r.Boss, replica)).At - over : double.NaN;
                    bool shield = length == 40 ? guestOne.Times == 1 && guestOne.End >= host.End && guestOne.End - host.End <= (rtt / 2 + 180) * 60 / 1000 : guestOne.Times == 0;
                    Expect("PhaseInAScene", quiet && shield && late <= 120 && RoarsOf(enemy) == phases && LevelOf(replica) == 1 + phases,
                        $"rtt={rtt}, a scene of {length} frames: nothing in it={quiet}, then {RoarsOf(replica)} roars, {late:0} ms behind it, level {LevelOf(replica)}, shield host {Told(host)} guest {Told(guestOne)}");
                });
            Case("ConjunctiviusRoars", () =>
            {
                BossFight(rtt, typeof(Beholder));
                var heard = new List<int>();
                // By her health, by the last tentacle (#7543), and by her health again.
                foreach (Action next in new Action[] { () => HurtTo(.88), () => OnHost(() => LevelsUp((Boss)enemy)), () => HurtTo(.61) }) { next(); Run(rtt * 60 / 2000 + 40); heard.Add(RoarsOf(replica)); }
                Expect("ConjunctiviusRoars", heard.SequenceEqual(new[] { 1, 2, 3 }) && RoarsOf(enemy) == 3 && !grown.Any(g => ReferenceEquals(g.Boss, replica)) && LevelOf(replica) == 1,
                    $"rtt={rtt}: roars {string.Join(",", heard)}, the host's {RoarsOf(enemy)}, tentacles of its own {grown.Count(g => ReferenceEquals(g.Boss, replica))}");
            });
            Case("ConjunctiviusByHerself", () =>
            {
                // This replica has come to phase 2 by itself, and its last tentacle dies behind the keyframe. Then it roars by itself too (#7543).
                BossFight(rtt, typeof(Beholder), host: 2, guest: 2);
                OnHost(() => LevelsUp((Boss)enemy));
                Run(rtt * 60 / 2000 + 20);
                int before = RoarsOf(replica);
                Use(world.Client); LevelsUp((Boss)replica);
                Run(30);
                Expect("ConjunctiviusByHerself", before == 0 && RoarsOf(replica) == 1 && RoarsOf(enemy) == 1 && LevelOf(replica) == 3, $"rtt={rtt}: roars {before}, and with the last tentacle {RoarsOf(replica)}");
            });
            foreach (var type in new[] { typeof(Collector), typeof(Queen) })
                Case("LongShield", () =>
                {
                    // While the Collector drinks (#7671), and in the slice phase of a Boss Rush Queen (#8707), the shield has no end of its own, and nobody
                    // roars. A bubble that blinks says "one second left" (#902).
                    BossFight(rtt, type);
                    OnHost(() => Affect(enemy, 28, 99999));
                    Run(rtt * 60 / 2000 + 12);
                    double least = double.PositiveInfinity;
                    for (int i = 0; i < 960; i++) { Run(1); least = Math.Min(least, Left(replica, 28) / 60); }
                    OnHost(() => { AffectsOf(enemy).Remove(28); Ended(enemy, 28); });
                    Run(rtt * 60 / 2000 + 12);
                    Expect("LongShield", least > 1 && !AffectsOf(replica).Contains(28) && RoarsOf(replica) == 0, $"rtt={rtt} {type.Name}: for 16 s, never less than {least:0.##} s left on the guest's screen, gone with the host's={!AffectsOf(replica).Contains(28)}");
                });
        }
        Case("ShieldOfAScene", () =>
        {
            // The guest's own scene gives its boss a shield. The host's boss has none, but its keyframes have to wait until the scene is over.
            BossFight(60, typeof(Collector));
            scene = true;
            Use(world.Client); Affect(replica, 28, 5);
            Run(60);
            bool kept = AffectsOf(replica).Contains(28);
            scene = false;
            Run(12);
            Expect("ShieldOfAScene", kept && !AffectsOf(replica).Contains(28), $"in the scene={kept}, behind it={AffectsOf(replica).Contains(28)}");
        });
        Case("OwnShieldEnds", () =>
        {
            // A replayed skill of the Collector (#29184) gives the replica a shield for ever, and only his own AI would end it (#7672).
            foreach (var type in new[] { typeof(Collector), typeof(Queen) })
            {
                BossFight(60, type);
                Use(world.Client); Affect(replica, 28, 99999);
                Run(30);
                Expect("OwnShieldEnds", !AffectsOf(replica).Contains(28), $"{type.Name}: the host's boss has none, so the strikes count: shield={AffectsOf(replica).Contains(28)}");
            }
        });
        Case("JoinsLate", () =>
        {
            // The first keyframe that this replica sees says phase 4. Nothing has changed before his eyes.
            onFrame = Age;
            Link(60, type: typeof(Behemoth));
            foreach (var m in new[] { enemy, replica }) { ((Boss)m).bossLevel = 1; skillsOf[m] = 1; }
            ((Boss)enemy).bossLevel = 4;
            ((IEnumerable)FieldOf(Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossStateSync", true)!, "LastAppliedBossPhase").GetValue(null)!).GetType().GetMethod("Clear")!
                .Invoke(FieldOf(Mod.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossStateSync", true)!, "LastAppliedBossPhase").GetValue(null), null);
            roars.Clear();
            onFrame = Phases;
            Run(60);
            Expect("JoinsLate", RoarsOf(replica) == 0 && LevelOf(replica) == 4 && skillsOf[replica] == 4, $"roars {RoarsOf(replica)}, phase {LevelOf(replica)}, attacks of phase {skillsOf[replica]}");
        });
        Case("ShieldWithoutAHost", () =>
        {
            // The line is dead behind the first keyframe. The shield ends by its own time.
            BossFight(60, typeof(Behemoth));
            HurtTo(.88);
            for (int i = 0; i < 40 && !AffectsOf(replica).Contains(28); i++) Run(1);
            bool began = AffectsOf(replica).Contains(28);
            delay = _ => 1e9;
            Run(150);
            Expect("ShieldWithoutAHost", began && !AffectsOf(replica).Contains(28), $"began={began}, after 2.5 s shield={AffectsOf(replica).Contains(28)}");
        });
        Case("DeadBossIsLeftAlone", () =>
        {
            BossFight(60, typeof(Behemoth));
            Use(world.Client);
            replica.life = 0;
            Ms("ApplyAuthoritativeAffectState", world.NetId, replica, "28.bb:1.bp:3");
            Expect("DeadBossIsLeftAlone", RoarsOf(replica) == 0 && !AffectsOf(replica).Contains(28) && LevelOf(replica) == 1, $"roars {RoarsOf(replica)} {Seat}");
        });
        onFrame = Age;
    }

    static void InstallFeel()
    {
        // The rows of the attack need the real replay, which InstallControl has replaced.
        patches.Unpatch(ms.GetMethod("ProcessClientMobAttackIntent", Any)!, HarmonyPatchType.Prefix, patches.Id);
        FieldsOn(typeof(Boss), "bossLevel ready");
        Replace(typeof(dc.Entity).GetMethod("getHighestAffectDurationS"), nameof(Longest));
        Replace(typeof(Mob).GetMethod("interruptSkills", Type.EmptyTypes), nameof(Skip));
        Replace(ms.GetMethod("RetireClientBeholderTentacles", Any), nameof(Skip));
        Replace(typeof(DeadCellsMultiplayerMod.ModEntry).GetMethod("IsLocalBossIntroCineActive", Any), nameof(Scene));
        foreach (var type in new[] { typeof(Boss), typeof(Behemoth), typeof(DookuBeast), typeof(Beholder), typeof(Death), typeof(Giant) })
        {
            if (type.GetMethod("bossLevelUp", Inst | BindingFlags.DeclaredOnly) is { } up) Replace(up, nameof(LevelsUp));
            if (type.GetMethod("onScream", Inst | BindingFlags.DeclaredOnly) is { } roar) Replace(roar, nameof(Roars));
            if (type.GetMethod("initSkills", Inst | BindingFlags.DeclaredOnly) is { } skills) Replace(skills, nameof(Learns));
        }
        Replace(typeof(Mob).GetMethod("initSkills", Inst | BindingFlags.DeclaredOnly), nameof(Learns));
    }

    public static int GuestFeelTests()
    {
        Install();
        InstallOwnership();
        InstallVerdicts();
        InstallImpulse();
        InstallGuestEnemies();
        InstallSkills();
        InstallControl();
        InstallFeel();
        popNumber = PopNumber;
        BrokenAttacks();
        BossPhases();
        Console.WriteLine($"GuestFeel mask={(mask ? "on" : "off")} cases={passed + failed} failures={failed}");
        return failed;
    }
}
