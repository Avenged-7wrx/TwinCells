using System;
using System.Collections.Generic;
using System.Linq;
using R=DialogPresenceRules;

// Managed checks of the pure admission rules. No game needed.
public static class DialogPresenceChecks
{
    public static List<string> Run(out int total)
    {
        var failed=new List<string>();int count=0;
        void Check(string name,bool ok){count++;if(!ok)failed.Add(name);}
        var boss=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"Throne","BeholderPit","Bridge"};
        Func<string,bool> isBoss=id=>boss.Contains(id);

        // Inline NPC dialogs construct the base class.
        Check("base-class-presented",R.Classify("dc.GameCinematic","PrisonStart",isBoss)==R.Verdict.Present);
        Check("base-class-on-boss-level-refused",R.Classify("dc.GameCinematic","Throne",isBoss)==R.Verdict.BossLevel);
        Check("boss-level-case-insensitive-like-the-mod",R.Classify("dc.GameCinematic","throne",isBoss)==R.Verdict.BossLevel);
        Check("item-menu-presented",R.Classify("dc.cine.MajorItemFound","PrisonStart",isBoss)==R.Verdict.Present);
        Check("scroll-menu-presented",R.Classify("dc.cine.TierItemFound","SewerShort",isBoss)==R.Verdict.Present);
        Check("item-menu-on-boss-level-refused",R.Classify("dc.cine.MajorItemFound","Bridge",isBoss)==R.Verdict.BossLevel);

        // The seven scenes of the installed presenter are never taken over, on any level.
        foreach(var name in R.PresenterOwned)Check("presenter-owned:"+name,R.Classify(name,"T_Ossuary",isBoss)==R.Verdict.PresenterOwned);
        Check("presenter-owned-count",R.PresenterOwned.Length==7);
        Check("presenter-owned-even-on-boss-level",R.Classify("dc.cine.HealFountain","Throne",isBoss)==R.Verdict.PresenterOwned);
        Check("lists-disjoint",!R.Admitted.Intersect(R.PresenterOwned).Any());
        Check("no-duplicates",R.Admitted.Distinct().Count()==R.Admitted.Length);

        // Everything that changes level, kills, teleports or belongs to a boss stays with the mod.
        foreach(var name in new[]{"dc.cine.LevelTransition","dc.cine.ExitLevelStairs","dc.cine.ExitLevelWalk","dc.cine.UseZDoor","dc.cine.AfterZDoor",
            "dc.cine.HeroDeath","dc.cine.HeroDeathContinue","dc.cine.FakeHeroDeath","dc.cine.Teleportation","dc.cine.SubTeleportation",
            "dc.cine.EnterRoomBoss","dc.cine.EnterThroneRoom","dc.cine.BossCellFound","dc.cine.Credits","dc.cine.PurpleTeleportLevelTransition",
            "DeadCellsMultiplayerMod.DeadBase","DeadCellsMultiplayerMod.RemoteDownedCorpse"})
            Check("refused:"+name,R.Classify(name,"PrisonStart",isBoss)==R.Verdict.NotAdmitted);
        foreach(var bad in new[]{"Transition","ExitLevel","Death","Teleport","Enter","Kill","Start","Credits","ZDoor","BRDoor","Boss","EDBR"})
            Check("admitted-list-has-no:"+bad,!R.Admitted.Any(a=>a.Contains(bad,StringComparison.Ordinal)));

        // Exact, case-sensitive type names only.
        Check("case-sensitive",R.Classify("dc.gamecinematic","PrisonStart",isBoss)==R.Verdict.NotAdmitted);
        Check("no-prefix-match",R.Classify("dc.GameCinematicX","PrisonStart",isBoss)==R.Verdict.NotAdmitted);
        Check("no-suffix-match",R.Classify("x.dc.GameCinematic","PrisonStart",isBoss)==R.Verdict.NotAdmitted);

        // Anything unknown means: do nothing.
        Check("empty-type-unknown",R.Classify("","PrisonStart",isBoss)==R.Verdict.Unknown);
        Check("null-type-unknown",R.Classify(null,"PrisonStart",isBoss)==R.Verdict.Unknown);
        Check("blank-level-unknown",R.Classify("dc.GameCinematic"," ",isBoss)==R.Verdict.Unknown);
        Check("null-level-unknown",R.Classify("dc.GameCinematic",null,isBoss)==R.Verdict.Unknown);
        Check("no-boss-list-unknown",R.Classify("dc.GameCinematic","PrisonStart",null)==R.Verdict.Unknown);
        Check("throwing-boss-list-unknown",R.Classify("dc.GameCinematic","PrisonStart",_=>throw new InvalidOperationException())==R.Verdict.Unknown);

        // Verdict cache: one cinematic object on one level; Unknown is never kept.
        IntPtr c1=new IntPtr(0x1000),c2=new IntPtr(0x2000),l1=new IntPtr(0x3000),l2=new IntPtr(0x4000);
        foreach(var kept in new[]{R.Verdict.Present,R.Verdict.PresenterOwned,R.Verdict.NotAdmitted,R.Verdict.BossLevel})
            Check("cache-kept:"+kept,!R.NeedsJudgement(c1,7,l1,c1,7,l1,kept));
        Check("cache-new-cinematic",R.NeedsJudgement(c2,7,l1,c1,7,l1,R.Verdict.Present));
        Check("cache-reused-address-new-serial",R.NeedsJudgement(c1,8,l1,c1,7,l1,R.Verdict.Present));
        Check("cache-level-changed-under-cinematic",R.NeedsJudgement(c1,7,l2,c1,7,l1,R.Verdict.Present));
        Check("cache-level-changed-refusal-rejudged",R.NeedsJudgement(c1,7,l2,c1,7,l1,R.Verdict.BossLevel));
        Check("cache-unknown-never-kept",R.NeedsJudgement(c1,7,l1,c1,7,l1,R.Verdict.Unknown));
        Check("cache-empty-needs-judgement",R.NeedsJudgement(c1,7,l1,IntPtr.Zero,0,IntPtr.Zero,R.Verdict.Unknown));

        // Fault breaker.
        Check("breaker-not-early",!R.ShouldTrip(0)&&!R.ShouldTrip(R.MaxConsecutiveFaults-1));
        Check("breaker-trips",R.ShouldTrip(R.MaxConsecutiveFaults)&&R.ShouldTrip(R.MaxConsecutiveFaults+5));

        total=count;return failed;
    }
}
