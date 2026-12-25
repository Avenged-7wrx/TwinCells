# Replay the complete PDB-matched manager with managed leaves. No game, native constructors or real-time waits.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
. "$PSScriptRoot/fixtures/Test-KingWeaponPose.ps1"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$manager = Get-BuiltPoseSource 'legacy/Ghost/KingWeapon/KingWeaponsManager.cs'
$table = Get-BuiltPoseSource 'src/Platform/SwitchTable.cs'
$nodes = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($table).GetRoot().DescendantNodes()
$partner = $nodes | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax] -and $_.Identifier.Text -ceq 'Partner' }
if (!(Test-KingWeaponPose)) { throw 'KingWeaponPose failed' }
Write-Host 'PASS KingWeaponPose'
if (!$RefDir) { $RefDir = (Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$null = [Reflection.Assembly]::LoadFrom("$RefDir/Mono.Cecil.dll")
$proxy = [Mono.Cecil.ModuleDefinition]::ReadModule("$RefDir/GameProxy.dll")
try {
    foreach ($name in 'prepare','fixedUpdate','postUpdate','isReady') {
        $leaf = $proxy.GetType('dc.tool.Weapon').Methods | Where-Object Name -ceq $name
        if ('calli' -notin $leaf.Body.Instructions.OpCode.Name) { throw "Recheck native timing boundary for Weapon.$name" }
    }
} finally { $proxy.Dispose() }

$fixture = @'
namespace CASE {
using System;
using Stopwatch = CASE.Clock;
using DeadCellsMultiplayerMod.Ghost;
/*manager*/

namespace TwinCells.Platform { static class SwitchTable {
    public const string On = "1", ProbeName = "COOP_PROBE";
    /*partner*/
} }
namespace ModCore.Utilities { static class Text { public static string AsHaxeString(this string s) => s; } }
namespace DeadCellsMultiplayerMod.Tools {
    static class RuntimeHitchWatch {
        public static bool Enabled => false;
        public static long Start() => 0;
        public static double GetElapsedMilliseconds(long start) => 0;
        public const int GhostRuntimeSlowThresholdMs = 5, GhostRuntimeStepSlowThresholdMs = 1;
        public static void LogSlow(object log, string name, double elapsed, string details) {}
    }
}
class ModEntry {
    public static object _net = new();
    public static ModEntry Instance;
    public InventItem inventItem;
    public ModEntry Logger => this;
    public void Warning(params object[] args) {}
    public void Information(params object[] args) {}
    internal static long AttackPoseNow() => Clock.Now;
}
public static class Clock {
    public const long Frequency = TimeSpan.TicksPerSecond;
    public static long Now;
    public static long GetTimestamp() => Now;
    public static TimeSpan GetElapsedTime(long a, long b) => TimeSpan.FromTicks(b-a);
}
namespace dc.pr {
    public class Level {
        public double value;
        public int reads;
        public double ftime { get { reads++; return value; } }
    }
    public class Game {
        public static Game Class = new();
        public Game ME => this;
        public double tmod = 1;
    }
}
namespace dc.hl.types { public class ArrayObj { public int length; public object[] array; } }
namespace dc.en { public class Hero {} }
namespace DeadCellsMultiplayerMod.Ghost.GhostBase {
    public class GhostKing {
        public Inventory inventory = new();
        public dc.pr.Level _level = new();
        public dc.hl.types.ArrayObj affects = new() { array = Array.Empty<object>() };
        public void removeAllAffects(int i) {}
        public GhostKing spr => this;
        public GhostKing _animManager => this;
        public int idlePlays;
        public GhostKing play(string s, object a, object b) { if (s=="idle") idlePlays++; return this; }
        public void loop(object a) {}
    }
}
namespace dc.tool.hero {
    public class HeroWeaponsManager {
        protected Hero hero;
        public HeroWeaponsManager(Hero owner) { hero = owner; }
        public virtual void init() {}
        protected double getWeaponAttackSpeed(Weapon w) => 1;
    }
}
namespace dc.tool {
    public class Inventory {
        public InventItem[] items = { new(0), new(1) };
        public InventItem getEquippedWeaponOn(int slot) => items[slot];
    }
    public class InventItem {
        public int permanentId, posID;
        public InventItemKind.Weapon kind;
        public InventItem(int slot) { permanentId=slot+1; posID=slot; kind=new() { Param0 = slot==0 ? "A" : "B" }; }
    }
    public class InventItemKind {
        public enum Indexes { Weapon, Meta }
        public Indexes Index;
        public class Weapon : InventItemKind { public string Param0; }
    }
    public class Weapon {
        public string id;
        public int fixedCalls, posts, cooldowns, holds;
        public double remaining, elapsed;
        public bool destroyed, charging;
        public Weapon cd => this;
        public void update(double tmod) { cooldowns++; elapsed+=tmod; remaining-=tmod; }
        public bool isReady() => remaining <= 1e-8;
        public bool isCharging() => charging;
        public void prepare(double speed) { Replay.Event("press",this); remaining=Replay.duration; charging=true; }
        public void fixedUpdate() { fixedCalls++; if (Replay.fault) throw new InvalidOperationException(); }
        public void postUpdate() { posts++; }
        public void interrupt() { charging=false; Replay.Event("int",this); }
    }
}
namespace dc.tool.weap {
    public class BaseBow : Weapon {}
    public class BaseShield : Weapon {
        public void tryToCancel(bool ignored) {}
        public void onShieldReleased() { Replay.Event("release",this); }
        public void onShieldHolding(double ratio) { holds++; }
    }
}
static class KingWeaponSupport {
    public static nint PlayingOnce(GhostKing sprite) => Replay.pose;
    public static void FixedStep(Weapon w) => w.fixedUpdate();
    public static void LetShoot(Weapon w) {}
    public static bool RequiresVisualOnlyRemoteReplay(string id) => id=="Flint";
    public static bool RequiresVisualOnlyRemoteReplay(string id, Weapon w, out string reason) {
        reason="powered"; return id=="Powered";
    }
    public static Weapon CreateWeaponCandidate(Hero h, InventItem item) {
        Replay.Advance(Replay.buildMs);
        string id=item.kind.Param0;
        Weapon w=id=="S" ? new BaseShield() : id=="Bow" ? new BaseBow() : new Weapon();
        w.id=id; w.remaining=Replay.wait;
        Replay.current=w; Replay.Event("create",w);
        return w;
    }
    public static void SyncSource(Weapon w) {}
    public static void ActivateRemoteWeapon(Weapon w, GhostKing k) { Replay.Event("bind",w); }
    public static void RetireRemoteWeapon(Weapon w) { Replay.Event("retire",w); }
    public static void Unbind(Weapon w) { Replay.Event("unbind",w); }
}
public static class Replay {
    static readonly List<string> events=new();
    static KingWeaponsManager manager;
    static GhostKing king;
    static int checks, failures;
    public static Weapon current;
    public static int buildMs;
    public static double duration, wait;
    public static bool fault, recording;
    public static nint pose; // the one-shot on the sprite, 0 without one
    public static void Event(string action, Weapon w) { if (recording) events.Add(action+w.id); }
    static void Check(bool ok,string name) {
        checks++;
        if (!ok) { failures++; Console.WriteLine($"FAIL {name} [{string.Join(",",events)}]"); }
        else Console.WriteLine($"PASS {name}");
    }
    static void Start(string id="A") {
        events.Clear(); current=null; duration=6; wait=0; buildMs=0; fault=false; recording=true; pose=0;
        Clock.Now=Clock.Frequency; dc.pr.Game.Class.tmod=1;
        king=new(); king.inventory.items[0].kind.Param0=id;
        manager=new(new Hero(),king); manager.init();
    }
    static void Press(int slot=0) => manager.queueAttack(slot);
    static void Interrupt(int slot=0) => manager.queueInterrupt(slot);
    // The age an action already had when the network queue was drained.
    static readonly System.Reflection.MethodInfo aged=typeof(KingWeaponsManager).GetMethod("queueAttack",new[]{typeof(int),typeof(long)});
    static void Late(int ms,int slot=0) {
        if (aged==null) Press(slot);
        else aged.Invoke(manager,new object[]{slot,TimeSpan.FromMilliseconds(ms).Ticks});
    }
    static void Tick(int count=1) { for(int i=0;i<count;i++) manager.update(); }
    public static void Advance(int ms) { Clock.Now+=TimeSpan.FromMilliseconds(ms).Ticks; }
    static bool Trace(string expected) => string.Join(",",events)==expected;
    static int Count(string entry) => events.FindAll(e=>e==entry).Count;

    // The detached proxy jumps into HashLink. A six-unit cooldown is only a scale check.
    // Time prepare -> first ready after prepare, sampling the actual manager at both frame rates.
    static void Swing(string id,int fps) {
        Start(id);
        dc.pr.Game.Class.tmod=60.0/fps;
        Press(); Tick();
        var w=current;
        int n=0;
        while(!w.isReady() && n<fps) {
            n++;
            Clock.Now=Clock.Frequency+(long)(n*(double)Clock.Frequency/fps);
            king._level.value=n*60.0/fps;
            Tick();
        }
        Console.WriteLine($"SWING model={id} fps={fps} tmod={dc.pr.Game.Class.tmod:R} frames={n} ms={1000.0*n/fps:F3} native=unavailable");
        Check(Count("press"+id)==1 && n==(int)Math.Ceiling(fps*.1) && w.cooldowns==n+1 &&
              Math.Abs(w.elapsed-(n+1)*60.0/fps)<1e-7 && w.posts==n+1 &&
              w.fixedCalls==(id=="Bow"?0:n+1) && king._level.reads==0, $"off {id} {fps} per-frame cooldown and steps");
    }
    static void Order() {
        Start(); Tick(); Interrupt(); Tick();
        Check(current==null,"no runtime on equip or empty interrupt");
        Start(); Press(); Press(1); Press(); Tick(3);
        Check(Trace("createA,bindA,pressA,intA,retireA,createB,bindB,pressB,intB,retireB,createA,bindA,pressA"),
              "cross-slot interrupt before retire and bind");
        Start(); duration=1; Press(); Tick(); current.charging=false; Tick();
        bool finished=!manager.IsAttackActive && current.isReady() && king.idlePlays==1;
        Press(1); Tick();
        Check(finished && king.idlePlays==1 && Trace("createA,bindA,pressA,retireA,createB,bindB,pressB"),
              $"finished swing swaps without interrupt or extra idle (idle plays={king.idlePlays})");
        Start(); Press(); Press(1); Interrupt(0); Tick(3);
        Check(manager.IsAttackActive && Trace("createA,bindA,pressA,intA,retireA,createB,bindB,pressB"),
            "late interrupt for retired slot leaves new weapon active");
        Start("Bow"); Press(); Tick(); var bow=current; bow.charging=false; Press(1); Tick();
        Check(bow.fixedCalls==0 && Count("intBow")==1,"recovering bow switch does not retrigger fixed logic");
        Start(); Press(); Tick(); Interrupt(); Press(); Tick(8);
        Check(Trace("createA,bindA,pressA,intA,pressA"),"interrupt survives readiness wait and precedes next press");
        Start(); Press(); Interrupt(); Press(); Tick(8);
        Check(Trace("createA,bindA,pressA,intA,pressA"),"same drain press INT press");
        Start(); duration=1;
        for(int i=0;i<11;i++) Press();
        Tick(12);
        Check(Count("pressA")==8,"eight retained melee presses after wrap");
        Start(); Press(1); for(int i=0;i<8;i++) Press();
        duration=1; Tick(10);
        Check(Count("pressA")==8 && Count("createB")==0,"oldest evicted only");
        Start(); Press(1); Advance(301); Press(); Tick(2);
        Check(Trace("createA,bindA,pressA"),"expired head skipped before slot selection");
        Start(); Press(); Advance(300); Tick();
        Check(Count("pressA")==1,"exactly 300 ms retained");
        Start(); Late(250); Advance(50); Tick();
        Check(Count("pressA")==1,"action drained 250 ms late keeps its last 50 ms");
        Start(); Late(250); Advance(51); Tick();
        Check(events.Count==0,"action drained 250 ms late expires 300 ms after its arrival");
        Start(); Late(290); Press(1); Advance(20); Tick(2);
        Check(Trace("createB,bindB,pressB"),"expired late head does not hold up the next press");
        // 220 ms after the raise only the folded pulse holds the shield. Its first arrival is 330 ms old by then.
        Start("S"); Press(); Tick(); Advance(150); Late(250); Late(200); Advance(80); Tick();
        bool held=manager.IsShieldActive; Advance(150); Tick();
        Check(aged!=null && held && manager.IsShieldActive && Count("pressS")==1,"folded shield pulse keeps the newest arrival");
        Start("S"); Press(); Tick(); Advance(150); Late(250); Advance(80); Tick();
        Check(!manager.IsShieldActive && Count("releaseS")==1,"shield pulse older than 300 ms does not hold");
        Start(); buildMs=301; Press(); Tick();
        Check(Trace("createA,bindA") && !manager.IsAttackActive,"press expires during cold weapon build");
        Start(); wait=3; Press(); Tick(); Advance(301); Tick(3);
        Check(Count("pressA")==0,"expires during readiness wait");
        Start(); wait=3; Press(); Press(1); Tick(2);
        Check(Trace("createA,bindA"),"no overtaking a not-ready head");
        Tick(4);
        Check(Count("pressA")==1 && Count("pressB")==1,"both slots survive readiness wait");
        Start(); Press(1); Tick(); Interrupt(-1); Tick();
        Check(Trace("createB,bindB,pressB,intB"),"implicit slot addresses current weapon");
        Start("S"); Press(); Press(); Press(); Interrupt(); Press(); Press(); Tick(9);
        Check(Trace("createS,bindS,pressS,releaseS,intS,pressS") && manager.IsShieldActive,
            "only adjacent shield pulses fold, explicit release allows fresh press inside 250 ms");
        Start("S"); Press(); Tick(); Interrupt(); for(int i=0;i<12;i++) Press(); Tick(8);
        Check(Count("releaseS")==1 && Count("pressS")==2,"hold burst cannot evict explicit release on known shield");
        Start("S"); Press(); Tick(); king.inventory.items[0]=new(0); Press(); Press(); Tick(8);
        Check(Count("pressA")==2,"replacement melee presses never fold against cached shield");
        Start("S"); Press(); Press(); Press(); Press(1); Tick(2);
        Check(Trace("createS,bindS,pressS,releaseS,intS,retireS,createB,bindB,pressB"),
            "shield pulse run takes one tick, release before slot swap");
        Start("S"); Press(); Tick(); Advance(221); Tick(); Press(); Tick(7);
        Check(!manager.IsAttackActive && Count("pressS")==1,"automatic release still ignores a late pulse");
        Interrupt(); Tick(); Press(); Tick();
        Check(manager.IsShieldActive && Count("pressS")==2,"explicit interrupt after timeout permits re-raise");
        Start("S"); Press(); Tick(); Advance(180); Press(); Tick(); Advance(100); Tick();
        Check(manager.IsShieldActive && Count("pressS")==1,"hold pulse renews without duplicate prepare");
        Start("Flint"); Press(); Press(1); Tick(2);
        Check(Trace("createB,bindB,pressB"),"Flint stays visual-only, next slot survives");
        Start("Powered"); Press(); Press(); Tick(2);
        Check(Trace("createPowered,unbindPowered"),"unsafe raw candidate never activated or retired");
        Start(); fault=true; Press(); Press(1); Tick(); fault=false; Press(); Tick(3);
        Check(!manager.IsAttackActive && Trace("createA,bindA,pressA,retireA"),"fault quarantines kind and clears ring");
        Start(); Press(); manager.DisposeManagedWeapon(); Tick();
        Check(events.Count==0 && !manager.IsAttackActive,"dispose clears all entries");
        Start(); recording=false; duration=1;
        void Loop() { Press(); Tick(); }
        for(int i=0;i<1000;i++) Loop();
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<20000;i++) Loop();
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Check(bytes==0 && current.cooldowns==21000,$"warm enqueue and consume x20000 bytes={bytes}");
    }

    // The swing goes on after the weapon is ready again (AnimManager.hx:644 ends it).
    static void Pose() {
        void Ready(int loopAt=0,string loop="run") {
            Start(); duration=1; Press(); Tick();
            Advance(20); pose=7; Tick();
            if(loopAt!=0) { manager.PendingLoop=(loop,null,null); manager.PendingAt=Clock.Frequency+TimeSpan.FromMilliseconds(loopAt).Ticks; }
            Advance(40); current.charging=false; current.remaining=0; Tick();
        }
        Ready();
        Check(!manager.IsAttackActive && manager.IsPoseHeld && king.idlePlays==0,"ready weapon leaves its swing on the sprite");
        pose=0; Tick(2);
        Check(!manager.IsPoseHeld && king.idlePlays==1,"idle once when the swing is over");
        Ready(10);
        Check(manager.IsPoseHeld && king.idlePlays==0,"a loop from before the swing does not end it");
        Ready(30);
        Check(!manager.IsPoseHeld && king.idlePlays==1,"a loop from inside the swing ends it with the weapon");
        Ready(30,"idle");
        Check(manager.IsPoseHeld && king.idlePlays==0,"a late copy of the charge's idle does not");
        Ready();
        manager.OfferedAt=Clock.Frequency+TimeSpan.FromMilliseconds(10).Ticks;
        bool old=manager.Defers("run");
        manager.OfferedAt=Clock.Frequency+TimeSpan.FromMilliseconds(30).Ticks;
        Check(old && !manager.Defers("run"),"only a loop older than the held swing waits");
        // Steam repeats the idle of the charge, and a copy can come after the swing has begun at 20 ms.
        bool copy=manager.Defers("idle");
        manager.OfferedAt=Clock.Frequency+TimeSpan.FromMilliseconds(171).Ticks;
        Check(copy && !manager.Defers("idle"),"idle ends a held swing only long after its start");
        manager.ReleasePose(); pose=0; Tick(2);
        Check(king.idlePlays==0,"another pose on the sprite is not covered with idle");
        Ready(); Press(); Tick(); pose=8; Tick();
        Check(manager.IsAttackActive && !manager.IsPoseHeld && king.idlePlays==0 && Count("pressA")==2,"chained strike goes from pose to pose");
        Ready(); Press(1); Tick();
        Check(manager.IsAttackActive && king.idlePlays==0 && Count("pressB")==1,"weapon switch keeps the pose until the next one");
        Ready(); Interrupt(); Tick();
        Check(!manager.IsPoseHeld && king.idlePlays==1,"interrupt ends the held pose");
        Ready(); manager.DisposeManagedWeapon(); pose=0; Tick();
        Check(king.idlePlays==0,"dispose forgets the held pose");
        // What was on the sprite at the press is not the new swing. A reaction may still be running.
        Start(); duration=1; pose=5; Press(); Tick();
        Advance(40); current.charging=false; current.remaining=0;
        manager.PendingLoop=("run",null,null); manager.PendingAt=Clock.Now; Tick();
        Check(!manager.IsPoseHeld && king.idlePlays==1,"a weapon without a pose of its own ends as before");
    }

    static void Rate(string id) {
        Start(id); Press(); Tick();
        var w=current;
        void At(double f) { king._level.value=f; Tick(); }
        At(.25); At(.75); At(1); At(7.5); At(7.75);
        Check(w.cooldowns==6 && w.posts==4 && w.fixedCalls==(id=="Bow"?0:4) && (id!="S" || w.holds==6),
            $"on {id} fractional steps, cap two and discard excess debt");
        At(8);
        Check(w.posts==5 && w.cooldowns==7,$"on {id} retain fractional remainder");
        king._level=new(); At(100);
        At(0); At(double.NaN); At(105);
        Check(w.posts==9 && w.cooldowns==11,$"on {id} reset at level, rewind and invalid clock");
        int before=w.posts;
        Interrupt(); At(120);
        Check(w.posts-before<=2 && !manager.IsAttackActive,$"on {id} interrupt bounded");
        if(id=="S") {
            Start("S"); Press(); Tick(); Advance(221); At(10);
            Check(!manager.IsShieldActive && current.posts==3 && current.fixedCalls==3,"timeout includes release in two-step cap");
        }
    }
    public static (int,int) Run(bool enabled) {
        if (!enabled) {
            foreach (var id in new[]{"Melee","Bow","S"}) foreach(int fps in new[]{60,144}) Swing(id,fps);
            Order();
            Pose();
        } else foreach(var id in new[]{"Melee","Bow","S"}) Rate(id);
        return (checks,failures);
    }
}
}
'@
$fixture = $fixture.Replace('/*manager*/',$manager).Replace('/*partner*/',$partner.ToString())
$old = $env:TC_REMOTE_WEAPON_FTIME
$total = $failed = 0
try {
    foreach ($mode in 0,1) {
        $env:TC_REMOTE_WEAPON_FTIME = if ($mode) { '1' } else { $null }
        $types = Add-Type -TypeDefinition $fixture.Replace('CASE',"Mode$mode") -PassThru -CompilerOptions '/nowarn:0649,0169,8632,0414'
        $entry = $types | Where-Object Name -ceq Replay
        $result = $entry::Run([bool]$mode)
        $total += $result.Item1
        $failed += $result.Item2
    }
} finally { $env:TC_REMOTE_WEAPON_FTIME = $old }
Write-Host "RemoteWeaponOrder checks=$total passed=$($total-$failed) failed=$failed"
if ($failed) { exit 1 }
