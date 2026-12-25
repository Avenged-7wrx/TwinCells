[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$StoryArchive)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$RefDir) { $RefDir = (Get-Content -Raw (Join-Path $repo 'build/local.json') | ConvertFrom-Json).RefDir }
$private = [IO.Directory]::CreateTempSubdirectory('tc-boss-replay-').FullName
$oldRoot = $env:DCCM_OverridePath_CORE_ROOT
try {
    $env:DCCM_OverridePath_CORE_ROOT = Join-Path $private 'coremod'
    $refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','0Harmony','Mono.Cecil','GameProxy') {
        $path = Join-Path $RefDir "$name.dll"
        $null = [Reflection.Assembly]::LoadFrom($path)
        if ($name -ne 'GameProxy') { $path }
    }
    $dll = (Resolve-Path -LiteralPath (Join-Path $Build 'mod/TwinCells/TwinCells.dll')).Path
    $null = [Reflection.Assembly]::LoadFrom($dll)
    $proxy = Join-Path $private 'GameProxy.dll'
    & (Join-Path $repo 'build/retarget-gameproxy.ps1') -In (Join-Path $RefDir 'GameProxy.dll') -Out $proxy
    $source = Join-Path $PSScriptRoot 'fixtures/BossCombatReplayChecks.cs'
    # Reuse the combat fixture's inert actors and native endpoints. Exercise both
    # sides of the actual update, including expiry BEFORE postUpdate can replay.
    $lease = Join-Path $private 'BossLeaseChecks.cs'
    @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using dc.en;
using dc.en.mob.boss;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using HarmonyLib;
using Sync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

public static partial class BossCombatReplayChecks
{
    static readonly AnimManager manager = Blank<AnimManager>();
    static readonly AnimInstance top = Blank<AnimInstance>();
    static readonly dc.String label = Blank<dc.String>();
    static readonly HSprite sprite = Blank<HSprite>();
    static dc.pr.Level level = Blank<dc.pr.Level>();
    static string group = "idleA", requested = "";
    static double frame, speed = 1;
    static bool reverse, intro, moving, outro;
    static int plays, unlocks, interrupts;
    static bool Level(ref dc.pr.Level __result) { __result = level; return false; }
    static bool Time(ref double __result) { __result = frame; return false; }
    static bool Sprite(ref HSprite __result) { __result = sprite; return false; }
    static bool Manager(ref AnimManager __result) { __result = manager; return false; }
    static bool Top(ref AnimInstance __result) { __result = top; return false; }
    static bool Label(ref dc.String __result) { __result = label; return false; }
    static bool Text(ref string __result) { __result = group; return false; }
    static bool HasGroup(string __1, ref bool __result) { __result = __1 != "unknown"; return false; }
    static bool Encode(string __0, ref dc.String __result) { requested = __0; __result = label; return false; }
    static bool Play(ref AnimManager __result) { plays++; group = requested; __result = manager; return false; }
    static bool Speed(ref double __result) { __result = speed; return false; }
    static bool SetSpeed(double __0) { speed = __0; return false; }
    static bool Reverse(ref bool __result) { __result = reverse; return false; }
    static bool SetReverse(bool __0) { reverse = __0; return false; }
    static bool Intro(ref bool __result) { __result = intro; return false; }
    static bool Visual(ref bool __result) { if (!outro) return true; __result = false; return false; }
    static bool Motion(ref bool __result) { __result = moving; return false; }
    static bool Unlock() { unlocks++; return false; }
    static bool Interrupt() { interrupts++; return false; }

