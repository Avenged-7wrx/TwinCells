// The Clock Tower Automaton is an ordinary mob. Its two attacks are plain OldSkills (#7489).
using System;
using System.Collections.Generic;
using System.Linq;
using dc.en;
using dc.en.mob;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static partial class BossCueChecks
{
    static readonly List<int> directions = new();
    static Tower? tower;
    enum Contact { None, Hit, Block }

    sealed class Tower
    {
        public int Pick;
        public Contact Contact;
        public double Remaining, End, Block, SmokeTry;
        public bool Opponent, InMovement;
        public readonly List<int> Flights = new();
    }

    static void TowerNative()
    {
        Route(typeof(Mob), "getAiLockS");
        Stub(typeof(MS), "HasValidLivingPlayerCombatTarget", nameof(No)); // on-screen visibility admits the pose
        // Keep the actual nested calls. #7496 calls the hooked #1130, returns from it, then tests for a natural end.
        // Cut #950 after movement and #949 after horizontal collision, leaving out vertical physics and status effects.
        foreach (int id in new[] { 809, 826, 827, 831, 859, 862, 864, 996, 998, 1055, 1098, 1630, 1894, 1895, 3163, 3179, 3183,
            7490, 7491, 7492, 7493, 7498, 7499, 7501, 7503, 7506, 7507, 8294, 8297, 8298, 8299 }) Vm.Native.Add(id);
        Vm.Modelled[1130] = a =>
        {
            Product("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(mob =>
            {
                if (tower!.End == frame - 2 && !Locked(mob)) Ran("free next step");
                Vm.Run(1130, 0, 240, mob); // Entity.fixedUpdate and aiLocked -> behaviourAi
                Vm.Run(1130, 1128, 1181, mob); // hidden, revealer loop, outside the brain lock
            }), a[0]);
            return null;
        };
        Vm.Modelled[950] = a => Vm.Run(950, 0, 254, a);
        Vm.Modelled[949] = a =>
        {
            var t = tower!;
            var mob = (Mob)a[0]!;
            if (t.Remaining != 0)
            {
                // Model the jump motor only. The signed distance comes from #28912 via #28915.
                mob.dx = Math.Clamp(t.Remaining, -1, 1);
                t.Remaining -= mob.dx;
                Vm.Of(mob)["tempFrict"] = t.Remaining == 0 ? 0d : 1d;
            }
            Vm.Of(mob.spr)["x"] = (mob.cx + mob.xr) * 24;
            Vm.Of(hero.spr)["x"] = (hero.cx + hero.xr) * 24;
            t.InMovement = true;
            try { return Vm.Run(949, 0, 1765, a); }
            finally { t.InMovement = false; }
        };
        Vm.Modelled[21239] = a =>
        {
            var t = tower!;
            t.Remaining = Convert.ToDouble(a[1]);
            t.Flights.Add((int)t.Remaining);
            return true;
        };
        Vm.Modelled[7494] = a =>
        {
            tower!.Remaining = 0;
            tower.End = frame;
            Ran(a[1] is true ? "forced end" : "natural end");
            return Vm.Run(7494, 0, int.MaxValue, a);
        };
        // SafeCast to ArrayDyn in #7490 keeps the same backing list in the fixture.
        Vm.Modelled[695] = a => Vm.List(a[0]!).Count;
        Vm.Modelled[696] = a => Vm.List(a[0]!)[(int)a[1]!];
        Vm.Modelled[6316] = a => (int)a[0]! == 2 ? tower!.Pick : 0;
        Vm.Modelled[6320] = a => Math.Min(Convert.ToDouble(a[0]), Convert.ToDouble(a[1]));
        // One opponent. #7492 does the area, facing and per-target cooldown checks before calling hit.
        Vm.Modelled[4486] = a => { tower!.Opponent = tower.Contact != Contact.None; return a[0]; };
        Vm.Modelled[4487] = _ => tower!.Opponent;
        Vm.Modelled[4488] = _ => { tower!.Opponent = false; return hero; };
        Vm.Modelled[6976] = a =>
        {
            Require(tower!.InMovement && a[1] == hero, "hit outside #949");
            if (tower.Contact == Contact.Block)
            {
                Vm.Of(a[0]!)["hitResult"] = Vm.GlobalAt(4102); // HitResult.Block
                tower.Block = frame;
            }
            else hero.life -= (int)Vm.Of(a[0]!)["baseDmg"]!;
            Ran("contact");
            return null;
        };
        var prepare = Vm.Modelled[1504];
        Vm.Modelled[1504] = a =>
        {
            var skill = (OldSkill)a[0]!;
            if (skill.owner is not TimeKeeperBot bot || (bool)Product("IsClientNetworkAttackReplayAllowed", bot)!) return prepare(a);
            string id = skill.id.ToString();
            if (id == "smokeBomb")
            {
                Require(bot.smokebombDest != null, "#7490 did not select a destination");
                tower!.SmokeTry = frame;
            }
            Ran("tried " + id);
            var result = prepare(a);
            if (result is true) Ran("prepared " + id);
            return result;
        };
        var play = Vm.Modelled[1182];
        Vm.Modelled[1182] = a => { Ran("clip " + a[1]); return play(a); };
        Vm.Modelled[2914] = a => { Ran("audio " + a[^1]); return null; };
    }

    // A flat floor, an optional wall or room seam, and a second landing for #7490. Both native map lookups
    // and #28912 read these same arrays, including the collision bit just beyond either end of the platform.
    static void Floor(int right = 46, bool wall = false, int seam = 64, bool platform = true)
    {
        const int width = 64, height = 18, count = width * height;
        var map = Vm.New("level.LevelMap");
        Vm.Of(level)["map"] = map;
        var row = Vm.Of(map);
        row["wid"] = width; row["hei"] = height;
        var rooms = new[] { Vm.New("level.Room"), Vm.New("level.Room") };
        for (int i = 0; i < rooms.Length; i++) Vm.Of(rooms[i])["id"] = i;
        row["rooms"] = Vm.Array_(rooms);
        var cells = row["cellToRoom"] = Vm.New("hl.types.ArrayBytes_Int");
        var walls = row["collisions"] = Vm.New("hl.types.ArrayBytes_Int");
        var grid = row["platformGrid"] = Vm.Array_(new object?[count]);
        for (int i = 0; i < count; i++)
        {
            Vm.List(cells).Add(i % width < seam ? 0 : 1);
            Vm.List(walls).Add(0);
        }
        void Add(int left, int end, int y)
        {
            var pf = Vm.New("level.Platform");
            var data = Vm.Of(pf);
            data["lMap"] = map; data["walkY"] = y; data["left"] = left; data["wid"] = end - left + 1;
            for (int x = left; x <= end; x++)
            {
                Vm.List(grid)[y * width + x] = pf;
                Vm.List(walls)[(y + 1) * width + x] = 1;
            }
        }
        if (platform) Add(6, right, 10);
        Add(15, 30, 5);
        if (wall) Vm.List(walls)[10 * width + right + 1] = 1;
    }

    static TimeKeeperBot Bot(NetRole role, Contact contact = Contact.None)
    {
        Seat(role);
        tower = new Tower { Contact = contact };
        Floor();
        var bot = Enemy<TimeKeeperBot>("en.mob.TimeKeeperBot.initSkills");
        Vm.Of(bot)["maxStep"] = .25;
        Vm.Of(bot)["ignoreGround"] = null;
        Vm.Of(bot)["collisionMode"] = new Vm.Value { Index = 0 };
        hero.cx = 24;
        Vm.Of(hero)["radius"] = 10d;
        return bot;
    }

    static void Quiet(TimeKeeperBot bot)
    {
        Require(Times("prepared dash") == 0 && Times("prepared smokeBomb") == 0, "an autonomous preparation succeeded");
        Require(!Flag(bot, "isDashing") && Charged(bot) == null, "an attack is still running");
        Require(Locked(bot) && Times("free next step") == 0, "brain still free at the next step");
        Require(bot.smokebombDest == null, "the refused destination survived");
        Require(Times("smokeBomb") == 0 && Times("clip slashStartVanish") + Times("clip riseVanish") == 0, "a smoke bomb ran");
        Require(NullAccess.All.Count == 0, string.Join(", ", NullAccess.All));
    }

    // #7493 picks one or two. Three needs a second selection. #7494 makes the middle
    // preparation itself and the host hook must send it too, including the change of direction.
    static (double At, string Cue, int Dir)[] HostDashes(int count)
    {
        var bot = Bot(NetRole.Host);
        double start = frame - 1;
        tower!.Pick = count == 1 ? 0 : 1;
        Vm.Call(7493, bot);
        for (int i = 0; i < 400 && Times("natural end") < count; i++)
        {
            Tick();
            if (count == 3 && Times("natural end") == 2 && Times("tried dash") == 2)
            {
                tower.Pick = 0;
                Vm.Call(7493, bot);
            }
        }
        Require(Times("natural end") == count && Times("dash") == count && Times("prepared dash") == count,
            $"the host dashed {Times("dash")} times");
        Require(tower.Flights.SequenceEqual(new[] { 15, -15, 15 }.Take(count)), "host distances " + string.Join(", ", tower.Flights));
        Require(wire.Select(w => w.Cue).SequenceEqual(Enumerable.Repeat(new[] { "@oldprep:dash", "@oldexec:dash" }, count).SelectMany(p => p)),
            "sent " + string.Join(", ", wire));
        return wire.Select((w, i) => (w.At - start, w.Cue, directions[i])).ToArray();
    }

    static void FollowUp(TimeKeeperBot bot)
    {
        // A later smoke cue has no place of its own. It must not reuse a place chosen at the block.
        int x = bot.cx, y = bot.cy;
        Cue(bot, "@oldprep:smokeBomb");
        Pass(55);
        Require(bot.cx == x && bot.cy == y && Times("smokeBomb") == 0, "a late cue used the old destination");
        int before = Times("dash");
        tower!.Contact = Contact.None;
        Floor();
        Vm.Call(859, bot, 20, 10, .5, 1d);
        // Let #950 refresh #809's cached platform after the change of floor.
        Pass(2);
        var pf = Vm.Call(809, bot);
        Require(pf != null && ReferenceEquals(Vm.Of(pf)["lMap"], Vm.Of(level)["map"]), "stale platform");
        Cue(bot, "@oldprep:dash", -1);
        Require(Charged(bot) == "dash" && bot.dir == -1, "the next cue did not set its own charge and facing");
        Pass(120);
        Require(Times("dash") == before + 1 && tower.Flights.Last() == -14, "the next cue did not finish its dash");
        Quiet(bot);
    }

    static void Endings()
    {
        foreach (var contact in new[] { Contact.None, Contact.Hit, Contact.Block })
            Row($"Automaton: {contact}, no attack in this step or later, next cue runs", () =>
            {
                var bot = Bot(NetRole.Client, contact);
                Pass(4);
                Cue(bot, "@oldprep:dash");
                for (int i = 0; i < 120 && tower!.End == 0; i++) Tick();
                Require(tower!.End == frame, "no native end");
                Require(Times("contact") == (contact == Contact.None ? 0 : 1), "wrong number of contacts");
                Require(HeroLife() == (contact == Contact.Hit ? 989 : 1000), "unexpected damage");
                if (contact == Contact.Block)
                    Require(tower.Block == frame && tower.SmokeTry == frame && Times("forced end") == 1,
                        "the block did not reach #7490:475 in the same step");
                else Require(Times("natural end") == 1, "ordinary contact must still travel to its natural end");
                Require(Charged(bot) == null && bot.smokebombDest == null, "native step left " + Charged(bot) + " or its destination");
                Require(bot.dir == 1 && Times("clip slashStart") == 0, "turned around or started another wind-up");
                Require(bot.dx == 0 && Times("dash") == 1, "did not stop after one dash");
                Pass(100);
                Quiet(bot);
                FollowUp(bot);
            });

        foreach (var (test, edge, wall, seam, platform, distance) in new[]
        {
            ("no platform", 46, false, 64, false, 0),
            ("no room here", 46, false, 20, true, 0),
            ("two cells to room boundary", 46, false, 23, true, 0),
            ("three cells to room boundary", 46, false, 24, true, 3),
            ("five cells to wall", 25, true, 64, true, 0),
            ("six cells to wall", 26, true, 64, true, 3),
            ("five cells to open edge", 25, false, 64, true, 5)
        })
            Row("Automaton: " + test + ", lock and next cue", () =>
            {
                var bot = Bot(NetRole.Client);
                Floor(edge, wall, seam, platform);
                if (test == "no room here") Vm.List(Vm.Of(Vm.Of(level)["map"]!)["cellToRoom"]!)[10 * 64 + 20] = -1;
                Pass(4);
                Cue(bot, "@oldprep:dash");
                Require(Times("forced end") == (distance == 0 ? 1 : 0), "wrong native interrupt decision");
                Require(sounds.Count(s => s == "charge dash") == (distance == 0 ? 0 : 1), "wrong charge sound");
                Pass(110);
                Require(tower!.Flights.SequenceEqual(distance == 0 ? Array.Empty<int>() : new[] { distance }), "distances " + string.Join(", ", tower.Flights));
                Quiet(bot);
                FollowUp(bot);
            });
    }

    static void Reveal(TimeKeeperBot bot)
    {
        Vm.Of(bot)["hidden"] = true;
        Vm.Of(bot)["revealDurationS"] = 1d;
        Vm.Map(Vm.Of(level)["entitiesByClass"]!)[60929] = Vm.Array_(hero);
        Tick(); Tick();
        Require(!Flag(bot, "hidden") && Times("tried dash") == 1, "no #7507 -> #7499 -> #7493");
        Require(Times("clip slashStart") == 1 && Times("audio enm_rise") == 1, "missing or repeated reveal");
    }

    static void NativeOwner(NetRole role)
    {
        var bot = Bot(role);
        if (role == NetRole.Client) typeof(MS).GetField("s_ownedRoom", Any)!.SetValue(null, level.HashlinkPointer);
        try
        {
            Require((bool)Product("GuestOwns", bot)! == (role == NetRole.Client), "unexpected owner");
            tower!.Pick = 1;
            Reveal(bot);
            Require(Charged(bot) == "dash" && bot.dashCount == 2, "native choice was overwritten");
            for (int i = 0; i < 300 && Times("smokeBomb") == 0; i++) Tick();
            Require(Times("dash") == 2 && Times("natural end") == 2 && Times("clip slashStart") == 2, "native dash pair was changed");
            Require(Times("smokeBomb") == 1 && bot.cy == 5 && Flag(bot, "hidden"), "native smoke bomb did not move him");
            Require(role == NetRole.Host ? wire.Count == 6 : wire.Count == 0, "wrong outgoing cues");
        }
        finally { typeof(MS).GetField("s_ownedRoom", Any)!.SetValue(null, IntPtr.Zero); }
    }

    // Both native skills use #1504. Exercise the other preparation hook and the queue explicitly too.
    static void PreparationContexts()
    {
        var bot = Bot(NetRole.Client);
        var other = Enemy<TimeKeeperBot>("en.mob.TimeKeeperBot.initSkills");
        var aimed = Hook<Func<Hook_OldMobSkill.orig_prepareOnOwnerTarget, OldMobSkill, bool?, int?, bool>>("Hook_OldMobSkill_prepareOnOwnerTarget");
        var plain = Hook<Func<Hook_OldSkill.orig_prepare, OldSkill, int?, bool>>("Hook_OldSkill_prepare");
        var skill = Vm.New<OldMobSkill>();
        Vm.Of(skill)["id"] = "dash";
        void Allowed(Mob owner, bool expected)
        {
            Vm.Of(skill)["owner"] = owner;
            Require(aimed((_, _, _) => true, skill, null, null) == expected, "wrong prepareOnOwnerTarget decision");
            Require(plain((_, _) => true, skill, null) == expected, "wrong prepare decision");
        }
        Allowed(bot, false);
        foreach (var context in new[] { "WithClientNetworkQueuedAttackContext", "WithClientNetworkAttackReplayContext" })
        {
            Product(context, bot, (Action)(() => { Allowed(bot, true); Allowed(other, false); }));
            Allowed(bot, false);
        }
    }

    static void Automatons()
    {
        TowerNative();
        for (int count = 1; count <= 3; count++)
        {
            (double At, string Cue, int Dir)[]? cues = null;
            Row($"Automaton: host sends both cues for {count} {(count == 1 ? "dash" : "dashes")}", () => cues = HostDashes(count));
            if (cues == null) continue;
            foreach (int trip in new[] { 30, 86, 250 })
                Row($"Automaton: {count} host {(count == 1 ? "dash" : "dashes")}, {trip} ms", () =>
                {
                    var bot = Bot(NetRole.Client);
                    Pass(4);
                    double from = frame + trip * .03;
                    int next = 0;
                    for (int i = 0; i < 450; i++) Tick(() =>
                    {
                        while (next < cues.Length && from + cues[next].At <= frame)
                        {
                            var packet = cues[next++];
                            Cue(bot, packet.Cue, packet.Dir);
                        }
                    });
                    Require(next == cues.Length && Times("dash") == count, $"{count} came, {Times("dash")} ran");
                    Require(tower!.Flights.SequenceEqual(new[] { 15, -15, 15 }.Take(count)), "wrong direction or distance");
                    Require(Times("natural end") == count && sounds.Count(s => s == "release dash") == count, "a cue did not finish");
                    Quiet(bot);
                });
        }
        Endings();
        Row("Automaton: reveal without a cue prepares nothing", () =>
        {
            var bot = Bot(NetRole.Client);
            Pass(4);
            tower!.Pick = 1;
            Reveal(bot);
            Require(Charged(bot) == null && sounds.Count == 0 && bot.dashCount == 1, "reveal left a charge, sound or dash count");
            Pass(100);
            Require(Times("dash") == 0, "reveal launched a dash");
            Quiet(bot);
            FollowUp(bot);
        });
        Row("Automaton: block replaces an old point, no destination left for a later cue", () =>
        {
            var bot = Bot(NetRole.Client, Contact.Block);
            Pass(4);
            Smoke.Brain(bot);
            var old = bot.smokebombDest;
            Cue(bot, "@oldprep:dash");
            for (int i = 0; i < 120 && tower!.End == 0; i++) Tick();
            Require(tower!.Block == frame && tower.SmokeTry == frame && Convert.ToInt32(Vm.Of(old!)["cy"]) == 5,
                "#7490 did not overwrite the old point");
            Require(bot.smokebombDest == null, "the refused point survived");
            FollowUp(bot);
        });
        Row("Automaton: a cued smoke bomb keeps its destination through an extra prepare", () =>
        {
            var bot = Bot(NetRole.Client);
            Pass(4);
            Smoke.Brain(bot);
            Cue(bot, "@oldprep:smokeBomb");
            Pass(8);
            Require(Charged(bot) == "smokeBomb", "no charge to preserve");
            Require(Vm.Call(1504, Skill(bot, "smokeBomb"), null) is false, "took a second preparation");
            Pass(60);
            Require(Times("smokeBomb") == 1 && bot.cx == 33 && bot.cy == 10 && Charged(bot) == null, "cued smoke bomb lost");
        });
        Row("Automaton: a block during a cued smoke charge cannot change its destination", () =>
        {
            var bot = Bot(NetRole.Client, Contact.Block);
            hero.cx = 30;
            Pass(4);
            Smoke.Brain(bot);
            Cue(bot, "@oldprep:dash");
            for (int i = 0; i < 80 && !Flag(bot, "isDashing"); i++) Tick();
            Require(Flag(bot, "isDashing") && tower!.Block == 0, "no moving dash");
            Cue(bot, "@oldprep:smokeBomb");
            Require(Charged(bot) == "smokeBomb", "no second cue during the dash");
            Pass(80);
            Require(tower!.Block > 0 && tower.Block == tower.SmokeTry, "#7490 did not run at the block");
            Require(Times("smokeBomb") == 1 && bot.cx == 33 && bot.cy == 10, $"cued destination changed to {bot.cx},{bot.cy}");
        });
        Row("Automaton: a host pose replaces the reveal facing and wind-up", () =>
        {
            var bot = Bot(NetRole.Client);
            Pose(bot, "idle");
            Pass(3);
            hero.cx = 16;
            bot.dir = -1;
            Reveal(bot);
            Pose(bot, "idle");
            Pass(4);
            Require(bot.dir == 1 && Group(bot) == "idle", $"the copy kept {Group(bot)} facing {bot.dir}");
            Quiet(bot);
        });
        Row("Automaton: an unsynchronised actor keeps its own skills", () =>
        {
            var bot = Bot(NetRole.Client);
            Vm.Of(bot)["$local"] = true;
            Vm.Call(7493, bot);
            Require(Charged(bot) == "dash", "a local dash was refused");
            Pass(150);
            Require(Times("dash") == 1 && Times("smokeBomb") == 1, "the native sequence stopped");
        });
        Row("Automaton: both preparations require the same actor's cue or queue", PreparationContexts);
        Row("Automaton: host reveals, dashes twice and vanishes", () => NativeOwner(NetRole.Host));
        Row("Automaton: guest owner reveals, dashes twice and vanishes", () => NativeOwner(NetRole.Client));
        Row("Yeeter: ordinary preparation is unchanged", () =>
        {
            Seat(NetRole.Client);
            var mob = Hardy.Make();
            Hardy.Brain(mob);
            Start(mob, Hardy);
            Pass(100);
            Require(Hardy.Shown() == 1, "the throw was lost");
        });
    }
}
