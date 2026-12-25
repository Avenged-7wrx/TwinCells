# Run in a fresh pwsh. Compile the PDB-matched target selector, camera tick, pose policy
# and trace with managed stand-ins for the VM and the clock. Never construct a native proxy.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
. "$PSScriptRoot/fixtures/Test-KingWeaponPose.ps1"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
function Read-ClassMembers($file, $name) {
    $text = Get-BuiltPoseSource $file
    $root = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($text).GetRoot()
    ($root.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax] -and $_.Identifier.Text -ceq $name
    }).Members
}
$camera = Read-ClassMembers 'legacy/ModEntry/ModEntry.CameraSpectate.cs' ModEntry
$body = Read-ClassMembers 'legacy/Ghost/GhostHero.cs' GhostHero
$table = Read-ClassMembers 'src/Platform/SwitchTable.cs' SwitchTable
$missing = @()
foreach ($item in 'SpectateTrace','ResolveCameraFollower','ReleaseCameraFollower','UpdatePosedBodies') {
    if ($item -cnotin $camera.Identifier.Text) { $missing += $item }
}
if ($missing) { throw "SpectateFollow missing production paths: $missing" }
if (!$RefDir) { $RefDir = (Get-Content -Raw "$repo/build/local.json" | ConvertFrom-Json).RefDir }
$null = [Reflection.Assembly]::LoadFrom("$RefDir/Mono.Cecil.dll")
$pin = [Mono.Cecil.ModuleDefinition]::ReadModule("$RefDir/GameProxy.dll")
try {
    foreach ($method in 'System.Double dc.Viewport::get_realX()', 'System.Double dc.Viewport::get_realY()',
             'System.Void dc.Viewport::stopTracking()', 'System.Void dc.Entity::disableAllPhysics(System.Boolean&)',
             'System.Boolean dc.Entity::get_hasRepelling()', 'System.Boolean dc.Entity::get_hasEntityTouchChecks()',
             'System.Double dc.Entity::get_baseWeight()', 'System.Void dc.Entity::set_baseWeight(System.Double)',
             'dc.CollisionMode dc.Entity::get_collisionMode()') {
        $type = $method.Split(' ')[1].Split('::')[0]
        if ($method -cnotin $pin.GetType($type).Methods.FullName) { throw "Missing pinned proxy member $method" }
    }
} finally { $pin.Dispose() }

$fixture = @'
using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using dc;
using dc.pr;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using TwinCells.Platform;