    public static void RunLease()
    {
        var sync = typeof(Sync);
        Type Product(string name) => sync.Assembly.GetType("DeadCellsMultiplayerMod." + name, true)!;
        Stub(typeof(dc.Entity), "get__level", nameof(Level));
        Stub(typeof(dc.libs.Process), "get_ftime", nameof(Time));
        Stub(typeof(dc.Entity), "get_spr", nameof(Sprite));
        Stub(typeof(dc.Entity), "set_dir", nameof(Skip));
        Stub(typeof(Mob), "lockAiS", nameof(Skip));
        Stub(typeof(Mob), "unlockAi", nameof(Unlock));
        Stub(sync, "ShouldPreserveClientAttackMotion", nameof(Motion));
        Stub(sync, "ShouldProcessClientVisualState", nameof(Visual));
        Stub(sync, "TryRepairClientMobAttackTarget", nameof(Skip));
        Stub(sync, "GetMobAnimManager", nameof(Manager));
        Stub(sync, "GetTopAnimInstance", nameof(Top));
        Stub(sync, "SpriteHasAnimGroup", nameof(HasGroup));
        Stub(typeof(AnimInstance), "get_group", nameof(Label));
        Stub(typeof(AnimInstance), "get_speed", nameof(Speed));
        Stub(typeof(AnimInstance), "set_speed", nameof(SetSpeed));
        Stub(typeof(AnimInstance), "get_reverse", nameof(Reverse));
        Stub(typeof(AnimInstance), "set_reverse", nameof(SetReverse));
        Hooks.Patch(AccessTools.Method(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", Type.EmptyTypes),
            new HarmonyMethod(typeof(BossCombatReplayChecks), nameof(Text)));
        Stub(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Encode));
        Stub(typeof(AnimManager), "play", nameof(Play));
        Stub(typeof(AnimManager), "loop", nameof(Skip));
        Stub(Product("ModEntry"), "IsLocalBossIntroCineActive", nameof(Intro));
        Stub(Product("Mobs.Bosses.BossReflection"), "TryInterruptMobSkills", nameof(Interrupt));
        Stub(Product("Mobs.Bosses.BossStateSync"), "SetBossPhase", nameof(Skip));

        using var alive = new CancellationTokenSource();
        var net = Blank<NetNode>();
        var role = typeof(NetNode).GetField("_role", Any)!;
        role.SetValue(net, Enum.Parse(role.FieldType, "Client"));
        typeof(NetNode).GetField("_useSteamTransport", Any)!.SetValue(net, true);
        typeof(NetNode).GetField("_cts", Any)!.SetValue(net, alive);
        Product("LobbySession").GetProperty("NetRef", Any)!.SetValue(null, net);
        var pending = typeof(NetNode).GetField("_pendingMobStates", Any)!;
        var queue = Activator.CreateInstance(pending.FieldType, Any, null, new object[]{32}, null)!;
        pending.SetValue(net, queue);
        var admission = queue.GetType().GetField("Admission", Any)!;
        void Reconnect() => admission.SetValue(queue, Activator.CreateInstance(admission.FieldType, true));
        Reconnect();

        var reset = Method(sync, "ResetMobTrackingStateLocked").CreateDelegate<Action>();
        var flush = Method(sync.Assembly.GetType("TwinCells.Diagnostics.PerfCounters", true)!, "TryFlush")
            .CreateDelegate<Action<Action<string>,string,long?>>();
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
        flush(_ => {}, "Client", ticks);
        var pre = Method(sync, "UpdateClientMobAiAuthority").CreateDelegate<Action<Mob>>();
        var post = Method(sync, "ApplyClientAnimationStateBeforeUpdate").CreateDelegate<Action<Mob>>();
        var active = Method(sync, "IsClientBossSkillCallbackLeaseActive").CreateDelegate<Func<Mob,bool>>();
        var cue = Method(sync, "TryQueueClientMobAttack").CreateDelegate<Action<Mob,string,bool,int?,int,int>>();
        var phase = Method(sync, "ApplyAuthoritativeAffectState").CreateDelegate<Action<int,Mob,string>>();
        var binding = sync.GetNestedType("ClientMobDraw", Any)!;
        var accept = Method(binding, "Accept").CreateDelegate<Action<Mob,int,int,double,int>>();
        var find = Method(binding, "Find").CreateDelegate<Func<Mob,object?>>();
        var loop = binding.GetField("BossLoopFrame", Any); // the base uses only the attack clock
        var state = sync.GetNestedType("ClientMobState", Any)!;
        var targets = (IDictionary)sync.GetField("clientMobTargets", Any)!.GetValue(null)!;
        var starts = (Dictionary<Mob,double>)sync.GetField("clientNetworkAttackStartFrame", Any)!.GetValue(null)!;
        int failed = 0, generation = 1;
        void Expect(bool ok, string detail)
        {
            checks++;
            if (!ok) failed++;
            Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
        }
        reset();
        queued = done = false;
        life = 100;
        Mob actor = Blank<Behemoth>();
        void Receive(string anim)
        {
            targets[actor] = Activator.CreateInstance(state, 0d, 0d, 1, life, 100, anim, "", frame, 0d, 0d, frame, false, false);
            accept(actor, generation, id, frame, life);
        }
        double Start() => starts.TryGetValue(actor, out var start)
            ? Math.Max(start, (double?)loop?.GetValue(find(actor)) ?? -1) : -1;
        bool Step(double now, string? anim = null)
        {
            frame = now;
            if (anim != null) Receive(anim);
            pre(actor);
            bool beforePost = active(actor);
            post(actor);
            return beforePost && active(actor);
        }
        const string idle = "idleA~0~1";
        Step(1, idle);
        Expect(active(actor) && Start() == 1 && plays == 0, "first accepted matching group opens callbacks without play");
        int count = 0, unlocked = unlocks, gaps = 0;
        bool cadence = true;
        for (int i = 1; i <= 1200; i++)
        {
            double previous = Start();
            // The host normally sends a full boss keyframe every 3F. Lose one at a deadline.
            if (!Step(1 + i, i % 3 == 0 && i != 30 ? idle : null)) gaps++;
            bool renewed = Start() != previous;
            if (renewed) count++;
            cadence &= renewed == (i % 15 == 0);
        }
        Expect(cadence && count == 80, $"loop renewals={count}/1200 after initial grant, due every 15F");
        Expect(unlocks == unlocked, $"steady loop AI unlocks={unlocks-unlocked}/1200");
        Expect(starts[actor] == 1, "maintenance never advances the real attack clock");
        Expect(gaps == 0 && interrupts == 0 && plays == 0, $"two 600F spans with a missed keyframe, gaps={gaps} interrupts={interrupts}");
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) Step(1201 + i * .01);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Expect(allocated == 0, $"1000 warm pre/post pairs on inert proxies allocated {allocated} bytes");
        Step(1215);
        Expect(Start() == 1201, "14F is early");
        Expect(Step(1250) && Start() == 1250 && interrupts == 0, "stalled frame crosses deadline and expiry before next packet");
        Expect(Step(1251, idle) && Start() == 1250, "same group after delayed packet does not renew twice");
        Step(1252, "idleB~0~1");
        Step(1253, "idleA~42~0~1.04");
        Expect(Start() == 1250 && plays == 0 && speed == 1, "variant, legacy frame and speed noise are not changes");
        Step(1254, "charge~0~1");
        Expect(Start() == 1254 && plays == 1 && group == "charge", "new group via play");
        Step(1255, "charge~1~1");
        Expect(Start() == 1255 && reverse && plays == 1, "reverse edge");
        const string charge = "charge~1~1.5";
        Step(1256, charge);
        Expect(Start() == 1256 && speed == 1.5 && plays == 1, "speed edge");
        Step(1257, charge);
        Expect(Start() == 1256, "matched charge after edge");
        speed = 1;
        Step(1258);
        Expect(Start() == 1258 && speed == 1.5, "native speed drift repaired on inherited payload");
        group = "idleA";
        Step(1259);
        Expect(Start() == 1258 && plays == 1, "cooldown blocks restart and renewal");
        Step(1260, "unknown~0~1");
        Step(1261, "broken");
        Expect(Start() == 1258 && plays == 1, "missing lib group and invalid payload cannot renew");
        group = "charge";
        Step(1262, charge);
        foreach (int tick in new[]{1263, 1264})
        {
            frame = tick;
            cue(actor, "shootGrid", false, null, 1, 1);
            Expect(Start() == tick && active(actor), $"explicit attack cue at {tick} with same group");
        }
        int priorPhase = interrupts;
        frame = 1265;
        phase(id, actor, "bp:1");
        frame = 1266;
        phase(id, actor, "bp:2");
        Expect(Start() == 1266 && active(actor) && interrupts == priorPhase + 1, "validated phase change renews and retires the prior skill");
        frame = 1267;
        phase(id, actor, "bp:2");
        Step(frame, charge);
        Expect(Start() == 1266 && interrupts == priorPhase + 1, "duplicate phase and animation do not renew");
        intro = true;
        Step(1268, "run~0~1");
        Expect(Start() == 1266 && plays == 1, "intro owns the sprite");
        intro = false;
        Step(1269);
        Expect(Start() == 1269 && plays == 2, "intro release accepts deferred transition");
        string counters = "";
        flush(line => { if (line.Contains("g=BOSS_LEASE ")) counters = line; }, "Client",
            ticks + 5 * System.Diagnostics.Stopwatch.Frequency);
        Expect(counters == "[TwinCells.Perf] g=BOSS_LEASE role=Client attack=2 presentation=2 animation=5 bind=1 loop=81",
            "renewals by cause " + counters);
        const string run = "run~0~1";
        reset();
        generation++;
        level = Blank<dc.pr.Level>();
        Expect(!active(actor) && Start() < 0, "level reset clears the old lease");
        Step(1, run);
        Expect(Start() == 1 && active(actor) && plays == 2, "new level, reused actor, same animation");
        Reconnect();
        Step(2, run);
        Step(3, run);
        Expect(Start() == 2 && active(actor), "reconnected admission reopens once without a level rebuild");
        id++;
        Step(4, run);
        Step(5, run);
        Expect(Start() == 4 && active(actor), "new host id on the same actor");
        var roster = sync.GetNestedType("BossPartRoster", Any)!;
        var part = Method(roster, "IsPart").CreateDelegate<Func<Mob,bool>>();
        foreach (Mob replacement in new Mob[]{Blank<Dooku>(), Blank<DookuBeast>()})
        {
            actor = replacement;
            id++;
            Step(6, run);
            Step(7);
            Expect(part(actor) && active(actor) && Start() == 6 && plays == 2,
                "BossPartRoster replacement " + actor.GetType().Name + " gets its own lease");
        }
        var ids = (Dictionary<Mob,int>)sync.GetField("MobToId", Any)!.GetValue(null)!;
        ids[actor] = id;
        Method(sync, "DetachTrackedMobForTemporaryUnregisterLocked").Invoke(null, new object[]{actor});
        Expect(!active(actor), "temporary unregister drops callback authority");
        Step(8, run);
        Expect(active(actor) && Start() == 8, "same actor re-admitted despite retained animation cache");

