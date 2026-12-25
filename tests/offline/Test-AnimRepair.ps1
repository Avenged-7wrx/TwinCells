# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
Write-Output "ANIM-REPAIR SHA256=$((Get-FileHash -LiteralPath $dll).Hash)"
$work = [IO.Directory]::CreateTempSubdirectory('tc-anim-repair-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$work/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy',
    '0Harmony','Newtonsoft.Json','HashlinkNET.Bytecode','MonoMod.Core','MonoMod.RuntimeDetour','MonoMod.Utils','Mono.Cecil') {
    $path = Join-Path $RefDir "$name.dll"
    $null = [Reflection.Assembly]::LoadFrom($path)
    if ($name -ne 'GameProxy') { $path }
}
$null = [Reflection.Assembly]::LoadFrom($dll)
& "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
$source = "$work/AnimRepairChecks.cs"
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using dc.en;
using dc.libs.heaps.slib;
using dc.tool;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Network;
using HarmonyLib;
using Steamworks;
using TwinCells.Diagnostics;

public static class AnimRepairChecks
{
    static readonly Harmony Hooks = new("TwinCells.Offline.AnimRepair");
    static readonly List<string> Lines = new();
    static readonly List<string> Errors = new();
    static readonly HSprite Sprite = Blank<HSprite>();
    static readonly dc.String Group = Blank<dc.String>();
    static readonly dc.pr.Level Level = Blank<dc.pr.Level>();
    static readonly Type Entry = typeof(ModEntry);
    static readonly System.Reflection.MethodInfo Coords = AccessTools.Method(Entry, "SendHeroCoords");
    static ModEntry mod = null!;
    static NetNode net = null!;
    static long now;
    static int checks;
    static nint levelId = 1;
    static string group = "";
    static T Blank<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }
    static void Set(object o, string name, object value) => AccessTools.Field(o.GetType(), name).SetValue(o, value);
    static void Check(bool ok, string why) { checks++; if (!ok) Errors.Add(why); }
    static void Patch(Type type, string method, string prefix) =>
        Hooks.Patch(AccessTools.Method(type, method), new HarmonyMethod(typeof(AnimRepairChecks), prefix));
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Skip() => false;
    static bool Send(string line, ref Task __result)
    {
        if (!net.PairWorldOpen) return true; // exercise the real lobby-only send gate
        Lines.Add(line);
        __result = Task.CompletedTask;
        return false;
    }
    static bool GetSprite(ref HSprite __result) { __result = Sprite; return false; }
    static bool GetGroup(ref dc.String __result) { __result = Group; return false; }
    static bool Text(ref string __result) { __result = group; return false; }
    static bool GetLevel(ref dc.pr.Level __result) { __result = Level; return false; }
    static bool Pointer(ref nint __result) { __result = levelId; return false; }
    static long Ms(int ms) => Stopwatch.Frequency + ms * Stopwatch.Frequency / 1000;
    static void Setup(bool steam = true, NetRole role = NetRole.Client)
    {
        Lines.Clear();
        now = Ms(0);
        group = "";
        mod = Blank<ModEntry>();
        net = Blank<NetNode>();
        ModEntry.me = Blank<Hero>();
        ModEntry._net = net;
        Set(mod, "_netRole", role);
        Set(net, "_role", role);
        Set(net, "ID", role == NetRole.Host ? 1 : 2);
        Set(net, "_connectedClientCount", 1);
        Set(net, "_useSteamTransport", steam);
        net.MotionClock = () => now;
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, net);
    }
    static void Body(string name, int? queue = null, bool? g = null)
    {
        group = name;
        AccessTools.Method(Entry,"SendHeroAnim").Invoke(mod,[name,queue,g,false]);
    }
    static void Head(string name) => AccessTools.Method(Entry,"SendHeadAnim").Invoke(mod,[name]);
    static void Tick(int ms)
    {
        now = Ms(ms);
        Coords.Invoke(mod, null);
    }

    // Same 48-frame clocks as Test-MobDraw. Supply stationary/locomotion transitions
    // and a repeated head play. Count actual SendPublic payloads with the protocol LF.
    static void Trace(bool steam, int fps)
    {
        Setup(steam);
        for (int i = 0; i < 48; i++)
        {
            now = Stopwatch.Frequency + i * Stopwatch.Frequency / fps;
            Body(i < 12 ? "idle" : i < 32 ? "run" : "walk");
            Head(i < 24 ? "idle" : "run");
            Coords.Invoke(mod, null);
        }
        int Bytes(string s) => ProtocolWire.EncodeLine(s, 8192).Bytes.Length;
        int body = Lines.Where(s => s.StartsWith("ANIM|")).Sum(Bytes);
        int head = Lines.Where(s => s.StartsWith("HEADANIM|")).Sum(Bytes);
        int reliable = Lines.Where(s => NetNode.ResolveSteamSendType(s) == EP2PSend.k_EP2PSendReliable).Sum(Bytes);
        double rate = fps / 48.0;
        Console.WriteLine(FormattableString.Invariant($"ANIM steam={steam} fps={fps} frames=48 lines={Lines.Count} body_Bps={body*rate:F2} head_Bps={head*rate:F2} total_Bps={(head+body)*rate:F2} steam_reliable_Bps={reliable*rate:F2}"));
        // Each of the two names lasts 24 frames. Count 300 ms deadlines within each name.
        int framesPerHeadRepeat = (fps * 300 + 999) / 1000;
        int heads = Lines.Count(s => s.StartsWith("HEADANIM|"));
        Check(heads == (steam ? 2 * (1 + 23 / framesPerHeadRepeat) : 2), "head cadence " + fps);
        Check(steam ? Lines.Count > 5 : Lines.Count == 5, "Steam-only repair " + fps);
    }

    static void Cadence()
    {
        Setup();
        Body("run",3,false);
        Tick(25);
        Body("run",3,false);
        foreach (var (ms,count) in new[] {(32,1),(33,2),(65,2),(66,3),(365,3),(366,4),(665,4),(666,5)})
        {
            Tick(ms);
            Check(Lines.Count == count, "cadence " + ms);
        }
        Check(Lines.All(x => x == "ANIM|2|run|3|0"), "force preserved tuple");
        Body("run",4,true);
        Tick(698);
        Check(Lines.Count == 6, "tuple change restarts clock");
        Tick(699);
        Check(Lines.Count == 7 && Lines.Last() == "ANIM|2|run|4|1", "new tuple repair");
        foreach (string name in new[] {"idle","RUN","walk","attack","w_sword","shield","dive","jump","fall","land",
            "climb","volte","walkOut","runAttack","idleShield","walkDive","runWeapon","hurt","roll"})
        {
            Setup();
            Body("idle");
            Body(name);
            int sent = Lines.Count;
            Tick(33);
            Check(Lines.Count == sent + (name is "idle" or "RUN" or "walk" ? 1 : 0), "loop set " + name);
        }
        Setup();
        Body("idle");
        group = "run";
        Tick(33);
        group = "idle";
        var depth = AccessTools.Field(typeof(KingWeaponSupport), "_contextDepth");
        depth.SetValue(null, 1);
        Tick(66);
        depth.SetValue(null, 0);
        Set(mod, "_visualOnlyWeaponAnimUntilTicks", Ms(370));
        Tick(370);
        Check(Lines.Count == 1, "group, KingContext or visual window");
        Tick(371);
        Check(Lines.Count == 2, "resume after suppression");
        Setup();
        Body("idle");
        Lines.Clear(); // lose the original edge
        Tick(45);
        Tick(66);
        Check(Lines.SequenceEqual(new[]{"ANIM|2|idle||","ANIM|2|idle||"}), "late first frame, anchored second");
        Tick(950);
        Tick(951);
        Check(Lines.Count == 3, "no catch-up burst");
    }

    static void Heads()
    {
        foreach (bool steam in new[] {true,false})
        {
            Setup(steam);
            Body("hurt"); // no body loop to piggyback on
            Head("idle");
            Check(Lines.Last() == "HEADANIM|2|idle", "head edge");
            Lines.Clear(); // lose it on Steam
            Tick(299);
            Head("idle");
            Check(Lines.Count == 0, "early head duplicate " + steam);
            Tick(300);
            Tick(301);
            Check(steam ? Lines.SequenceEqual(new[]{"HEADANIM|2|idle"}) : Lines.Count == 0, "heal lost head " + steam);
            if (steam && Lines.Count == 1)
            {
                PositionRemote(2);
                net.HandleLine(Lines.Single(),2,out _);
                var frame = TakeFrame();
                Check(frame.HasHeadAnim && frame.HeadAnim == "idle","head snapshot");
                Check(!TakeFrame().HasHeadAnim,"acknowledged head is not offered again");
            }
            Head("run");
            Tick(600);
            Check(Lines.Last() == "HEADANIM|2|run" && Lines.Count == (steam ? 2 : 1), "changed head " + steam);
            Tick(601);
            Check(Lines.Count(x => x == "HEADANIM|2|run") == (steam ? 2 : 1), "new head deadline " + steam);
        }
    }

    static void Boundaries()
    {
        foreach (bool steam in new[] {true,false})
        foreach (string reason in new[] {"level","guest ID","host join","rejoin","seat reuse","weapon","teardown"})
        {
            Setup(steam, reason is "host join" or "rejoin" or "seat reuse" ? NetRole.Host : NetRole.Client);
            Body("walk",3,true);
            Head("idle");
            group = "run"; // live sprite, not the old tuple
            switch (reason)
            {
                case "level": levelId++; break;
                case "guest ID": Set(net,"ID",3); break;
                case "host join": Set(net,"_connectedClientCount",2); break;
                case "rejoin":
                    Set(net,"_connectedClientCount",0);
                    Tick(1);
                    Set(net,"_connectedClientCount",1);
                    break;
                case "seat reuse": Set(net,"_seatRevisions",new int[]{0,0,1,0,0}); break;
                case "weapon": AccessTools.Method(Entry,"ResetHeroAnim").Invoke(mod,null); break;
                case "teardown":
                    AccessTools.Method(Entry,"ClearCoopGhostRuntimeRefs").Invoke(mod,null);
                    group = "";
                    break;
            }
            Lines.Clear();
            Tick(16);
            bool repair = steam && reason is "guest ID" or "host join" or "rejoin" or "seat reuse";
            string tag = reason + " Steam=" + steam;
            string run = $"ANIM|{net.id}|run||";
            string head = $"HEADANIM|{net.id}|idle";
            Check(repair ? Lines.Count == 2 && Lines.Contains(run) && Lines.Contains(head) : Lines.Count == 0,
                "scope first frame " + tag);
            Tick(49);
            Check(repair ? Lines.Count == 3 && Lines.Count(x => x == run) == 2 && Lines.Contains(head) : Lines.Count == 0,
                "scope rearm " + tag);
            Lines.Clear();
            Head("idle");
            Body("walk",3,true);
            bool keepHead = repair || reason == "weapon";
            Check(Lines.Count == (keepHead ? 1 : 2) && Lines.Contains($"ANIM|{net.id}|walk|3|1"),
                "fresh head/body " + tag);
        }
        foreach (string name in new[] {"idle","walk","jump","walkOut","runAttack","shield",""})
        {
            Setup();
            Body("run");
            group = name;
            Set(net,"ID",3);
            Tick(16);
            Check(name is "idle" or "walk" ? Lines.Last() == $"ANIM|3|{name}||" : Lines.Count == 1, "scope group " + name);
        }
        Setup();
        Body("run",3,true);
        Head("idle");
        Set(net,"ID",3);
        Lines.Clear();
        Head("idle"); // the head hook can detect a scope change before SendHeroCoords
        Tick(16);
        Check(Lines.Count == 2 && Lines.Contains("HEADANIM|3|idle") && Lines.Contains("ANIM|3|run||"),
            "head first on rejoin");
        Setup();
        Body("walk");
        Head("run");
        Lines.Clear();
        foreach (int ms in new[]{20,130,260})
        {
            now = Ms(ms);
            AccessTools.Method(Entry,"ResetHeroAnim").Invoke(mod,null);
        }
        Tick(299);
        Check(Lines.Count == 0,"weapon clears body deadline");
        Tick(300);
        Check(Lines.SequenceEqual(new[]{"HEADANIM|2|run"}),"attacks preserve original head deadline");
        Tick(600);
        Check(Lines.SequenceEqual(new[]{"HEADANIM|2|run","HEADANIM|2|run"}),"head continues after attacks");

        // ID can arrive before PAIR allows gameplay records. Reopening the gate
        // alone changes neither peer count nor ID and must not wait for a timer.
        Setup();
        Body("walk",3,true);
        Head("idle");
        Lines.Clear();
        Set(net,"_pairLink",new NetNode.PairLink(null));
        Set(net,"ID",3);
        group = "run";
        Tick(16);
        Check(!net.PairWorldOpen && Lines.Count == 0,"PAIR still in lobby");
        Set(net,"_pairLink",null!);
        Tick(32);
        Check(net.PairWorldOpen && Lines.Count == 2 && Lines.Contains("HEADANIM|3|idle") &&
            Lines.Contains("ANIM|3|run||"),"first admitted frame");
    }

    static void PositionRemote(int id)
    {
        Set(net, "_sync", new object());
        Set(net, "_pendingAttacks", new NetNode.PendingQueue<NetNode.RemoteAttack>(1024));
        Set(net, "_remotes", Activator.CreateInstance(AccessTools.Field(typeof(NetNode), "_remotes").FieldType)!);
        var state = AccessTools.Method(typeof(NetNode), "GetOrCreateRemoteLocked").Invoke(net,[id])!;
        Set(state,"HasDisplayPosition",true);
    }

    // Observe the decoder before presentation drains the queue. Only the wire
    // tuple matters here, not the timestamp or the loop classification.
    static bool Decoded(params (string Name,int? Queue,bool? G)[] expected)
    {
        var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
        object Field(string name) => AccessTools.Field(state.GetType(),name).GetValue(state)!;
        var edges = (System.Collections.IEnumerable)Field("_animations");
        return edges.Cast<ITuple>().Select(e => ((string)e[0]!, (int?)e[1], (bool?)e[2])).SequenceEqual(expected)
            && (int)Field("_animationNameBytes") == expected.Sum(e => e.Name.Length * sizeof(char));
    }

    // Simulate the cinematic presenter. The ordinary presenter runs in Guard.
    static NetNode.RemoteSnapshot TakeFrame(bool played = true)
    {
        net.TryConsumeRemoteSnapshot(out var frames);
        try
        {
            var f = frames.Single();
            if (played && f.HasAnim) net.AckAnimation(f.Id);
            if (played && f.HasHeadAnim) net.AckHeadAnimation(f.Id,f.HeadAnim!);
            return f;
        }
        finally { NetNode.ReleaseConsumedList(frames); }
    }

    static (string? Name,int? Queue,bool? G) Take(bool played = true)
    {
        var f = TakeFrame(played);
        return (f.HasAnim ? f.Anim : null, f.AnimQueue, f.AnimG);
    }

    static void Park()
    {
        Setup();
        PositionRemote(1);
        void Feed(string tuple) => net.HandleLine("ANIM|1|" + tuple,1,out _);
        Feed("idle||");
        Check(Take().Item1 == "idle","initial idle");
        for (int i=1; i<=33; i++) { now = Ms(i*300); Feed("idle||"); }
        now = Ms(10000);
        Feed("run|3|1");
        Check(Decoded(("run",3,true)), "new loop supersedes parked idle refreshes");
        Check(Take() == ("run",3,true) && Decoded() && Take().Name == null, "first consume after park");
        PositionRemote(1);
        Feed("run|3|1");
        Feed("run|3|1");
        Check(Decoded(("run",3,true)), "coalesce identical queued loops");
        Check(Take() == ("run",3,true) && Take().Item1 == null, "keep one repair when alone");
        Feed("run|3|1");
        Feed("run|3|1");
        Check(Take() == ("run",3,true) && Take().Item1 == null, "repair after prior consume");
        PositionRemote(1);
        Feed("walk|1|0");
        Feed("walk|2|0");
        Feed("walk|2|1");
        Feed("hurt||");
        Feed("hurt||");
        Check(Decoded(("walk",1,false),("walk",2,false),("walk",2,true),("hurt",null,null),("hurt",null,null)),
            "distinct tuples and repeated one-shots decoded in order");
        Check(Take() == ("hurt",null,null) && Decoded() && Take().Name == null, "only newest hurt presented");
        foreach (int age in new[]{149,150})
        {
            PositionRemote(1);
            now = Ms(0);
            Feed("roll|2|1");
            now = Ms(age);
            Feed("run|3|0");
            Check(Decoded(("roll",2,true),("run",3,false)), "decoded shot then loop " + age);
            if (age == 149) Check(Take() == ("roll",2,true) && Decoded(), "fresh shot leads by one frame");
            Check(Take(false) == ("run",3,false) && Decoded() && Take() == ("run",3,false) && Take().Name == null,
                "loop retries until acknowledged after shot aged " + age);
        }
        foreach (int gap in new[]{250,251})
        {
            PositionRemote(1);
            now = Ms(0);
            Feed("idle||");
            Feed("walk|2|0");
            now = Ms(gap);
            Feed("hurt|3|1");
            Check(Take() == (gap == 250 ? ("hurt",3,true) : ("walk",2,false)) && Decoded() && Take().Name == null,
                "newest edge or newest loop after gap " + gap);
        }
        foreach (string action in new[]{"ATK","INT"})
        {
            Setup(false);
            PositionRemote(1);
            Feed("run||");
            net.HandleLine("ATK|1|Sword|0|1|" + action,1,out _);
            Feed("run||");
            Check(Decoded(("run",null,null),("run",null,null)), "TCP equal loops straddle " + action);
            Check(Take().Name == "run" && Decoded() && Take().Name == null, "cinematic folds once across " + action);
            net.TryConsumeRemoteAttacks(out var attacks);
            try
            {
                var expected = action == "ATK" ? RemoteAttackAction.Attack : RemoteAttackAction.Interrupt;
                Check(attacks.Count == 1 && attacks[0].Id == 1 && attacks[0].Action == expected,
                    "fold preserves separate weapon action " + action);
            }
            finally { NetNode.ReleaseConsumedList(attacks); }
        }
        Setup();
        PositionRemote(1);
        Feed("idle||");
        net.HandleLine("ATK|3|Sword|0|1|ATK",3,out _);
        Feed("idle||");
        Check(Decoded(("idle",null,null)), "other actor does not split decoded repeat");
        Check(Take().Name == "idle" && Take().Name == null,"other actor does not split repeat");
    }

    // The real manager runs queueAttack -> UpdateCore -> isReady/interrupt/INV/fault,
    // with an inert inventory, clock-independent weapon and observable sprite.
    static readonly AnimManager Animator = Blank<AnimManager>();
    static readonly dc.pr._Game GameClass = Blank<dc.pr._Game>();
    static readonly InventItem Original = Blank<InventItem>();
    static InventItem equipped = Original;
    static bool ready, fault, visual, charging;
    static string haxe = "";
    static int plays;
    static bool GetAnim(ref AnimManager __result) { __result = Animator; return false; }
    static bool Haxe(string __0, ref dc.String __result) { haxe = __0; __result = Group; return false; }
    static bool Play(ref AnimManager __result) { plays++; group = haxe; __result = Animator; return false; }
    static bool GetHero(ref Hero __result) { __result = ModEntry.me!; return false; }
    static bool Game(ref dc.pr._Game __result) { __result = GameClass; return false; }
    static bool Equipped(ref InventItem __result) { __result = equipped; return false; }
    static bool Kind(ref string __result) { __result = visual ? "Flint" : "Sword"; return false; }
    static bool Permanent(InventItem __instance, ref int __result)
    { __result = ReferenceEquals(__instance, Original) ? 1 : 2; return false; }
    static bool Ready(ref bool __result) { __result = ready; return false; }
    static bool Charging(ref bool __result) { __result = charging; return false; }
    static bool Interrupt() { charging = false; return false; }
    static readonly List<string> Weapons = new();
    static bool Converge(string kindId, int slot, ref bool __result) { Weapons.Add(kindId + "/" + slot); __result = true; return false; }
    static bool Alive(ref int __result) { __result = 1; return false; }
    static bool Retire() { retired++; return false; }
    static bool Create(ref Weapon __result) { __result = Blank<Weapon>(); return false; }
    static int facing, prepared, stepped, retired;
    static double bodyScale, stepScale;
    static bool dirty;
    static bool ReadScale(ref double __result) { __result = bodyScale; return false; }
    static bool Scale(double __0) { bodyScale = __0; return false; }
    static bool Dirty(bool __0) { dirty = __0; return false; }
    static bool Turn(int __0) { facing = __0; return false; }
    static bool Prepare()
    {
        prepared = facing;
        ready = false;
        if (blow == null) group = "swing";
        else { pressedAt = now; begun = false; }
        return false;
    }
    static bool Fixed()
    {
        stepped = facing;
        if (blow != null)
        {
            // OldSkill.hx:169 plays the pose after the charge. The weapon is ready again at the end of its cooldown.
            if (!begun && now >= pressedAt + Ms(blow.Charge) - Ms(0)) { begun = true; group = blow.Name; poseEnd = now + Ms(blow.Pose) - Ms(0); poseId++; }
            ready = now >= pressedAt + Ms(blow.Charge + blow.Cooldown) - Ms(0);
        }
        stepScale = bodyScale; // Weapon FX are children of the borrowed hero.spr.
        if (fault) throw new InvalidOperationException("fixture");
        return false;
    }
    // Harmony cannot clone the generated calli with Ref<bool>. Substitute only that leaf.
    static AnimManager Stop(AnimManager anim, HaxeProxy.Runtime.Ref<bool> unused) => anim;
    static IEnumerable<CodeInstruction> StopLeaf(IEnumerable<CodeInstruction> instructions)
    {
        var native = AccessTools.Method(typeof(AnimManager),"stopOnLastFrame",[typeof(HaxeProxy.Runtime.Ref<bool>)]);
        int count = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(native))
            {
                instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(AnimRepairChecks),nameof(Stop));
                count++;
            }
            yield return instruction;
        }
        if (count != 1) throw new Exception("expected one stopOnLastFrame");
    }
    static void WeaponLeaves()
    {
        Patch(typeof(HSprite),"get__animManager",nameof(GetAnim));
        Patch(typeof(ModCore.Utilities.StringUtils),"AsHaxeString",nameof(Haxe));
        Patch(typeof(AnimManager),"play",nameof(Play));
        Patch(typeof(AnimManager),"loop",nameof(Skip));
        Patch(typeof(AnimManager),"set_genSpeed",nameof(Skip));
        Patch(typeof(HeroHead),"get_customHeadSpr",nameof(GetSprite));
        Patch(typeof(dc.Entity),"setPosPixel",nameof(Skip));
        Patch(typeof(dc.Entity),"set_dir",nameof(Turn));
        Patch(typeof(dc.h2d.Object),"get_scaleX",nameof(ReadScale));
        Patch(typeof(dc.h2d.Object),"set_scaleX",nameof(Scale));
        Patch(typeof(dc.h2d.Object),"set_posChanged",nameof(Dirty));
        Patch(typeof(GhostHero),"SetLabel",nameof(Skip));
        Patch(Entry,"PlaceMotionSprite",nameof(Skip));
        Patch(Entry,"ShouldKeepRemoteKingVisibleInRoom",nameof(Yes));
        Patch(Entry,"IsRemoteReviveVisibilityGraceActive",nameof(Skip));
        Patch(Entry,"TryApplyRemoteWeaponUpdate",nameof(Converge));
        Patch(typeof(dc.Entity),"removeAllAffects",nameof(Skip));
        Patch(typeof(dc.pr.Game),"get_Class",nameof(Game));
        Patch(typeof(dc.pr._Game),"get_ME",nameof(Skip));
        Patch(typeof(HeroManager),"get_hero",nameof(GetHero));
        Patch(typeof(dc.tool.hero.HeroWeaponsManager),"getWeaponAttackSpeed",nameof(Skip));
        Patch(typeof(Inventory),"getEquippedWeaponOn",nameof(Equipped));
        Patch(typeof(InventItem),"get_kind",nameof(Skip));
        Patch(typeof(InventItem),"get_permanentId",nameof(Permanent));
        Patch(typeof(KingWeaponsManager),"GetWeaponKindId",nameof(Kind));
        Patch(typeof(KingWeaponSupport),"SyncSource",nameof(Skip));
        Patch(typeof(KingWeaponSupport),"RetireRemoteWeapon",nameof(Retire));
        // A weapon switch goes through the manager's rebuild. Only its native create and bind are inert.
        Patch(typeof(KingWeaponSupport),"CreateWeaponCandidate",nameof(Create));
        Patch(typeof(KingWeaponSupport),"ActivateRemoteWeapon",nameof(Skip));
        Patch(typeof(Weapon),"isReady",nameof(Ready));
        Patch(typeof(Weapon),"prepare",nameof(Prepare));
        Patch(typeof(Weapon),"fixedUpdate",nameof(Fixed));
        Patch(typeof(Weapon),"isCharging",nameof(Charging));
        Patch(typeof(Weapon),"interrupt",nameof(Interrupt));
        foreach (string method in new[]{"get_destroyed","postUpdate"})
            Patch(typeof(Weapon),method,nameof(Skip));
        foreach (string method in new[]{"tryToCancel","onShieldReleased","onShieldHolding"})
            Patch(typeof(BaseShield),method,nameof(Skip));
        Hooks.Patch(AccessTools.Method(Entry,"PlayGhostAnim"),
            transpiler:new HarmonyMethod(typeof(AnimRepairChecks),nameof(StopLeaf)));
        Patch(typeof(dc.Entity),"get_life",nameof(Alive));
        Patch(typeof(dc.Entity),"get__targetable",nameof(Yes));
        Patch(typeof(dc.Entity),"get_destroyed",nameof(Skip));
        foreach (string method in new[]{"TriggerRemoteDiveAttackStart","TriggerRemoteDiveAttackLand"})
            Hooks.Patch(AccessTools.Method(typeof(GhostKing),method),
                transpiler:new HarmonyMethod(typeof(AnimRepairChecks),nameof(StopLeaf)));
    }

    static void Presenter(bool steam)
    {
        Setup(steam);
        PositionRemote(1);
        ModEntry._ghost = Blank<GhostHero>();
        ModEntry.clients[0] = Blank<GhostKing>();
        foreach (var name in new[]{"_remoteDowned","_pendingClientDisposeTicks"})
            Set(mod,name,Activator.CreateInstance(AccessTools.Field(Entry,name).FieldType)!);
    }

    static void HeadRecovery()
    {
        var cache = (string?[])AccessTools.Field(Entry,"clientLastHeadAnims").GetValue(null)!;
        foreach (bool steam in new[]{false,true})
        {
            Presenter(steam);
            cache[0] = null;
            int before = plays;
            net.HandleLine("HEADANIM|1|custom",1,out _);
            mod.ReceiveGhostCoords();
            Check(plays == before && cache[0] == null,"no head built " + steam);
            ModEntry.clients[0]!.head = Blank<HeroHead>();
            mod.ReceiveGhostCoords();
            Check(plays == before+1 && group == "custom" && cache[0] == "custom","late head " + steam);
            mod.ReceiveGhostCoords();
            Check(plays == before+1,"no duplicate after first play " + steam);
            ModEntry.clients[0] = null!; // native shell has gone away
            mod.DisposeClientSlot(0,false);
            ModEntry.clients[0] = Blank<GhostKing>();
            ModEntry.clients[0]!.head = Blank<HeroHead>();
            group = "idle";
            before = plays;
            mod.ReceiveGhostCoords();
            Check(plays == before+1 && group == "custom" && cache[0] == "custom","recreated ghost " + steam);
            net.HandleLine("HEADANIM|1|custom",1,out _);
            mod.ReceiveGhostCoords();
            Check(plays == before+1,"same name after recreation " + steam);
            net.TryConsumeRemoteSnapshot(out var cine);
            try { Check(!cine.Single().HasHeadAnim,"cinematic remains edge-triggered " + steam); }
            finally { NetNode.ReleaseConsumedList(cine); }
            var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
            AccessTools.Method(state.GetType(),"RetireWorld").Invoke(state,null);
            Set(state,"HasDisplayPosition",true);
            cache[0] = null;
            mod.ReceiveGhostCoords();
            Check(cache[0] == null,"no old head after world retirement " + steam);
        }
    }

    static KingWeaponsManager Equip(bool shield, out HashSet<string> quarantine)
    {
        var manager = Blank<KingWeaponsManager>();
        var king = ModEntry.clients[0]!;
        king.kingWeaponsManager = manager;
        king.inventory = Blank<Inventory>();
        Set(manager,"king",king);
        Set(manager,"weapon",shield ? Blank<BaseShield>() : Blank<Weapon>());
        Set(manager,"weaponItem",equipped = Original);
        Set(manager,"queuedActions",new Queue<(int,bool)>());
        quarantine = new HashSet<string>();
        Set(manager,"_quarantinedKinds",quarantine);
        Set(manager,"_visualOnlyNoticeKinds",new HashSet<string>());
        Set(manager,"_activeKindId","Sword");
        ready = true;
        visual = fault = charging = false;
        return manager;
    }

    static void Frame() => AccessTools.Method(Entry,"UpdateGhostWeapons").Invoke(mod,null);

    static void DeferredAttacks()
    {
        foreach (bool dialog in new[]{true,false})
        {
            string scenario = dialog ? "two dialog frames" : "weapon not ready";
            Presenter(false);
            var manager = Equip(false,out _);
            foreach (string line in new[]{"ANIM|1|run||","ATK|1|Sword|0|1|ATK","ANIM|1|run||"})
                net.HandleLine(line,1,out _);
            Check(Decoded(("run",null,null),("run",null,null)), "TCP decoded " + scenario);
            if (!dialog)
            {
                // B37 keeps a blocked press in the weapon manager after the net queue drains.
                ready = false;
                mod.ReceiveGhostAttacks();
                Frame();
            }
            mod.ReceiveGhostCoords();
            now = Ms(16);
            if (dialog) mod.ReceiveGhostCoords(); // part 04 only advances presence
            Check(!manager.IsAttackActive && group == "run", "pre-attack run " + scenario);
            now = Ms(32);
            ready = true;
            mod.ReceiveGhostAttacks();
            Frame();
            mod.ReceiveGhostCoords();
            Check(manager.IsAttackActive && group == "swing", "swing " + scenario);
            var pending = manager.PendingLoop.Name;
            now = Ms(48);
            ready = true;
            Frame();
            mod.ReceiveGhostCoords();
            Console.WriteLine($"TCP {scenario}: latched={pending ?? "-"} after={group}");
            Check(!manager.IsAttackActive && group == "run", "restore run after " + scenario);
        }
        foreach (bool replace in new[]{false,true})
        {
            Presenter(false);
            var manager = Equip(false,out _);
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            ready = false;
            Frame();
            if (replace) net.HandleLine("ANIM|1|run||",1,out _);
            mod.ReceiveGhostCoords();
            now = Ms(16);
            net.HandleLine("ANIM|1|walk|4|1",1,out _);
            Frame();
            mod.ReceiveGhostCoords();
            Check(group == "walk" && !manager.IsAttackActive, "new loop while waiting replace=" + replace);
            now = Ms(32);
            ready = true;
            Frame();
            mod.ReceiveGhostCoords();
            Check(manager.PendingLoop == ("walk",4,true) && group == "swing", "latest waiting loop replace=" + replace);
            now = Ms(48);
            ready = true;
            Frame();
            Check(group == "walk" && manager.PendingLoop.Name == null, "restore latest waiting loop replace=" + replace);
        }
    }

    static void AttackFacing()
    {
        foreach (int jitter in new[]{20,40})
        foreach (bool delay in new[]{false,true})
        {
            string scenario = $"J={jitter} delayed={delay}";
            Presenter(false);
            var manager = Equip(false,out _);
            var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
            var history = (TwinCells.Presence.PositionHistory)AccessTools.Field(state.GetType(),"History").GetValue(state)!;
            Set(state,"HasRemote",true);
            Set(state,"Dir",-1);
            history.Add(Ms(0),0,0,0,1,1);
            now = Ms(32 + jitter);
            history.Add(now,12,0,32,2,-1);
            prepared = stepped = 0;
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            Check(facing == 1, "lagged before press " + scenario);
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            var frame = AccessTools.Field(Entry,"_presenceFrameStamp");
            void Tick()
            {
                now += Ms(8)-Ms(0);
                frame.SetValue(null,ModEntry.BootFrame+1);
                Frame();
                mod.ReceiveGhostCoords();
            }
            if (delay)
            {
                ready = false;
                Tick();
                Check(!manager.IsAttackActive && facing == -1, "unready press " + scenario);
                ready = true;
            }
            Frame();
            Check(prepared == -1 && stepped == -1, "prepare and first fixed step after turn " + scenario);
            mod.ReceiveGhostCoords();
            Tick();
            Check(manager.IsAttackActive && group == "swing" && stepped == -1 && facing == -1,
                  "weapon and sprite agree across frames " + scenario);
            // A later turn must wait for the swing to release the sprite.
            now += Ms(100)-Ms(0);
            Set(state,"Dir",1);
            history.Add(now,24,0,48,3,1);
            Tick();
            Check(manager.IsAttackActive && facing == -1 && stepped == -1, "whole swing owns facing " + scenario);
            if (delay)
            {
                net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
                mod.ReceiveGhostAttacks();
                Tick();
                Check(facing == -1 && stepped == -1, "next blocked press cannot turn active swing " + scenario);
                ready = true;
                Tick();
                Check(manager.IsAttackActive && prepared == 1 && stepped == 1 && facing == 1,
                      "chain changes facing on actual prepare " + scenario);
            }
            ready = true;
            Tick();
            Check(!manager.IsAttackActive && facing == 1, "release to caught-up cursor " + scenario);
        }
    }

    static void SplitAttack()
    {
        var frame = AccessTools.Field(Entry,"_presenceFrameStamp");
        void Pose(int seq, int stamp, int dir)
        {
            if (seq==1) Set(net,"_clientBaselineReceived",1);
            Span<char> clock = stackalloc char[12];
            int n = TwinCells.Presence.PositionHistory.WriteClock(stamp,clock);
            net.HandleLine($"1|{12*(seq-1)}|0|{dir}|A|{seq}|0|0|0|{clock[..n]}",1,out _);
            var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
            if ((long)AccessTools.Field(state.GetType(),"LastPositionSequence").GetValue(state)! != seq)
                throw new Exception("split pose was not admitted");
        }
        void Draw(int time)
        {
            now = Ms(time);
            frame.SetValue(null,ModEntry.BootFrame+1);
            stepped = 0;
            Frame();
            mod.ReceiveGhostCoords();
        }
        foreach (bool steam in new[]{false,true})
        foreach (int jitter in new[]{20,40})
        foreach (int delay in new[]{16,35,50,51,80})
        {
            var scenario = $"steam={steam} J={jitter} turn=+{delay}";
            int bind = 32+jitter;
            Presenter(steam);
            var manager = Equip(false,out _);
            Pose(1,0,1);
            now = Ms(bind);
            Pose(2,32,1);
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            prepared = 0;
            bodyScale = 1.25;
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Draw(bind);
            Check(prepared==1 && facing==1 && stepped==1 && manager.IsAttackActive, "ATK first " + scenario);
            dirty = false;
            now = Ms(bind+delay);
            Pose(3,64,-1);
            // Jitter, sender time and draw time must not shift the reader window.
            Draw(bind+delay+(steam && delay==35 ? 32 : 0));
            int want = delay<=50 ? -1 : 1;
            Check(facing==want && stepped==want && prepared==1 && manager.IsAttackActive,
                $"split body and step {scenario} body={facing} step={stepped}");
            Check(stepScale==want*1.25 && bodyScale==stepScale && (want==1 || dirty),
                $"same-frame swing FX {scenario} scale={stepScale}");
            if (delay<=50)
            {
                now = Ms(bind+70);
                Pose(4,96,1); // A correction must not extend the original window.
            }
            Draw(bind+100);
            bool held = manager.IsAttackActive && stepped==want && facing==want;
            Draw(bind+180);
            Check(held && manager.IsAttackActive && stepped==want && facing==want &&
                stepScale==want*1.25 && group=="swing", "split whole swing " + scenario);
            ready = true;
            Draw(bind+200);
            Check(!manager.IsAttackActive && facing==-want, "split release " + scenario);
        }
        // A long frame drains the turn together with its next confirmation. Only the
        // arrival of the turn itself decides whether the swing belongs to it.
        foreach (bool steam in new[]{false,true})
        foreach (int jitter in new[]{20,40})
        foreach (int delay in new[]{45,60})
        {
            var scenario = $"steam={steam} J={jitter} turn=+{delay} confirmed=+78";
            int bind = 32+jitter, want = delay<=50 ? -1 : 1;
            Presenter(steam);
            var manager = Equip(false,out _);
            Pose(1,0,1);
            now = Ms(bind);
            Pose(2,32,1);
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            prepared = 0;
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Draw(bind);
            now = Ms(bind+delay);
            Pose(3,32+delay,-1);
            now = Ms(bind+78);
            Pose(4,110,-1);
            Draw(bind+83);
            Check(prepared==1 && facing==want && stepped==want && manager.IsAttackActive,
                $"late drain body and step {scenario} body={facing} step={stepped}");
            Draw(bind+150);
            Check(facing==want && stepped==want && manager.IsAttackActive, "late drain whole swing " + scenario);
        }
        // The drain can stop between a press and its turn, at a LOOT_ line of a dying mob.
        // The reader stamped the turn first, but the hero update binds the press without it.
        foreach (bool steam in new[]{false,true})
        foreach (int jitter in new[]{20,40})
        {
            var scenario = $"steam={steam} J={jitter} turn=-65 confirmed=-32";
            int bind = 130+jitter;
            Presenter(steam);
            var manager = Equip(false,out _);
            Pose(1,0,1);
            now = Ms(32+jitter);
            Pose(2,32,1);
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            prepared = 0;
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Draw(bind);
            Check(prepared==1 && facing==1 && manager.IsAttackActive, "press binds before the queued turn " + scenario);
            now = Ms(bind-65);
            Pose(3,65,-1);
            now = Ms(bind-32);
            Pose(4,98,-1);
            Draw(bind+17);
            Check(facing==-1 && stepped==-1 && prepared==1 && manager.IsAttackActive,
                $"queued turn body and step {scenario} body={facing} step={stepped}");
            Draw(bind+150);
            Check(facing==-1 && stepped==-1 && manager.IsAttackActive, "queued turn whole swing " + scenario);
        }
        foreach (int jitter in new[]{20,40})
        {
            Presenter(false);
            var manager = Equip(true,out _);
            int bind = 32+jitter;
            Pose(1,0,1);
            now = Ms(bind);
            Pose(2,32,1);
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            void Pulse()
            {
                net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
                mod.ReceiveGhostAttacks();
            }
            Pulse();
            Draw(bind);
            Check(manager.IsShieldActive && facing==1, "shield raised J="+jitter);
            now = Ms(bind+80);
            Pose(3,112,-1);
            Pulse();
            Draw(bind+80);
            Check(manager.IsShieldActive && facing==1, "shield waits for cursor J="+jitter);
            Draw(bind+160);
            Pulse();
            Draw(bind+168);
            Check(manager.IsShieldActive && facing==-1 && stepped==-1, "shield follows cursor J="+jitter);

            // Press the other slot while the block is up. The manager retires the shield,
            // builds the sword and prepares it in one tick. The raised shield has no
            // override left, so only the manager's own callback can turn this prepare.
            now = Ms(bind+176);
            Pose(4,208,1);
            net.HandleLine("ATK|1|Sword|1|2|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Check(manager.IsShieldActive && manager.HasQueuedPress && facing==-1, "sword press waits behind the shield J="+jitter);
            prepared = retired = 0;
            ready = true;
            Draw(bind+176);
            Check(retired==1 && prepared==1 && stepped==1 && facing==1 && !manager.IsShieldActive && manager.IsMeleeSwingActive,
                $"shield to sword prepares on the new turn J={jitter} retired={retired} prepare={prepared} step={stepped} body={facing}");
            Draw(bind+184);
            Check(manager.IsMeleeSwingActive && stepped==1 && facing==1, "sword keeps the new turn J="+jitter);
        }
        foreach (int jitter in new[]{20,40})
        {
            Presenter(false);
            var manager = Equip(false,out _);
            int bind = 32+jitter;
            Pose(1,0,1);
            now = Ms(bind);
            Pose(2,32,1);
            ModEntry.InvalidatePresentedDir(0);
            mod.ReceiveGhostCoords();
            net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Draw(bind);
            now = Ms(bind+35);
            Pose(3,67,-1);
            mod.ReceiveGhostCoords(); // dialog presence without a weapon tick
            Check(manager.IsAttackActive && facing==-1, "draw corrects split turn J="+jitter);
            ready = true;
            Draw(bind+36);
            Check(!manager.IsAttackActive && stepped==-1 && facing==-1, "short corrected swing bridges cursor J="+jitter);
        }
    }

    static void Guard()
    {
        WeaponLeaves();
        Check(!AccessTools.Property(typeof(KingWeaponsManager),"IsAttackActive").CanWrite, "read-only attack status");
        var cache = (string?[])AccessTools.Field(Entry, "clientLastBodyAnims").GetValue(null)!;
        var queues = (int?[])AccessTools.Field(Entry, "clientLastBodyAnimQueues").GetValue(null)!;
        var flags = (bool?[])AccessTools.Field(Entry, "clientLastBodyAnimGs").GetValue(null)!;
        var apply = AccessTools.Method(Entry,"ApplyGhostBodyAnim");
        bool Should(int slot, string name, int? q=null, bool? g=null) =>
            (bool)AccessTools.Method(Entry,"ShouldPlayGhostBodyAnim").Invoke(null,
                [slot,ModEntry.clients[slot]?.kingWeaponsManager,name,q,g])!;
        void Receive(string name, int? q=null, bool? g=null)
        {
            if (Should(0,name,q,g)) apply.Invoke(mod,[0,ModEntry.clients[0],name,q,g]);
        }

        Setup(true,NetRole.Host);
        Body("run",3,true);
        Lines.Clear(); // lose the edge, delay the repeat until ATK is active
        Tick(33);
        string delayed = Lines.Single();
        HeadRecovery();
        foreach (string end in new[]{"ready","INV","late reaffirm","shield","visual","quarantine","interrupt",
            "TCP drain","hurt ready","roll ready","hurt INV","roll INV","expired","filtered","fresh replacement",
            "TCP dialog","TCP active expiry","TCP late expiry","TCP cinematic","TCP head only",
            "TCP dive start","TCP dive land","TCP dive resume","hero-first INT","roll interrupt","hurt interrupt","expired interrupt"})
        {
            bool interrupt = end.EndsWith(" interrupt");
            Presenter(!end.StartsWith("TCP ") && !interrupt && end is not ("INV" or "roll INV"));
            var manager = Equip(end == "shield",out var quarantine);
            var king = ModEntry.clients[0]!;
            cache[0] = null;
            string initial = end == "INV" ? "run" : "idle";
            Receive(initial);
            Check(group == initial && !Should(0,initial), "initial loop " + end);

            if (end == "TCP drain")
            {
                foreach (string line in new[]{"ANIM|1|run||","ATK|1|Sword|0|1|ATK","ANIM|1|run||"})
                    net.HandleLine(line,1,out _);
                Check(Decoded(("run",null,null),("run",null,null)), "TCP both loops before ordinary presentation");
                mod.ReceiveGhostCoords();
                Check(Decoded() && group == "run" && cache[0] == "run","TCP pre-attack run");
            }
            else net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
            mod.ReceiveGhostAttacks();
            Frame();
            Check(manager.IsAttackActive && group == "swing" && cache[0] == null, "ATK start " + end);
            if (end == "hero-first INT")
            {
                charging = true;
                net.HandleLine("ATK|1|Sword|0|1|INT",1,out _);
                net.HandleLine("ANIM|1|roll|2|1",1,out _);
                mod.ReceiveGhostAttacks();
                Frame();
                mod.ReceiveGhostCoords();
                Check(!charging && !manager.IsAttackActive && group == "roll" &&
                    (cache[0],queues[0],flags[0]) == ("roll",2,true),
                    "hero INT before presence leaves the new reaction and flags intact");
                continue;
            }
            if (end == "shield") Set(manager,"_shieldLastPulseTicks",0L); // explicit release below
            int before = plays;
            Check(Should(1,"idle") && Should(0,"hurt"), "other slot and one-shot " + end);
            if (end == "shield" || end == "interrupt") Receive("jump");
            if (end != "TCP drain") net.HandleLine(end == "late reaffirm" ? delayed : "ANIM|1|run||",1,out _);
            mod.ReceiveGhostCoords();
            var edge = manager.PendingLoop;
            Check(edge.Name == "run" && (end != "late reaffirm" || edge == ("run",3,true)), "received tuple " + end);
            if (end == "TCP drain")
            {
                // A second offer here would renew the weapon guard's deadline.
                var deadlines = (long[])AccessTools.Field(Entry,"attackPoseUntil").GetValue(null)!;
                long deadline = deadlines[0];
                now = Ms(16);
                mod.ReceiveGhostCoords();
                Check(plays == before && manager.PendingLoop == edge, "weapon owns the one post-ATK repair");
                Check(deadline > now && deadlines[0] == deadline, "post-ATK repair does not renew the latch");
            }
            Check(plays == before && cache[0] == null, "cut swing " + end);
            Frame();
            Check(manager.IsAttackActive && group == "swing", "early release " + end);
            if (interrupt)
            {
                charging = true;
                net.HandleLine("ATK|1|Sword|0|1|INT",1,out _);
            }
            string? shot = end.StartsWith("hurt ") ? "hurt" : end.StartsWith("roll ") || interrupt ? "roll" : null;
            if (shot != null || end == "filtered")
            {
                net.HandleLine("ANIM|1|" + (shot ?? "shieldHold") + (interrupt ? "|2|1" : "||"),1,out _);
                mod.ReceiveGhostCoords();
                if (shot != null)
                {
                    Check(group == shot && cache[0] == shot,"one-shot played " + end);
                    Check(manager.PendingLoop.Name == null,"one-shot cancels loop " + end);
                }
                else Check(manager.PendingLoop.Name == "run","filtered name keeps loop");
            }
            if (interrupt)
            {
                if (end == "expired interrupt") now = Ms(1100);
                mod.ReceiveGhostAttacks();
            }
            if (end is "TCP dialog" or "TCP late expiry")
            {
                // DialogPresence advances positions while the local weapon tick is parked.
                for (int ms = 25; ms <= 1500; ms += 25)
                {
                    now = Ms(ms);
                    if (end == "TCP late expiry" && ms == 1450) net.HandleLine("ANIM|1|walk||",1,out _);
                    mod.ReceiveGhostCoords();
                }
                Check(manager.IsAttackActive && group == "swing" && manager.PendingLoop.Name ==
                    (end == "TCP dialog" ? "run" : "walk"),"latest loop during dialog " + end);
            }
            if (end is "TCP active expiry" or "TCP late expiry")
            {
                Frame();
                Check(manager.PendingLoop.Name == (end == "TCP active expiry" ? "run" : "walk"),"resume " + end);
                for (int i = 0; i < 22; i++) { now += Ms(50)-Ms(0); Frame(); }
                Check(manager.PendingLoop.Name == null,"expire after active ticks " + end);
            }
            if (end is "TCP cinematic" or "TCP head only")
            {
                bool body = end == "TCP cinematic";
                net.HandleLine(body ? "ANIM|1|walk||" : "HEADANIM|1|custom",1,out _);
                Check(Take().Name == (body ? "walk" : null),"presenter consumed snapshot " + end);
                Check(manager.PendingLoop.Name == (body ? null : "run"),"only newer body retires loop " + end);
                if (body) group = "walk";
                now = Ms(1500);
            }
            if (end.StartsWith("TCP dive "))
            {
                net.HandleLine("ATK|1|__DIVE_ATTACK__|-1|1|" + (end == "TCP dive land" ? "INT" : "ATK"),1,out _);
                mod.ReceiveGhostAttacks();
                Check(group == "jumpDown","dive played " + end);
                if (end == "TCP dive resume")
                {
                    now = Ms(50);
                    net.HandleLine("ANIM|1|walk|4|1",1,out _);
                    mod.ReceiveGhostCoords();
                    edge = ("walk",4,true);
                    Check(manager.PendingLoop == edge,"newer movement after dive");
                    now = Ms(1550);
                }
            }
            if (end is "expired" or "fresh replacement")
            {
                now = Ms(1100);
                group = "jumpDown";
                if (end == "fresh replacement")
                {
                    Receive("walk",4,true);
                    edge = ("walk",4,true);
                }
            }
            before = plays;
            switch (end)
            {
                case "shield": case "interrupt": manager.queueInterrupt(0); break;
                case "roll interrupt": case "hurt interrupt": case "expired interrupt": break;
                case "TCP dive start": case "TCP dive land": case "TCP cinematic":
                case "INV": case "hurt INV": case "roll INV": case "expired": equipped = Blank<InventItem>(); break;
                case "visual": visual = true; break;
                case "quarantine": fault = true; break;
                default: ready = true; break;
            }
            Frame();
            Check(!manager.IsAttackActive && quarantine.Contains("Sword") == fault, "attack end " + end);
            if (interrupt) Check(!charging,"charging weapon interrupted " + end);
            if (end is "TCP active expiry" or "TCP late expiry" or "expired interrupt")
                Check(group == "idle" && cache[0] == null,"no expired pose " + end);
            else if (shot != null)
            {
                Check(group == shot && cache[0] == shot,"keep newer one-shot " + end);
                if (interrupt) Check(queues[0] == 2 && flags[0] == true,"keep reaction tuple " + end);
                if (end.EndsWith(" INV")) Check(plays == before,"no restart on " + end);
            }
            else if (end is "TCP dive start" or "TCP dive land" or "TCP cinematic")
                Check(group == (end == "TCP cinematic" ? "walk" : "jumpDown") &&
                    manager.PendingLoop.Name == null && cache[0] != "run","external pose wins " + end);
            else if (end == "expired")
                Check(group == "jumpDown" && cache[0] != "run" && manager.PendingLoop.Name == null,"expire parked loop");
            else Check(group == edge.Name && (cache[0],queues[0],flags[0]) == edge, "apply newest loop " + end);
            before = plays;
            Frame();
            Check(plays == before, "latch released exactly once " + end);
            if (end == "ready")
            {
                AccessTools.Method(typeof(KingWeaponsManager),"RestoreRemoteIdlePose").Invoke(manager,null);
                Check(group == "idle" && cache[0] == "run", "out-of-band idle restore");
                Receive("run");
                Check(group == "run" && !Should(0,"run"), "repair mismatched sprite");
            }
        }
    }

    // Restoring the display is native. Model its result, the pose from before the scene, and
    // run the real retirement, the network feed and the ordinary presenter.
    static void EndLease(string kind, string restored)
    {
        group = restored;
        var part = typeof(CoopSyncFixes);
        var type = part.GetNestedType("CineVisualLease",AccessTools.all)!;
        var lease = RuntimeHelpers.GetUninitializedObject(type);
        AccessTools.Field(type,"Net").SetValue(lease,net);
        AccessTools.Field(type,"RemoteId").SetValue(lease,1);
        AccessTools.Field(type,"Kind").SetValue(lease,kind);
        AccessTools.Method(part,"CineVisualRetire").Invoke(null,[lease,"scene over"]);
    }

    static void SceneReturn()
    {
        var cache = (string?[])AccessTools.Field(Entry,"clientLastBodyAnims").GetValue(null)!;
        void Feed(string name) => net.HandleLine("ANIM|1|" + name + "||",1,out _);
        void Start(bool steam, string before)
        {
            Presenter(steam);
            cache[0] = null;
            group = "idle";
            Feed(before);
            mod.ReceiveGhostCoords();
            Check(group == before,"pose before scene " + before);
            now = Ms(16);
        }
        // The presenter plays and acknowledges the edge on its own manager.
        void Scene(string name)
        {
            Feed(name);
            Check(TakeFrame().Anim == name,"scene plays " + name);
            group = name;
        }
        int Settle()
        {
            int before = plays;
            for (int i=0; i<4; i++) { mod.ReceiveGhostCoords(); now += Ms(16)-Ms(0); }
            return plays-before;
        }
        foreach (bool steam in new[]{false,true})
        foreach (var (before,inside) in new[]{("run","idle"),("idle","run"),("idle","crouch"),("climb","idle")})
        {
            string row = $"steam={steam} {before}->{inside}";
            Start(steam,before);
            Scene(inside);
            now = Ms(5000);
            Check(!TakeFrame().HasAnim,"scene consumed the loop " + row);
            EndLease("body",before);
            int first = plays;
            mod.ReceiveGhostCoords();
            Check(group == inside && plays == first+1,$"first ordinary frame shows the newest loop {row} group={group}");
            Check(Settle() == 0 && group == inside,"newest loop is not restarted " + row);
        }
        Start(false,"run");
        now = Ms(5000);
        EndLease("body","run");
        Check(Settle() == 0 && group == "run","quiet scene does not restart the loop");
        Start(false,"run");
        Scene("idle");
        EndLease("head","run");
        Check(Settle() == 0,"head lease leaves the body alone");
        // A newer edge or loop is already on its way. The older loop must not flash before or after it.
        foreach (string newer in new[]{"walk","roll"})
        {
            Start(false,"run");
            Scene("idle");
            Feed(newer);
            EndLease("body","run");
            Check(Settle() == 1 && group == newer,$"waiting {newer} wins over the retired loop group={group}");
        }
        Start(true,"run");
        Scene("idle");
        Feed("idle"); // a Steam refresh of the same loop, still in the queue
        EndLease("body","run");
        Check(Settle() == 1 && group == "idle","waiting refresh and retired loop play once");
        Start(false,"run");
        Scene("idle");
        var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
        AccessTools.Method(state.GetType(),"RetireWorld").Invoke(state,null);
        Set(state,"HasDisplayPosition",true);
        EndLease("body","run");
        Check(Settle() == 0,"no loop from a world that was left");
        Start(false,"run");
        Scene("idle");
        ((System.Collections.IDictionary)AccessTools.Field(typeof(NetNode),"_remotes").GetValue(net)!).Clear();
        EndLease("body","run"); // the peer left during the scene
        PositionRemote(1);
        Check(Settle() == 0,"new peer in the seat gets no old loop");
        // The scene showed this loop until now. A swing sends no pose of its own, and the
        // pose from before the scene is not the partner's current one either.
        Start(false,"run");
        Scene("idle");
        net.HandleLine("ATK|1|Sword|0|1|ATK",1,out _);
        EndLease("body","run");
        Check(Settle() == 1 && group == "idle","scene that ends during a swing keeps the loop it showed");
    }

    // Two positions with uneven delays. Animation edges now wait for the cursor.
    static void Jitter()
    {
        var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!;
        var history = (TwinCells.Presence.PositionHistory)AccessTools.Field(state.GetType(),"History").GetValue(state)!;
        history.Add(Ms(0),0,0,0,1,1);
        history.Add(Ms(72),12,0,32,2,1);
        now = Ms(72);
        mod.ReceiveGhostCoords();
    }

    static bool NewShell(ref GhostKing __result) { __result = Blank<GhostKing>(); group = "idle"; return false; }
    static bool Log(ref Serilog.ILogger __result) { __result = Serilog.Log.Logger; return false; }
    static void ShellRebuild()
    {
        Patch(typeof(GhostHero),"CreateGhostKing",nameof(NewShell));
        Patch(Entry,"RecreateClientHead",nameof(Skip));
        Patch(typeof(ModCore.Module),"get_Logger",nameof(Log));
        foreach (string loop in new[]{"run","crouch","ladder","idle"})
        {
            Presenter(false);
            Set(mod,"_remoteDiveInfoPayloadById",new Dictionary<int,string>());
            ((string?[])AccessTools.Field(Entry,"clientLastBodyAnims").GetValue(null)!)[0] = null;
            group = "";
            net.HandleLine("ANIM|1|" + loop + "||",1,out _);
            mod.ReceiveGhostCoords();
            ModEntry.clients[0] = null!; // the native part of the disposal
            mod.DisposeClientSlot(0,false);
            now = Ms(4000);
            int before = plays;
            mod.ReceiveGhostCoords();
            int first = plays-before;
            for (int i=0; i<3; i++) mod.ReceiveGhostCoords();
            Check(ModEntry.clients[0] != null && group == loop && first == (loop == "idle" ? 0 : 1) && plays-before == first,
                $"rebuilt shell resumes {loop} once group={group} plays={first}");
        }

        // The partner has left this loop for a longer pose or a charged weapon. A new shell must not run on the spot.
        foreach (string newer in new[]{"pose","pose after a loop","ATK","ATK first","ATK and INT","INT","loop after ATK, then INT"})
        {
            Presenter(false);
            Jitter();
            Set(mod,"_remoteDiveInfoPayloadById",new Dictionary<int,string>());
            ((string?[])AccessTools.Field(Entry,"clientLastBodyAnims").GetValue(null)!)[0] = null;
            group = "";
            void Feed(int ms, string line) { now = Ms(ms); net.HandleLine(line,1,out _); }
            void Draw(int ms) { now = Ms(ms); mod.ReceiveGhostCoords(); }
            Feed(100,newer == "pose after a loop" ? "ANIM|1|walk||" : "ANIM|1|run||");
            if (newer == "pose after a loop") Feed(101,"ANIM|1|run||");
            Draw(100);
            if (newer.StartsWith("pose")) Feed(160,"ANIM|1|hurt||");
            else if (newer == "ATK first") Feed(100,"ATK|1|Bow|0|1|ATK");
            Draw(160);
            Draw(252);
            Check(group == "run","loop is shown first, " + newer);
            if (newer is "ATK" or "ATK and INT" or "loop after ATK, then INT") Feed(260,"ATK|1|Bow|0|1|ATK");
            if (newer == "loop after ATK, then INT") { Feed(261,"ANIM|1|run||"); Draw(420); }
            if (newer.EndsWith("INT")) Feed(421,"ATK|1|Bow|0|1|INT");
            Draw(newer.EndsWith("INT") ? 430 : 312);
            Check(group == (newer.StartsWith("pose") ? "hurt" : "run"),"shown before the shell goes, " + newer);
            ModEntry.clients[0] = null!;
            mod.DisposeClientSlot(0,false);
            for (int ms=440; ms<=640; ms+=100) Draw(ms);
            // An interrupt does not replace a loop. Only a pose or a press that came after it does.
            string want = newer is "INT" or "loop after ATK, then INT" ? "run" : "idle";
            Check(ModEntry.clients[0] != null && group == want,$"new shell shows {want} after {newer} group={group}");
            Feed(700,"ANIM|1|run||");
            Draw(700);
            Draw(900);
            Check(group == "run","next loop plays on the new shell, " + newer);
        }
    }

    // A chest, scroll or dialog parks the hero tick. ATK rows wait, presence goes on.
    static void ParkedAttacks()
    {
        Queue<(int,bool)> ring = null!;
        KingWeaponsManager manager = null!;
        void Start()
        {
            Presenter(false);
            Set(mod,"_remoteDiveInfoPayloadById",new Dictionary<int,string>());
            manager = Equip(false,out _);
            ring = (Queue<(int,bool)>)AccessTools.Field(typeof(KingWeaponsManager),"queuedActions").GetValue(manager)!;
            ((string?[])AccessTools.Field(Entry,"clientLastBodyAnims").GetValue(null)!)[0] = null;
            Set(AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1])!,"HasPosition",true);
            group = "idle";
            Weapons.Clear();
            Frame();
        }
        void Wire(params string[] rows) { foreach (var row in rows) net.HandleLine("ATK|1|" + row,1,out _); }
        void Resume(int ms)
        {
            for (int t=(int)((now-Ms(0))*1000/Stopwatch.Frequency); t<ms; t+=250) { now = Ms(t); mod.ReceiveGhostCoords(); }
            now = Ms(ms);
            mod.ReceiveGhostWeapons();
            mod.ReceiveGhostAttacks();
        }
        object? Bound() => AccessTools.Field(AccessTools.Inner(typeof(NetNode),"RemotePlayerState"),"AttackDir")
            .GetValue(AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[1]));

        Start();
        Wire("Sword|0|1|ATK","Shield|1|2|ATK","Shield|1|2|INT","Bow|0|3|ATK");
        net.HandleLine("ANIM|1|run||",1,out _);
        Resume(5000);
        int before = plays;
        int queued = ring.Count;
        for (int i=0; i<4; i++) Frame();
        Check(queued == 0 && !manager.IsAttackActive && group == "run" && plays == before && Bound() == null,
            $"5 s dialog replays no old swing queued={queued} group={group}");
        Check(Weapons.SequenceEqual(["Sword/0","Shield/1","Shield/1","Bow/0"]),"every parked row still converges the weapon");

        foreach (int age in new[]{250,301})
        {
            Start();
            Wire("Sword|0|1|ATK");
            Resume(age);
            Frame();
            Check(manager.IsAttackActive == (age <= 300) && Weapons.Count == 1,"arrival limit " + age);
        }
        Start();
        Wire("Sword|0|1|ATK","Sword|0|1|ATK");
        now = Ms(4900);
        Wire("Sword|0|1|ATK");
        Resume(5000);
        Check(ring.Count == 1,"only the fresh press is queued");
        Frame();
        Check(manager.IsAttackActive && group == "swing" && Bound() != null,"fresh press after old ones plays");

        // The swing that the scene froze is over as soon as its INT arrived, however old that is.
        Start();
        Wire("Sword|0|1|ATK");
        mod.ReceiveGhostAttacks();
        Frame();
        charging = true;
        bool frozen = manager.IsAttackActive && group == "swing";
        now = Ms(100);
        Wire("Sword|0|1|INT","Sword|0|1|ATK","Sword|0|1|INT");
        net.HandleLine("ANIM|1|run||",1,out _);
        Resume(5000);
        queued = ring.Count;
        Frame();
        Check(frozen && queued == 1 && !charging && !manager.IsAttackActive && group == "run",
            $"old INT ends the frozen swing once queued={queued} group={group}");
        before = plays;
        for (int i=0; i<4; i++) Frame();
        Check(plays == before && group == "run" && !manager.IsAttackActive,"no second idle after the old INT");

        // Sword and shield. Only a row that says the running action is over may use the one interrupt.
        void Freeze()
        {
            Start();
            Wire("Sword|0|1|ATK");
            mod.ReceiveGhostAttacks();
            Frame();
            charging = true;
            now = Ms(100);
        }
        foreach (var (rows,ends) in new (string[] Rows,bool Ends)[]
        {
            (["Shield|1|2|ATK","Shield|1|2|INT","Sword|0|1|ATK","Sword|0|1|INT"],true), // the swing itself ended without INT
            (["Shield|1|2|INT","Sword|0|1|INT"],true), // the shield went down just before this swing
            (["Shield|1|2|ATK"],true),
            (["Shield|1|2|INT"],false),
            (["Sword|0|1|ATK"],false),
        })
        {
            Freeze();
            Wire(rows);
            net.HandleLine("ANIM|1|run||",1,out _);
            Resume(5000);
            queued = ring.Count;
            for (int i=0; i<3; i++) Frame();
            Check(queued == (ends ? 1 : 0) && manager.IsAttackActive != ends && group == (ends ? "run" : "swing"),
                $"frozen swing, {string.Join(", ",rows)}: ends={ends} queued={queued} group={group}");
        }

        // The partner went on fighting while the window was open: old rows, then fresh ones, then a loop that
        // TCP sends once. The fresh action plays and the loop is back after it, whatever ended the frozen swing.
        foreach (var (old,fresh,switches) in new (string[] Old,string[] Fresh,bool Switches)[]
        {
            (["Shield|1|2|ATK"],["Shield|1|2|ATK","Shield|1|2|INT"],true),
            (["Bow|1|3|ATK"],["Bow|1|3|ATK"],true),
            (["Shield|1|2|ATK"],["Shield|1|2|INT"],false),
            (["Sword|0|1|INT"],["Sword|0|1|ATK"],false),
            (["Sword|0|1|INT"],["Sword|0|1|ATK","Sword|0|1|INT"],false),
            (["Sword|0|1|INT","Sword|0|1|ATK"],["Sword|0|1|INT"],false),
            (["Sword|0|1|INT","Sword|0|1|ATK"],["Sword|0|1|INT","Bow|1|3|ATK"],false),
        })
        {
            Freeze();
            Wire(old);
            now = Ms(4900);
            Wire(fresh);
            net.HandleLine("ANIM|1|run||",1,out _);
            Resume(5000);
            ready = true;
            bool sameTick = false, swing = false;
            var seen = new List<string>();
            for (int i=0; i<8; i++)
            {
                Frame();
                if (i == 0) sameTick = manager.IsAttackActive && !charging;
                swing |= !charging && manager.IsAttackActive;
                seen.Add(group);
                now += Ms(16)-Ms(0);
                mod.ReceiveGhostCoords();
                ready = true;
            }
            string what = string.Join(", ",old) + " / " + string.Join(", ",fresh);
            Check(!manager.IsAttackActive && group == "run" && ring.Count == 0,
                $"loop after a parked fight, {what}: group={group} seen={string.Join(">",seen)}");
            Check(swing == fresh.Any(row => row.EndsWith("ATK")),$"fresh action plays, {what}: seen={string.Join(">",seen)}");
            if (switches) Check(sameTick,$"fresh press of the other slot ends the frozen swing in its own tick, {what}: seen={string.Join(">",seen)}");
        }

        // A newer pose of the partner replaces the loop that waits for a queued press.
        Freeze();
        Wire("Sword|0|1|INT");
        now = Ms(4900);
        Wire("Sword|0|1|ATK");
        net.HandleLine("ANIM|1|run||",1,out _);
        Resume(5000);
        Frame();
        Check(manager.PendingLoop.Name == "run" && group == "run" && manager.HasQueuedPress,$"interrupt shows and keeps the loop group={group}");
        now += Ms(16)-Ms(0);
        net.HandleLine("ANIM|1|walk||",1,out _);
        mod.ReceiveGhostCoords();
        ready = true;
        Frame();
        now += Ms(16)-Ms(0);
        mod.ReceiveGhostCoords();
        bool second = manager.IsAttackActive && group == "swing";
        ready = true;
        Frame();
        now += Ms(16)-Ms(0);
        mod.ReceiveGhostCoords();
        Check(second && group == "walk" && manager.PendingLoop.Name == null,$"newest loop after the second swing second={second} group={group}");

        // The newest INV is applied before the parked attacks. An older press must not bring its weapon back.
        void Inventory(string row) => net.HandleLine("INV|1|" + row,1,out _);
        Start();
        Wire("Sword|0|1|ATK","Bow|1|3|ATK");
        Inventory("Axe|0|7");
        Resume(5000);
        Check(Weapons.SequenceEqual(["Axe/0","Bow/1"]) && ring.Count == 0,"INV after an old press keeps its weapon " + string.Join(",",Weapons));
        Start();
        Wire("Sword|0|1|ATK","Bow|1|3|ATK");
        Inventory("Axe|-1|7");
        Resume(5000);
        Check(Weapons.SequenceEqual(["Axe/-1"]),"INV without a slot is newer than both");
        Start();
        Inventory("Axe|0|7");
        Wire("Sword|0|1|ATK");
        Resume(5000);
        Check(Weapons.SequenceEqual(["Axe/0","Sword/0"]),"old press after an INV still names the weapon");
        Start();
        Wire("Sword|0|1|ATK");
        Inventory("Axe|0|7");
        Resume(100);
        Check(Weapons.SequenceEqual(["Axe/0","Sword/0"]) && ring.Count == 1,"fresh press still plays with its own weapon");
        Freeze();
        Wire("Shield|1|2|ATK");
        Inventory("Bow|1|3");
        Resume(5000);
        Check(Weapons.SequenceEqual(["Sword/0","Bow/1"]) && ring.Count == 1,"outdated weapon row still ends the frozen swing");

        foreach (bool late in new[]{true,false})
        {
            Start();
            net.HandleLine("ANIM|1|run||",1,out _);
            Wire("__DIVE_INFO__:x|-1|0|ATK","__DIVE_ATTACK__|-1|1|ATK","__DIVE_ATTACK__|-1|1|INT");
            Resume(late ? 5000 : 32);
            mod.ReceiveGhostCoords();
            var info = (Dictionary<int,string>)AccessTools.Field(Entry,"_remoteDiveInfoPayloadById").GetValue(mod)!;
            Check(group == (late ? "run" : "jumpDown") && info.GetValueOrDefault(1) == "x",$"dive late={late} group={group}");
        }
    }

    // ---- one PC strikes, the other shows it ----
    sealed record Blow(string Name, int Charge, int Cooldown, int Pose);
    static Blow? blow;
    static bool begun;
    static long pressedAt, poseEnd;
    static int poseId;
    static bool PlayingPose(ref nint __result) { __result = blow != null && group == blow.Name && now < poseEnd ? poseId : 0; return false; }

    // Both seats run their real code: the animation hook and the sender on one, the readers, the weapon manager and the
    // presenter on the other. The two heroes follow the pinned game. A pose ends by itself (AnimManager.hx:644), or when
    // the hero walks (Hero.hx:5122) or jumps out of it. The numbers are the ones of the in-game check of 23.12.
    static void SwingLength()
    {
        if (AccessTools.Method(typeof(KingWeaponSupport),"PlayingOnce") is { } playing)
            Hooks.Patch(playing,new HarmonyMethod(typeof(AnimRepairChecks),nameof(PlayingPose)));
        Patch(typeof(Hero),"get_heroHead",nameof(Skip));
        var blows = new[]{ new Blow("atkBackStabberA",30,98,277), new Blow("atkSaberA",30,245,493), new Blow("atkBroadSwordA",120,266,502),
            new Blow("atkBroadSwordB",60,402,650), new Blow("atkBroadSwordC",80,498,936), new Blow("atkSpear2A",60,377,756) };
        // -1 lets the pose end. Otherwise the hero walks or jumps out of it after so many milliseconds.
        foreach (bool hostStrikes in new[]{true,false})
        foreach (bool steam in new[]{false,true})
        foreach (int delay in new[]{0,40})
        foreach (var (before,cut,loop) in new[]{("idle",-1,"idle"),("run",-1,"idle"),("run",-1,"run"),("run",200,"run"),("idle",60,"jumpUp"),("jumpDown",-1,"idle")})
        foreach (var strike in blows)
        {
            int own = cut < 0 ? strike.Pose : cut;
            var (length,idles,last) = Swing(strike,hostStrikes,steam,delay,before,own,loop);
            // The avatar leaves the pose with the partner. It may lag by two frames, and by the weapon when he jumps out early.
            int most = Math.Max(own,cut < 0 ? 0 : strike.Cooldown) + 32;
            Check(length >= own-16 && length <= most && idles == (loop == "idle" ? 1 : 0) && last == loop,
                $"swing length host={hostStrikes} steam={steam} delay={delay} {before} {strike.Name} cut={cut} own={own} shown={length} then={last} idles={idles}");
        }
        // On a rough link the presenter holds the poses back behind the positions, but not the strike. The pose from
        // before the swing can then come after the weapon is ready. It must not end the swing.
        foreach (bool hostStrikes in new[]{true,false})
        foreach (var loop in new[]{"idle","run"})
        foreach (var strike in blows)
        {
            var (length,_,last) = Swing(strike,hostStrikes,true,0,"run",strike.Pose,loop,rough:true);
            Check(length >= strike.Pose-16 && length <= strike.Pose+182 && last == loop,
                $"swing length on a rough link host={hostStrikes} {strike.Name} own={strike.Pose} shown={length} then={last}");
        }
        // On Steam the striker repeats the idle that he shows while the strike charges. ANIM and ATK travel apart, so the
        // last copy can arrive after the pose has begun. It says nothing about the swing.
        foreach (bool hostStrikes in new[]{true,false})
        foreach (int late in new[]{10,20,30,60})
        foreach (var loop in new[]{"idle","run"})
        foreach (var strike in blows)
        {
            var (length,idles,last) = Swing(strike,hostStrikes,true,0,"run",strike.Pose,loop,late:late);
            Check(length >= strike.Pose-16 && length <= strike.Pose+32+late && last == loop && (loop == "idle" ? idles == 1 : idles <= 1),
                $"swing length with late idle copies host={hostStrikes} late={late} {strike.Name} own={strike.Pose} shown={length} then={last} idles={idles}");
        }
        // The next strike begins as soon as the weapon is ready. The first pose stays until the second one replaces it.
        foreach (bool hostStrikes in new[]{true,false})
        foreach (var strike in blows)
        {
            var (length,idles,last) = Swing(strike,hostStrikes,false,0,"idle",strike.Pose,"idle",presses:3);
            int own = 2*(strike.Charge+strike.Cooldown+16) + strike.Pose;
            Check(Math.Abs(length-own) <= 48 && idles == 1 && last == "idle",
                $"chain without a flash of idle host={hostStrikes} {strike.Name} own={own} shown={length} idles={idles}");
        }
        blow = null;
    }

    static (int Length,int Idles,string Last) Swing(Blow strike, bool hostStrikes, bool steam, int delay, string before, int own, string loop,
        int presses = 1, bool rough = false, int late = 0)
    {
        Setup(steam,hostStrikes ? NetRole.Host : NetRole.Client);
        var (ownMod,ownNet) = (mod,net);
        int ownId = ownNet.id;
        Setup(steam,hostStrikes ? NetRole.Client : NetRole.Host);
        PositionRemote(ownId);
        ModEntry._ghost = Blank<GhostHero>();
        ModEntry.clients[0] = Blank<GhostKing>();
        foreach (var name in new[]{"_remoteDowned","_pendingClientDisposeTicks","_remoteDiveInfoPayloadById"})
            Set(mod,name,Activator.CreateInstance(AccessTools.Field(Entry,name).FieldType)!);
        ((string?[])AccessTools.Field(Entry,"clientLastBodyAnims").GetValue(null)!)[0] = null;
        Equip(false,out _);
        var state = AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(net,[ownId])!;
        Set(state,"HasPosition",true);
        var history = (TwinCells.Presence.PositionHistory)AccessTools.Field(state.GetType(),"History").GetValue(state)!;
        int sample = 0;
        var (mirrorMod,mirrorNet) = (mod,net);
        void Focus(bool striker)
        {
            (mod,net) = striker ? (ownMod,ownNet) : (mirrorMod,mirrorNet);
            ModEntry._net = net;
            AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, net);
        }
        blow = strike;
        begun = true; // an idle weapon, ready for its first strike
        pressedAt = poseEnd = 0;
        group = before;
        string hero = "";
        Queue<(long Due,string Line)> wire = new(), poses = new(); // Steam sends ANIM apart from the ordered lines
        void Act(Action act)
        {
            Focus(true);
            string shown = group;
            Lines.Clear();
            act();
            group = shown;
            foreach (var line in Lines)
                if (line.StartsWith("ANIM|")) poses.Enqueue((now+Ms(delay+late)-Ms(0),line));
                else wire.Enqueue((now+Ms(delay)-Ms(0),line));
            Lines.Clear();
            Focus(false);
        }
        // AnimManager.play of the own hero, through the shipped hook.
        void Own(string name)
        {
            if (hero == name) return;
            hero = name;
            Act(() => { group = name; mod.Hook_AnimManager_play((m,_,_,_) => m,Animator,Group,null,null); });
        }
        int length = 0, idles = 0, step = 8, pressed = 0;
        string shownBefore = "";
        long pressAt = 0, ownEnd = long.MaxValue;
        bool posed = false;
        Own(before);
        for (int ms = -200; ms < 3000; ms += step)
        {
            now = Ms(1000+ms);
            if (ms >= 0 && pressed < presses && (pressed == 0 || now >= pressAt+Ms(strike.Charge+strike.Cooldown+16)-Ms(0)))
            {
                pressed++;
                pressAt = now;
                posed = false;
                Act(() => { AccessTools.Method(Entry,"ResetHeroAnim").Invoke(mod,null); Lines.Add($"ATK|{net.id}|Sword|0|1|ATK"); });
            }
            // The charge locks the controls, so a running hero stands still first.
            if (pressed > 0 && !posed && now > pressAt && hero == "run") Own("idle");
            if (pressed > 0 && !posed && now >= pressAt+Ms(strike.Charge)-Ms(0)) { Own(strike.Name+pressed); posed = true; ownEnd = now+Ms(own)-Ms(0); }
            if (pressed == presses && posed && now >= ownEnd) Own(loop);
            if (late != 0) Act(() => { group = hero; AccessTools.Method(Entry,"MaybeReaffirmHeroAnim").Invoke(mod,null); });

            if (rough && ms % 128 == 0)
                for (int i = 0; i < 4; i++) history.Add(now,12*++sample,0,32*sample,sample,1);
            foreach (var channel in new[]{wire,poses})
                while (channel.TryPeek(out var next) && next.Due <= now) net.HandleLine(channel.Dequeue().Line,ownId,out _);
            mod.ReceiveGhostAttacks();
            Frame();
            mod.ReceiveGhostCoords();
            if (group == strike.Name && now >= poseEnd) group = "idle"; // the state pose of KingSkin
            if (pressed > 0 && group == strike.Name) length += step;
            if (pressed > 0 && group != shownBefore && group == "idle") idles++;
            shownBefore = group;
        }
        return (length,idles,group);
    }

    public static void Run()
    {
        Patch(typeof(NetNode),"HasAnyConnection",nameof(Yes));
        Patch(typeof(NetNode),"SendLineSafe",nameof(Send));
        Patch(typeof(NetNode),"TickSend",nameof(Skip));
        Patch(Entry,"GetCurrentLevelId",nameof(Skip));
        Patch(typeof(dc.pr.Level),"get_map",nameof(Skip));
        Patch(typeof(dc.Entity),"get_dir",nameof(Skip));
        Patch(typeof(dc.h2d.Object),"get_x",nameof(Skip));
        Patch(typeof(dc.h2d.Object),"get_y",nameof(Skip));
        Patch(typeof(dc.Entity),"get_spr",nameof(GetSprite));
        Patch(typeof(dc.Entity),"get__level",nameof(GetLevel));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"get_HashlinkPointer",nameof(Pointer));
        Patch(typeof(HSprite),"get_groupName",nameof(GetGroup));
        Patch(typeof(HaxeProxy.Runtime.HaxeProxyBase),"ToString",nameof(Text));
        foreach (string line in new[] {"ANIM|2|idle||","HEADANIM|2|idle"})
        {
            Check(!NetNode.IsDroppableTcpRealtimeLine(line), "TCP " + line);
            Check(NetNode.IsRealtimeSteamLine(line) && NetNode.ResolveSteamSendType(line) == EP2PSend.k_EP2PSendUnreliable,
                "Steam " + line);
        }
        foreach (int fps in new[] {30,60,144,240}) { Trace(true,fps); Trace(false,fps); }
        Cadence();
        Heads();
        Boundaries();
        Park();
        Guard();
        if (Errors.Count == 0)
        {
            using var module = Mono.Cecil.ModuleDefinition.ReadModule(Entry.Assembly.Location);
            void Calls(string caller, string callee, int count) =>
                Check(module.GetType(Entry.FullName).Methods.Single(m => m.Name == caller).Body.Instructions.Count(
                    i => i.Operand is Mono.Cecil.MethodReference target && target.Name == callee) == count, caller);
            Calls("SendHeroCoords","MaybeReaffirmHeroAnim",1);
            Calls("NotifyLocalWeaponPrepareFromKingWeaponHooks","ResetHeroAnim",2);
            Calls("ReceiveGhostCoords","ShouldPlayGhostBodyAnim",1);
            Calls("ReceiveGhostAttacks","InvalidateAttackAnim",1);
            Calls("ReceiveGhostCoords","ApplyGhostBodyAnim",1);
            Calls("ReceiveGhostCoords","AckAnimation",1);
            Calls("ReceiveGhostCoords","RetireAnimationOffer",1);
            Calls("ReceiveGhostCoords","AckHeadAnimation",1);
            Calls("UpdateGhostWeapons","ApplyGhostBodyAnim",1);
            var logs = new List<string>();
            PerfCounters.TryFlush(logs.Add,"Host",5 * Stopwatch.Frequency);
            var line = logs.Single(l => l.Contains(" g=ANIM "));
            Console.WriteLine(line);
            Check(line.Contains(" guardSkips=31") && !line.Contains(" resends=0") && !line.Contains(" dedupSkips=0"),"counters");
        }
        using (var module = Mono.Cecil.ModuleDefinition.ReadModule(Entry.Assembly.Location))
        {
            var disposed = module.GetType(Entry.FullName).Methods.Single(m => m.Name == "ReceiveGhostCoords")
                .Body.Instructions.Select(i => i.Operand).OfType<string>().Single(s => s.Contains("disposed=1"));
            Check(!disposed.Contains(" anim="),"disposed slot does not report unobserved body state");
        }
        DeferredAttacks();
        AttackFacing();
        SplitAttack();
        SceneReturn();
        ParkedAttacks();
        ShellRebuild();
        SwingLength();
        Console.WriteLine($"ANIM-REPAIR checks={checks} failed={Errors.Count}");
        if (Errors.Count > 0) throw new Exception(string.Join(", ", Errors.Distinct()));
    }
}
'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM
$fixture = & "$root/build/gates/Compile-InMemory.ps1" -Sources $source -References ($refs + $dll + "$work/GameProxy.dll") -AsPartsFixture
try { $fixture.GetType('AnimRepairChecks',$true)::Run() }
catch { Write-Output $_.Exception.GetBaseException().ToString(); throw }
Write-Output 'ANIM-REPAIR PASS delivery, body/head cadence, boundaries, parked consumer, attack latch and counters'
