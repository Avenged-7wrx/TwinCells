// A cue of the host's enemy arrives at a copy that has not chosen this attack itself. The host's side of each attack runs first and
// its messages are the ones that the guest gets.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;

public static partial class BossCueChecks
{
    // Brain writes what the native brain writes while it chooses the attack. Shown counts the attack on this screen.
    sealed record Attack(string Name, Func<Mob> Make, string Skill, int Start, Action<Mob> Brain, Func<int> Shown, string Cues);

    static object Fill(Mob mob, string field)
    {
        var made = Vm.Make(mob, field);
        Vm.Of(mob)[field] = made;
        return made;
    }
    static readonly Attack Smoke = new("Automaton, smokeBomb", () => Enemy<TimeKeeperBot>("en.mob.TimeKeeperBot.initSkills"), "smokeBomb", 1504, mob =>
    {
        var place = Fill(mob, "smokebombDest");
        Vm.Of(place)["cx"] = 33; Vm.Of(place)["cy"] = 10;
    }, () => Times("smokeBomb"), "@oldprep:smokeBomb @oldexec:smokeBomb");
    static readonly Attack Hardy = new("Yeeter, throwHardy", () => Enemy<Pitcher>("en.mob.Pitcher.initSkills"), "throwHardy", 1504,
        mob => Fill(mob, "tHardy"), () => Times("mushroom lands"), "@oldcc:throwHardy");
    static readonly Attack Throw = new("Queen, throwHero", () => Enemy<Queen>("en.mob.boss.Queen.initOffensiveSkills"), "throwHero", 1504,
        mob => { Vm.Of(mob)["grabbedHero"] = hero; }, () => Times("throwHero"), "@oldprep:throwHero @oldexec:throwHero");
    static readonly Attack Souls = new("Death, soulUltimate", () =>
    {
        var death = Enemy<Death>("en.mob.boss.death.Death.initSkills");
        Vm.Of(death)["soulLevel"] = 3;
        return death;
    }, "soulUltimate", 4959, mob => Vm.Of(mob)["isChokingHero"] = true, () => HeroLife() < 1000 ? 1 : 0, "@oldprep:soulUltimate @oldcc:soulUltimate");

    static int HeroLife() => Convert.ToInt32(Vm.Of(hero)["life"]);

    // What the host's PC sends, with the frame of each message.
    static List<(double At, string Cue)> FromHost(Attack attack)
    {
        Seat(NetRole.Host);
        var mob = attack.Make();
        attack.Brain(mob);
        Start(mob, attack);
        double from = frame - 1;
        Pass(620);
        var sent = wire.Select(w => (w.At - from, w.Cue)).ToList();
        Require(string.Join(' ', sent.Select(s => s.Cue)) == attack.Cues, "the host sent " + string.Join(' ', sent));
        Require(attack.Shown() > 0, "the host's own attack has not run");
        return sent;
    }
    static void Start(Mob mob, Attack attack)
    {
        var skill = Skill(mob, attack.Skill) ?? throw new InvalidOperationException("no skill " + attack.Skill);
        Require(Vm.Call(attack.Start, skill, null, null) is true, "the host's enemy could not begin");
    }

    // A message is on its way for half of a round trip.
    static void Deliver(Mob mob, IEnumerable<(double At, string Cue)> cues, double trip, int frames = 700, Action<Mob>? ready = null, Action? each = null)
    {
        double from = frame + trip / 2 * .06;
        var waiting = cues.Select(c => (At: from + c.At, c.Cue)).ToList();
        for (int i = 0; i < frames; i++, each?.Invoke()) Tick(() =>
        {
            foreach (var due in waiting.Where(w => w.At <= frame).ToArray())
            {
                waiting.Remove(due);
                if (due.Cue.StartsWith("@oldprep:") || cues.Count() == 1) ready?.Invoke(mob);
                Cue(mob, due.Cue);
            }
        });
    }
    static Mob Guest(Attack attack)
    {
        Seat(NetRole.Client);
        var mob = attack.Make();
        Pass(4);
        Require(Locked(mob), "the copy's brain is not locked at the start");
        return mob;
    }