        int before = interrupts;
        Step(23, "broken");
        Step(28);
        Expect(!active(actor) && interrupts == before + 1, "failed payload expires at 20F with a live interrupt");
        frame = 30;
        cue(actor, "shootGrid", false, null, 1, 1);
        queued = true;
        Expect(Step(629), "queued cue retained through 599F");
        Step(630);
        Expect(!active(actor) && interrupts == before + 2, "queued stale cue expires at 600F");
        queued = false;
        frame = 640;
        cue(actor, "shootGrid", false, null, 1, 1);
        moving = true;
        Expect(Step(1239), "moving cue retained through 599F");
        Step(1240);
        Expect(!active(actor) && interrupts == before + 3, "moving stale cue expires at 600F");
        moving = false;
        frame = 1250;
        cue(actor, "shootGrid", false, null, 1, 1);
        life = 0;
        Step(1270, run);
        Expect(!active(actor) && interrupts == before + 3, "death cannot renew or interrupt the outro");
        life = 100;
        reset();
        Step(1, run);
        Step(601);
        Expect(!active(actor) && interrupts == before + 4, "600F without host evidence cannot rearm a stale loop");
        Step(602, run);
        Expect(active(actor) && Start() == 602, "fresh host state after silence restores the same loop");
        reset();
        Step(1, run);
        Step(580);
        moving = true;
        Step(601);
        Expect(!active(actor), "late motion cannot extend a stale stationary loop beyond 600F");
        moving = false;
        speed = 2;
        Step(602);
        Expect(!active(actor), "local drift cannot reopen an expired host observation");
        reset();
        group = "idleA";
        Step(1, idle);
        before = interrupts;
        Expect(Step(32, "idleB~5~0~1.04") && interrupts == before, "stall with equivalent variant and legacy frame");
        admission.SetValue(queue, null);
        Step(33);
        Expect(Start() == 32, "clearing the wire queue alone is not a new host observation");
        Reconnect();
        Step(34, idle);
        moving = true;
        Step(628, idle);
        Expect(Start() == 34, "motion renewal is not due at 594F");
        Expect(Step(629, idle) && Start() == 629 && interrupts == before, "motion deadline is 595F");
        Expect(Step(650, idle) && interrupts == before, "moving loop crosses 600F without interruption");
        moving = false;
        life = 1;
        outro = true;
        Step(680);
        Expect(!active(actor) && interrupts == before, "guarded 1 HP outro is not interrupted");
        outro = false;
        before = interrupts;
        frame = 700;
        cue(actor, "shootGrid", false, null, 1, 1);
        Step(720, "broken");
        Expect(!active(actor) && interrupts == before + 1, "ordinary living 1 HP boss still interrupts on expiry");

