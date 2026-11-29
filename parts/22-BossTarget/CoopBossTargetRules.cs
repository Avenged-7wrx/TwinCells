using System;
using System.Security.Cryptography;
using System.Threading;

// CoopBossTargetFix pure rules (no game, base-mod or GameProxy reference: compiled alone by the managed checks).
// Issue 9 of the 2026-11-12 playtest (PLAN-ALPHA2.md issue 9, unit U3): while the host is downed the Concierge
// (dc.en.mob.boss.Behemoth) keeps the downed host as its nemesis. The base mod's "clear" call setNemesisTarget(null) is a
// native no-op (Mob.hx:1680) and it refuses a non-Hero boss nemesis, so the boss never attacks the client. The part hands
// the nemesis to the surviving player while a player is downed and gives it back on revive (or when the survivor's avatar
// goes away). Every decision is made here from booleans read by CoopBossTargetPatch.
public static class CoopBossTargetRules
{
    public const string PartName="CoopBossTargetFix";
    public const string LogPrefix="[CoopBossTargetFix] ";
    // Part kill switch (scheme COOP_<PART>_DISABLE; OWNER-DECISIONS Q1: no rename in Alpha2). The pack row switch
    // COOP_PACK_BOSS_TARGET_DISABLE is added by integration (U15) with the row. It is named in parts.json only: the COOP_PACK_
    // namespace belongs to the pack host, and gate G11 refuses a COOP_PACK_ string literal in a part source.
    public const string KillSwitch="COOP_BOSS_TARGET_DISABLE";
    public const string HarmonyId="CoopBossTargetFix.Nemesis.20261112";
    // Allowlist (PLAN-ALPHA2.md issue 9 step 2: Behemoth only; Queen, TimeKeeper, Collector, Giant, KingsHand and HandBase
    // need their own bytecode audit first). Exact runtime proxy type, not a base type.
    public static readonly string[] AllowedBossTypes={"dc.en.mob.boss.Behemoth"};
    // The base mod's own survivor range for bosses (DownedRecovery.cs:18 HostBossSurvivorRetargetMaxDistancePx = 24*96).
    public const double SurvivorRangePx=24.0*96.0;

    public static bool SwitchSet(string value)=>value=="1";
    public static bool IsAllowlisted(string runtimeTypeFullName)
    {
        if(runtimeTypeFullName==null)return false;
        foreach(var t in AllowedBossTypes)if(string.Equals(t,runtimeTypeFullName,StringComparison.Ordinal))return true;
        return false;
    }