    // A cue that was not for this copy has left nothing.
    static void Nothing(Mob mob, Attack attack)
    {
        Require(attack.Shown() == 0, "the attack ran on the copy, which has nothing for it");
        Require(NullAccess.All.Count == 0, "the attack began and broke off: " + string.Join("; ", NullAccess.All.Distinct()));
        Require(Charged(mob) == null, $"{Charged(mob)} still charges");
        Require(sounds.Count == 0, "a sound of it was played: " + string.Join(", ", sounds));
        Require(HeroLife() == 1000, $"the player has {HeroLife()} of 1000");
        Require(Locked(mob) && thoughts.GetValueOrDefault(mob) == 0, "the copy's brain was free");
        foreach (var lease in new[] { "clientActiveNetworkAttackMobs", "clientBossSkillCallbackLeaseMobs" })
            Require(!((HashSet<Mob>)Static(lease)).Contains(mob), "a lease is left");
        Require(!Convert.ToBoolean(Vm.Of(mob).GetValueOrDefault("destroyed")) && Convert.ToBoolean(Vm.Of(mob)["visible"]), "the enemy has gone");
    }
    static string? Charged(Mob mob) => Vm.List(Vm.Of(mob)["oldSkills"]!).Where(s => Convert.ToDouble(Vm.Of(s!).GetValueOrDefault("chargeF")) > 0)
        .Select(s => (string?)Vm.Of(s!)["id"]).FirstOrDefault();

    // The same attack once more, and now the copy has what it needs.
    static void Next(Mob mob, Attack attack, List<(double, string)> cues, double trip)
    {
        int before = attack.Shown();
        Deliver(mob, cues, trip, ready: attack.Brain);
        Require(attack.Shown() > before, "the next attack was not shown");
        Require(Charged(mob) == null, "the next attack still charges");
    }

    static void Hollow(Attack attack)
    {
        List<(double At, string Cue)> cues = null!;
        Row(attack.Name + ": the host's attack runs and sends its cues", () => cues = FromHost(attack));
        if (cues == null) return;
        foreach (double trip in new[] { 30d, 86, 250 })
        {
            Row($"{attack.Name}: a copy without it lets the cue go, {trip} ms", () =>
            {
                var mob = Guest(attack);
                Deliver(mob, cues, trip);
                Nothing(mob, attack);
                Next(mob, attack, cues, trip);
            });
            Row($"{attack.Name}: a copy that has it shows the attack, {trip} ms", () =>
            {
                var mob = Guest(attack);
                Deliver(mob, cues, trip, ready: attack.Brain);
                Require(attack.Shown() == 1, $"shown {attack.Shown()} times");
                Require(Charged(mob) == null && Locked(mob), "it did not end");
            });
        }
        Row($"{attack.Name}: such a cue leaves nothing at the moment it arrives", () =>
        {
            var mob = Guest(attack);
            foreach (var cue in cues)
            {
                Cue(mob, cue.Cue);
                Nothing(mob, attack);
            }
        });
        Row($"{attack.Name}: twice in a row", () =>
        {
            var mob = Guest(attack);
            double gap = cues[^1].At + 30;
            Deliver(mob, cues.Concat(cues.Select(c => (c.At + gap, c.Cue))), 86, 1400);
            Nothing(mob, attack);
            Next(mob, attack, cues, 86);
        });
        if (cues.Count < 2) return;
        Row($"{attack.Name}: the two cues change places", () =>
        {
            var mob = Guest(attack);
            Deliver(mob, new[] { (cues[0].At, cues[1].Cue), (cues[0].At + 2, cues[0].Cue) }, 86);
            Nothing(mob, attack);
            Next(mob, attack, cues, 86);
        });
        foreach (int lost in new[] { 0, 1 })
            Row($"{attack.Name}: {cues[lost].Cue} is lost", () =>
            {
                var mob = Guest(attack);
                Deliver(mob, cues.Where((_, i) => i != lost), 86);
                Nothing(mob, attack);
                Next(mob, attack, cues, 86);
            });
    }

    public static void Run(string bytecode)
    {
        Install(bytecode);
        foreach (var attack in new[] { Smoke, Hardy, Throw, Souls }) Hollow(attack);
        Dash();
        Swords();
        Spin();
        Revivals();
        Automatons();
        Console.WriteLine($"BOSSCUES checks={checks} failed={failed}");
        if (failed > 0) throw new InvalidOperationException($"{failed} of {checks} rows failed");
    }
}