        // The combat fixture intercepts writes during the original replay. Restore
        // the production HP path while keeping the inert native properties.
        var write = Method(sync, "ApplyAuthoritativeLifeState");
        Hooks.Unpatch(write, HarmonyPatchType.Prefix, Hooks.Id);
        var hp = write.CreateDelegate<Action<Mob,int,int>>();
        reset();
        life = 100;
        group = "idleA";
        Step(1, idle);
        frame = 2;
        hp(actor, 97, MaxLife());
        frame = 3;
        hp(actor, 97, MaxLife());
        counters = "";
        flush(line => { if (line.Contains("g=BOSS_LEASE ")) counters = line; }, "Client",
            ticks + 10 * System.Diagnostics.Stopwatch.Frequency);
        Expect(life == 97 && active(actor) && Start() == 2 && counters.Contains(" presentation=1 "),
            "changed positive HP extends the open lease once without a phase payload " + counters);

        void Change(int gap, bool motion = false, bool stop = false)
        {
            reset();
            group = "idleA";
            // Stationary maintenance at 16F, moving maintenance at 596F. At
            // the 5F boundary also cover motion deferring one scheduled renewal.
            int last = motion ? 620 : stop ? 31 : 30;
            for (int tick = 1; tick <= last; tick++)
            {
                moving = motion || (stop && tick == last);
                Step(tick, idle);
            }
            moving = motion;
            string row = motion ? "620F moving" : $"{gap}F hitch" + (stop ? " as motion ends" : "");
            double lastGrantOrLoop = Start();
            int prev = interrupts, played = plays, released = unlocks;
            frame = last + gap;
            Receive("windup~0~1");
            pre(actor);
            Expect(active(actor) && interrupts == prev && starts[actor] == 1 && Start() == lastGrantOrLoop &&
                plays == played && unlocks == released, row + " keeps the pending host change through pre-update");
            prev = interrupts;
            post(actor);
            Expect(active(actor) && starts[actor] == frame && group == "windup" && plays == played + 1 &&
                interrupts == prev && unlocks == released + 1, row + " plays and grants only in post-update");
            double changed = frame;
            Expect(Step(changed + 1) && Start() == changed && plays == played + 1 && interrupts == prev,
                row + " host timeline continues without duplicate replay");
            prev = interrupts;
            Step(changed + 600);
            Expect(!active(actor) && interrupts == prev + 1, row + " stale loop still interrupts once");
            moving = false;
        }
        foreach (int gap in new[]{5, 12, 19}) Change(gap);
        Change(5, stop: true);
        Change(1, motion: true);