namespace TwinCells.Platform {
    static class SwitchTable {
        public const string On = "1", ProbeName = "COOP_PROBE";
        /*switches*/
    }
}
namespace dc.pr {
    class Level {
        public Viewport viewport = new();
        public bool destroyed;
        public object entitiesGC = new();
        public Map map = new();
    }
    class Map { public string id = "PrisonStart"; }
}
namespace dc {
    class Entity {
        public bool destroyed, visible = true, _targetable = true, hasGravity = true;
        public bool hasRepelling { get; set; } = true;
        public bool hasEntityTouchChecks { get; set; } = true;
        public double baseWeight { get; set; } = 1;
        public object collisionMode { get; set; } = new();
        public int cx,cy,disposed,placed;
        public double xr,yr;
        public int life=1;
        public Level _level;
        public object team = new();
        public bool failRead;
        private Sprite sprite;
        public Sprite spr {
            get { if(failRead){ failRead=false; throw new Exception("retiring sprite"); } return sprite; }
            set { sprite=value; }
        }
        public void disableAllPhysics(ref bool touch) {
            collisionMode = null; hasGravity = false; baseWeight = 0; hasEntityTouchChecks = touch;
        }
        public void setPosPixel(double x,double y) {
            ++placed; cx=(int)(x/24); cy=(int)(y/24); xr=x/24-cx; yr=y/24-cy;
        }
        public void destroy() { if (destroyed || _level == null) throw new Exception("bad destroy"); destroyed=true; }
        public void dispose() { if (!destroyed || _level == null) throw new Exception("bad disposal"); ++disposed; }
    }
    class Sprite { public double x,y; public IntPtr HashlinkPointer = (IntPtr)8; }
    class Viewport {
        public Entity tracked;
        public bool destroyed;
        public int reads;
        public double X,Y;
        public double realX { get { reads++; return X; } }
        public double realY { get { reads++; return Y; } }
        public void track(Entity target, bool immediate) { tracked = target; }
        public bool failStop;
        public void stopTracking() { if(failStop){failStop=false;throw new Exception("busy");} tracked = null; }
    }
}
namespace DeadCellsMultiplayerMod.Ghost.GhostBase {
    class GhostKing : Entity { public IntPtr MotionSprite; }
}
class Stopwatch {
    public const long Frequency=1000;
    public static long Now;
    public static long GetTimestamp() => Now;
}
class NetNode { public int id=1; public bool IsAlive=true; }
enum NetRole { None, Host }
class Log {
    public object[] args;
    public int count;
    public void Information(string format,params object[] values) {
        if (format.StartsWith("[CoopDiag]")) { ++count; args=values; }
    }
}
class GhostHero {
    /*body*/
    static int PurgeGhostKingsFromLevel(Level level) => 0;
}
public class ModEntry {
    internal static ModEntry Instance;
    internal static Entity me;
    static NetNode _net;
    NetRole _netRole = NetRole.Host;
    static GhostKing[] clients;
    static int[] clientIds = {2};
    static bool IsRemoteKingTransitionActive, IsRemoteKingCreationBlocked;
    internal class Game { public Level curLevel; }
    internal Game game;
    bool _localFakeDead,downed;
    static bool scene;
    static bool SceneAimsCamera() => scene;
    Dictionary<int,long> _pendingClientDisposeTicks = new();
    internal Log Logger = new();
    bool IsRemotePlayerDowned(int id) => downed;
    static bool TryGetClientIndex(int local,int remote,out int index) { index=0; return local==1 && remote==2; }
    string GetCurrentLevelId() => me?._level.map.id;
    /*camera*/