    // ---- pins ----
    // Release 0.5.1 DeadCellsMultiplayerMod.dll, the native boot image and the raw GameProxy accelerator (the symbolic
    // GameProxy pin is CoopBossTargetProxyCompatibility.FingerprintPin).
    // M1 PIN (migration design 2.1 row 22): BasePin 378BE6B0 (the release DLL, TwinCells.dll now) and NativePin A37869A3 (hlboot,
    // checked once at start-up by src/Startup/EnvironmentPins.cs) are deleted; G6 forbids a 64-hex literal outside EnvironmentPins.
    // M1 NAME (D-M1-05): the type-name consts MobsSync, Entry, Ghost and Lobby are deleted; their uses (the IL pin table,
    // CoopBossTargetPatch.Install's lookups) are typeof(MobsSynchronization), typeof(ModEntry), typeof(GhostHero) and
    // typeof(LobbySession) now. These comment lines keep the SRC line numbers.
    //
    // IL bodies (release 0.5.1, IL bytes as GetILAsByteArray returns them): declaring type, method, IL length, SHA-256.
    // P = patched by this part; C = called by this part; R = relied on (the call sites and the base mod's own nemesis
    // writers whose behaviour the hand-over was checked against, PLAN-ALPHA2.md issue 9).
    // M1 PIN (migration design 2.1 row 22, port review 7.3, 9.8): the IL pin table IlPins (18 bodies: 4 patched, 9 called,
    // 5 relied on) is deleted with its check in CoopBossTargetPatch.Install (GetILAsByteArray, which G6 forbids). The 5
    // relied-on bodies are relied-on rows of build/legacy-pins.tsv (G-PATCH fails the build when one changes). Sha256,
    // PinMatches and IsPinText stay (pure; G9 rules.BossTarget checks them). These comment lines keep the SRC line numbers.
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    //
    public static string Sha256(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
    public static bool PinMatches(byte[] il,int length,string sha)=>il!=null&&il.Length==length&&string.Equals(Sha256(il),sha,StringComparison.Ordinal);
    public static bool IsPinText(string sha)
    {
        if(sha==null||sha.Length!=64)return false;
        foreach(char c in sha)if(!(c>='0'&&c<='9'||c>='A'&&c<='F'))return false;
        return true;
    }

    // ---- decisions ----
    public enum Act{None,Defer,HandOver,Restore,Forget}
    public enum RecordOp{Create,Update,Drop}

    // What CoopBossTargetPatch read for one boss (every field false/absent when unknown).
    public struct View
    {
        public bool IsHost;            // MobsSynchronization.IsHost(LobbySession.NetRef)
        public bool Allowlisted;       // IsAllowlisted(boss runtime type)
        public bool MobAlive;          // !destroyed && life > 0
        public bool NemesisIsPlayer;   // base IsKnownPlayerEntity(nemesis)
        public bool NemesisInvalid;    // base IsHardInvalidPlayerTargetEntity(nemesis): downed, destroyed, dead, untargetable, off-level, corpse
        public bool NemesisGone;       // nemesis destroyed, or neither the local hero nor a current ModEntry.clients avatar
        public bool SkillBusy;         // base HasLocalQueuedOrChargingSkill(boss)
        public bool HasSurvivor;       // the base mod's survivor choice S exists (detected target, else closest living within 2304 px)
        public bool SurvivorIsNemesis; // S is the current nemesis
        public bool HasRecord;         // this part handed this boss's nemesis over and has not given it back
        public bool NemesisIsHandedTo; // the current nemesis is the player the record handed it to
        public bool AnyDowned;         // base HasAnyPlayerDownedForCombat()
        public bool OriginalAlive;     // recorded original nemesis: !destroyed && life > 0 (a downed player has life 1)
        public bool OriginalDowned;    // base IsEntityDownedForCombat(original)
        public bool OriginalSameLevel; // original's level is the boss's level
    }

    // One decision for one boss, from the postfix on TryClearHostMobInvalidPlayerTargets (every frame while a player is
    // downed, and once per tracked mob after each player combat-state change) and from the frame tick (records only).
    public static Act Decide(in View v)
    {
        if(!v.IsHost||!v.Allowlisted)return Act.None;
        if(!v.MobAlive)return v.HasRecord?Act.Forget:Act.None;
        bool originalUsable=v.HasRecord&&v.OriginalAlive&&v.OriginalSameLevel;
        if(v.NemesisIsPlayer&&v.NemesisInvalid)
        {
            // The player we handed the boss to has left (avatar destroyed / no longer a client): give it back to the
            // original even while that player is still downed, so the boss never keeps a destroyed avatar.
            if(v.HasRecord&&v.NemesisIsHandedTo&&v.NemesisGone&&originalUsable)return Act.Restore;
            // Never retarget a skill already queued or charging (the base mod's own rule, DownedRecovery.cs:158).
            if(v.SkillBusy)return Act.Defer;
            if(v.HasSurvivor&&!v.SurvivorIsNemesis)return Act.HandOver;
            return Act.None;
        }
        if(v.HasRecord)
        {
            // Someone else (vanilla, the base mod) chose another nemesis since: nothing of ours to undo.
            if(!v.NemesisIsHandedTo)return Act.Forget;
            // Revive: nobody is downed and the original player is back.
            if(!v.AnyDowned&&originalUsable&&!v.OriginalDowned)return Act.Restore;
        }
        return Act.None;
    }
    // The frame tick never hands over (that stays in the base mod's own target flow); it only restores or forgets.
    public static Act TickAct(Act decided)=>decided==Act.Restore||decided==Act.Forget?decided:Act.None;
    // After a successful hand-over to S.
    public static RecordOp AfterHandOver(bool hadRecord,bool survivorIsOriginal)=>!hadRecord?RecordOp.Create:survivorIsOriginal?RecordOp.Drop:RecordOp.Update;
    // A prefix on a base-mod method that is about to destroy the avatar K (GhostHero.DisposeKingRuntime,
    // ModEntry.DisposeClientSlot*): for a record handed to K.
    public static Act DisposeAct(bool recordHandedToIsK,bool mobAlive,bool nemesisIsK,bool originalUsable)
    {
        if(!recordHandedToIsK)return Act.None;
        if(!mobAlive)return Act.Forget;
        return nemesisIsK&&originalUsable?Act.Restore:Act.Forget;
    }
    // At most this many bosses carry a record (dual Behemoth in Boss Rush is two).
    public const int MaxRecords=8;
}

// Per-part fault gate (same thresholds as PartGate / OptFaultGate): trips at 8 consecutive or 64 total faults.
public sealed class CoopBossTargetFaultGate
{
    public const int ConsecutiveLimit=8;
    public const int TotalLimit=64;
    int _consecutive;long _total;
    public volatile bool Tripped;
    public long Faults=>Interlocked.Read(ref _total);
    public void Ok(){_consecutive=0;}
    // Returns true exactly once: on the fault that trips the gate.
    public bool Fail()
    {
        long n=Interlocked.Increment(ref _total);
        bool was=Tripped;
        if(++_consecutive>=ConsecutiveLimit||n>=TotalLimit)Tripped=true;
        return Tripped&&!was;
    }
}

// Rate limit for repeated log lines: at most one line per interval (Stopwatch ticks), counting the suppressed ones.
public sealed class CoopBossTargetLogLimiter
{
    readonly long _interval;long _next;long _suppressed;bool _any;
    public CoopBossTargetLogLimiter(long intervalTicks){_interval=intervalTicks;}
    // True when a line may be written now; suppressed returns how many were held back since the last line.
    public bool Allow(long nowTicks,out long suppressed)
    {
        if(!_any||nowTicks>=_next){_any=true;_next=nowTicks+_interval;suppressed=_suppressed;_suppressed=0;return true;}
        _suppressed++;suppressed=0;return false;
    }
}
