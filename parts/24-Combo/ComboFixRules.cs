using System;

// Pure decisions of the CoopComboFix part (Alpha2 unit U8, issues 11 and 18; PLAN-ALPHA2.md issue 11 and owner decision
// Q2). No game types: Test-Managed.ps1 compiles this file together with checks\ComboFixChecks.cs alone, and
// Test-Mutants.ps1 mutates it.
//
// Game facts these rules encode (Dead Cells v35 bytecode, hlboot A37869A3; scratchpad u8combo queries):
//  - The combo is the mutation P_DmgKill. Mob.onDirectHitFromHero (f@1076, Mob.hx:2680-2694) adds one stack of affect
//    132 to game.hero, resets every stack to the item's duration and shows ComboCount.setValue(n, 1 + k*n) with
//    n = countAffect(132) and k = prct + customScaling * getRelevantPerkTier("P_DmgKill"). setValue has no other caller
//    with n > 0 (callers of f@5356: f@1076 and the ComboCount constructor).
//  - Mob.onDamage calls onDirectHitFromHero only for tag 18 or (source is a Hero, no carrier, no tag 14, no tag 29)
//    (Mob.hx:2467-2468). DoT ticks (createFromDot f@6975: tags 7,8,9,5,12,29) and thrown hits never build combo.
//  - The damage multiplier: HeroAttackSource.computePerksBonusMul (f@18793) returns 1 + the sum of its perk terms; the
//    combo term (closure f@36025, HeroAttackSource.hx:108-112) is k * countAffect(132) of the attacking hero (parent),
//    and is 0 while the hero has no stack. computeExtraBonusMul (f@18792) skips the perks for tag 27. Every hit, DoT
//    ticks included (Entity.fixedUpdate f@950 -> createFromDot -> AttackUtils.hit -> updateDamages f@36019), goes
//    through it, so in single player the attacker's combo also multiplies his own DoT ticks.
//  - The host replays every guest strike as a hit of the guest's avatar. The strike already carries the guest's own
//    combo, and the avatar is no Hero, so no perk of the host multiplies it (docs/protocol-113.md, B56).
//
// Owner decision Q2: as in the real game - each player builds his own combo from his own direct hits, fire/poison/bleed
// build no combo for anyone and the client's hits never feed the host's combo.
//   Part A: on the replays (TryReplayIncomingSpecialHitReaction, TryApplyHostBossFinishingHit) and inside the base mod's
//           KingSkin weapon context, Mob.onDirectHitFromHero does not run (no stack, no HUD, no on-hit mutations of the
//           local hero, no kill-reward cooldowns, which the client's own kill alone no longer gives the host).
//   Part B (the client's combo in its hit hint, with the CCMB1 exchange) ended with protocol 112.
public static class ComboFixRules
{
    public const string Part="CoopComboFix";
    public const string KillSwitch="COOP_COMBO_DISABLE";          // the whole part (pack row: COOP_PACK_COMBO_DISABLE)

    public static bool SwitchSet(string value)=>value=="1";

    // ---- Part A: Mob.onDirectHitFromHero ----
    public enum Skip{None,Replay,BossFinish,King}
    public static Skip DirectHitVerdict(int replayDepth,int bossDepth,bool inKingContext)
    {
        if(replayDepth>0)return Skip.Replay;
        if(bossDepth>0)return Skip.BossFinish;
        if(inKingContext)return Skip.King;
        return Skip.None;
    }

    // ---- fault gate (OptFaultGate thresholds: 8 consecutive or 64 in total switch the part off for the session) ----
    public const int MaxConsecutiveFaults=8,MaxTotalFaults=64;
    public static bool ShouldTrip(int consecutive,long total)=>consecutive>=MaxConsecutiveFaults||total>=MaxTotalFaults;

    // ---- rate-limited logging ----
    // Event lines: the 1st, 10th, 100th, 1000th ... occurrence of a kind. Stats: at most one line per 60 s, only when a
    // counter changed.
    public static bool LogOccurrence(long n)
    {
        if(n<=0)return false;
        while(n%10==0)n/=10;
        return n==1;
    }
    public const long StatsPeriodMs=60000;
    public static bool StatsDue(long now,long last,bool changed)=>changed&&(last==long.MinValue||now<last||now-last>=StatsPeriodMs);

}