    static void Check(bool ok,string name) {
        if(!ok) throw new Exception(name);
        Console.WriteLine("PASS "+name);
    }
    static bool Quiet(Entity e) => !e.hasRepelling && !e.hasEntityTouchChecks && !e.hasGravity && e.baseWeight == 0;
    static bool Released(Entity e,Viewport v) => e.destroyed && e.disposed==1 && e._level==null && v.tracked!=e;
    // Fingerprint the selected object and both selection fields, including invalidation.
    // The expected bytes come from this same matrix against 2fa06ad9.
    public static string ChoiceHash() {
        var bytes = new List<byte>();
        for (int mask=0; mask<256; ++mask) {
            var m=Instance=new ModEntry(); _net=new NetNode();
            me=new Entity{_level=new Level()};
            var fallback=(mask&1)==0 ? null : new Entity();
            var k=new GhostKing{_level=new Level(),spr=new Sprite{x=10,y=20}};
            clients=new[]{(mask&2)==0 ? k : null};
            k.destroyed=(mask&4)!=0;
            if ((mask&8)!=0) k._level.map.id="Other";
            if ((mask&16)!=0) m._pendingClientDisposeTicks.Add(0,1);
            m.downed=(mask&32)!=0;
            m._spectatedRemoteCameraId=new[]{0,1,2,4}[mask>>6];
            m._spectatedCameraOrderIndex=3;
            var target=m.ResolvePreferredCameraTargetCore(fallback);
            bytes.Add((byte)(target==me ? 1 : target==k ? 2 : target==fallback ? 3 : 4));
            bytes.Add((byte)m._spectatedRemoteCameraId);
            bytes.Add((byte)m._spectatedCameraOrderIndex);
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.ToArray()));
    }
    public static void Run(bool follow, bool physics, bool probe) {
        if (!follow) Check(ChoiceHash()=="BDE115A2BCA95419D0C98571ADBA1A015968452C240907FC16A075217675CFCA",
            "switch off matches 768 selection bytes of 2fa06ad9");
        var m=Instance=new ModEntry(); _net=new NetNode();
        var level=new Level(); var v=level.viewport;
        me=new Entity{_level=level}; v.tracked=me;
        var k=new GhostKing{_level=level,spr=new Sprite{x=42.25,y=69.5},cx=1,cy=2};
        clients=new[]{k};
        var collision=k.collisionMode; var team=k.team;
        m.ProcessCameraSpectateInput();
        Check(k.hasRepelling && k.hasEntityTouchChecks && k.hasGravity && k.baseWeight==1 &&
              v.tracked==me && m.ResolvePreferredCameraTargetCore(k)==k,"unposed and local fallback");
        m._spectatedRemoteCameraId=2; k.MotionSprite=k.spr.HashlinkPointer;
        m.ProcessCameraSpectateInput();
        var first=v.tracked;
        Check(physics ? Quiet(k) : k.hasRepelling && k.hasEntityTouchChecks && k.hasGravity && k.baseWeight==1,
              "posed body switch independent");
        Check(k._targetable && k.team==team && k.collisionMode==collision && me.hasRepelling && me.placed==0,"team collision and local body isolated");
        Check(follow ? first!=k && first!=me && first is GhostKing && !first._targetable && Quiet(first) &&
              !first.visible && first.spr==null && first._level==level && first.life>0 :
              first==k && m.ResolvePreferredCameraTargetCore(me)==k,"exact original target or detached inert follower");
        Check(k.placed==0 && k.cx==1 && k.cy==2 && clients.Single()==k,"no shell writes or slot changes");
        void Frame(long ms,double x,double y) {
            Stopwatch.Now=ms; v.X=x; v.Y=y; k.spr.x=42.25+x; k.spr.y=69.5+y;
            m.ProcessCameraSpectateInput();
            if(v.tracked!=first || follow && (first._targetable || !Quiet(first) ||
               Math.Abs((first.cx+first.xr)*24-k.spr.x)>1e-8 || Math.Abs((first.cy+first.yr)*24-k.spr.y)>1e-8))
               throw new Exception("unstable or misplaced follower");
        }
        Frame(500,0,0); Frame(1000,1,0); Frame(2000,3,0); Frame(4999,7,0);
        Check(m.Logger.count==0,"no early histogram");
        Frame(5000,10,4);
        Check(probe ? m.Logger.count==1 && (int)m.Logger.args[5]==5 &&
              (string)m.Logger.args[6]=="1/1/1/1/1" && (string)m.Logger.args[7]==(follow?"1/1/1/1/1":"5/0/0/0/0") &&
              (string)m.Logger.args[8]=="1/1/1/1/1" && (string)m.Logger.args[2]=="10.000,4.000" &&
              (string)m.Logger.args[4]=="52.250,73.500" :
              v.reads==0 && m.Logger.count==0,"five-second camera bins with diagonal >4 and exact probe gate");
        Frame(10000,10,4);
        Check(!probe || m.Logger.count==2 && (string)m.Logger.args[6]=="1/0/0/0/0","rollover keeps one boundary step");
        if(physics){
            k.failRead=true; m.ProcessCameraSpectateInput(); m.ProcessCameraSpectateInput();
            k.MotionSprite=IntPtr.Zero; m.ProcessCameraSpectateInput();
            Check(k.hasRepelling && k.hasEntityTouchChecks && k.baseWeight==1 && k.hasGravity,
                  "transient pose read failure keeps original physics until restore");
            k.MotionSprite=k.spr.HashlinkPointer; m.ProcessCameraSpectateInput();
            Check(Quiet(k),"re-pose after loss of motion sprite");
        }
        m._pendingClientDisposeTicks.Add(0,1); m.ProcessCameraSpectateInput();
        Check(v.tracked==me && m._spectatedRemoteCameraId==0 && k.hasRepelling && k.hasEntityTouchChecks &&
              k.hasGravity && k.baseWeight==1 && (!follow || Released(first,v)),"walk-out releases target and restores body");
        m._pendingClientDisposeTicks.Clear(); k.hasEntityTouchChecks=false;
        m._localFakeDead=true; m.ProcessCameraSpectateInput();
        var auto=v.tracked; m._localFakeDead=false; m.ProcessCameraSpectateInput();
        Check(v.tracked==me && (!follow || Released(auto,v)),"revive returns to local hero");
        m._spectatedRemoteCameraId=2; m.ProcessCameraSpectateInput(); var old=v.tracked;
        var next=new Level(); me._level=next; k._level=next; m.ProcessCameraSpectateInput();
        Check(!follow || Released(old,v) && next.viewport.tracked._level==next,"same map new level releases old follower");
        var saved=next.viewport.tracked; GhostHero.PurgeGhostKingsFromCurrentGame();
        Check(!follow || Released(saved,next.viewport),"non-PAIR save cannot retain the follower");
        m.ProcessCameraSpectateInput();
        if (follow){
            var held=next.viewport.tracked;
            next.viewport.failStop=true; bool refused=false;
            try { GhostHero.PurgeGhostKingsFromCurrentGame(); } catch { refused=true; }
            Check(refused && !held.destroyed && next.viewport.tracked==held,"failed detach refuses save");
            next.viewport.failStop=true;
            m._spectatedRemoteCameraId=0; m.ProcessCameraSpectateInput(); m.ProcessCameraSpectateInput();
            Check(Released(held,next.viewport) && next.viewport.tracked==me,"runtime detach failure retries without escaping boot");
            m._spectatedRemoteCameraId=2; m.ProcessCameraSpectateInput();
        }
        var boss=new Entity{_level=next}; var shell=next.viewport.tracked;
        scene=true; next.viewport.tracked=boss; k.spr.x+=5; m.ProcessCameraSpectateInput(); scene=false;
        Check(next.viewport.tracked==boss && (!follow || Math.Abs((shell.cx+shell.xr)*24-k.spr.x)<1e-8),
              "a running scene keeps its shot while the follower moves on");
        m.ProcessCameraSpectateInput();
        Check(next.viewport.tracked==shell,"the first frame after the scene follows the partner again");
        m.downed=true; m.ProcessCameraSpectateInput();
        Check(next.viewport.tracked==me && m.ResolvePreferredCameraTargetCore(null)==me,"downed target filtered");
        m.downed=false; m._spectatedRemoteCameraId=2; m.ProcessCameraSpectateInput();
        var last=next.viewport.tracked; m._netRole=NetRole.None; _net=null; m.ProcessCameraSpectateInput();
        Check((!follow || Released(last,next.viewport)) && k.hasRepelling && !k.hasEntityTouchChecks &&
              k.hasGravity && k.baseWeight==1 && !k.destroyed && k.placed==0,"session end restores exact initial touch and releases only follower");
    }
}
'@
$fixture = $fixture.Replace('/*camera*/', (($camera | ForEach-Object ToString) -join "`n"))
$fixture = $fixture.Replace('/*body*/', (($body | Where-Object {
    $_.Identifier.Text -in 'PosedBody','PurgeGhostKingsFromCurrentGame'
} | ForEach-Object ToString) -join "`n"))
$fixture = $fixture.Replace('/*switches*/', ($table | Where-Object { $_.Identifier.Text -eq 'Partner' }).ToString())
$names = 'TC_SPECTATE_FOLLOW','TC_PARTNER_BODY_PHYSICS_DISABLE','COOP_PROBE'
$original = [object[]]::new($names.Count)
foreach ($bit in 0..2) { $original[$bit] = [Environment]::GetEnvironmentVariable($names[$bit]) }
try {
    foreach ($mask in 0..7) {
        $flags = foreach ($bit in 0..2) {
            $on = ($mask -band (1 -shl $bit)) -ne 0
            $value = if ($on) { '1' } elseif ($mask -eq 0) { $null } else { 'true' }
            [Environment]::SetEnvironmentVariable($names[$bit],$value)
            $on
        }
        # A separate namespace gives every run a fresh copy of the cached environment switches.
        $source = "namespace Case$mask {`n$fixture`n}"
        $types = Add-Type -TypeDefinition $source -PassThru -CompilerOptions '/nowarn:0649,0169,8632,0414'
        $entry = $types | Where-Object Name -eq ModEntry
        Write-Host "SpectateFollow mask=$mask"
        $entry::Run($flags[0],$flags[1],$flags[2])
    }
} finally {
    foreach ($bit in 0..2) { [Environment]::SetEnvironmentVariable($names[$bit],$original[$bit]) }
}
Write-Host 'SpectateFollow PASS combinations=8'