        reset();
        group = "idleA";
        Step(1, idle);
        Step(16, idle);
        Step(30, idle);
        before = interrupts;
        life = 1;
        outro = true;
        Step(42, "windup~0~1");
        Expect(!active(actor) && interrupts == before, "fresh host group cannot bypass a guarded 1 HP outro");
        outro = false;
        life = 100;
        reset();
        Step(1, idle);
        Step(16, idle);
        Step(30, idle);
        before = interrupts;
        Expect(Step(42, "unknown~0~1") && Start() == 16 && interrupts == before,
            "a fresh group gets one apply attempt without a grant");
        Step(43, "unknown~0~1");
        Expect(!active(actor) && interrupts == before + 1, "failed group cannot keep a stale skill alive");

        Console.WriteLine($"BOSS REPLAY WITH LEASE {(failed == 0 ? "PASS" : "FAIL")} {checks-failed}/{checks}");
        if (failed != 0) throw new InvalidOperationException($"{failed} callback lease checks failed");
    }
}
'@ | Set-Content -LiteralPath $lease -Encoding utf8NoBOM
    $fixture = & (Join-Path $repo 'build/gates/Compile-InMemory.ps1') -Sources @($source,$lease) -References ($refs + $proxy + $dll) -AsPartsFixture
    $eyeLife, $eyeHint = 1918, 20991.0
    if ($StoryArchive) {
        $eye = & (Join-Path $PSScriptRoot 'fixtures/StoryBossTrace.ps1') -Archive $StoryArchive
        $eyeLife, $eyeHint = [int]$eye.before, [double]$eye.scalar
    }
    $fixture.GetType('BossCombatReplayChecks', $true)::Run($dll, $eyeLife, $eyeHint)
    $fixture.GetType('BossCombatReplayChecks', $true)::RunLease()
} finally {
    $env:DCCM_OverridePath_CORE_ROOT = $oldRoot
    $dir = Get-Item -LiteralPath $private
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($dir.Parent.FullName -ne $tempRoot -or !$dir.Name.StartsWith('tc-boss-replay-') -or
        $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected fixture directory $private" }
    Remove-Item -LiteralPath $dir.FullName -Recurse -Force
}
