# Fresh pwsh 7. Run real managed methods with small substitutes for the native UI and SDK.
# Source slices are delimited by declarations so line numbers can move when branches merge.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [Parameter(Mandatory)][string]$RefDir)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/fixtures/RestartFixture.ps1"
function Get-Section([string]$file, [string]$start, [string]$end) {
    $source = [IO.File]::ReadAllText("$repo/$file")
    $i = $source.IndexOf($start, [StringComparison]::Ordinal)
    if ($i -lt 0) { throw "Missing $start in $file" }
    $j = $source.IndexOf($end, $i + $start.Length, [StringComparison]::Ordinal)
    if ($j -lt 0) { throw "Missing $end after $start in $file" }
    $source.Substring($i, $j-$i)
}
function Get-MethodText([string]$file, [string]$name) {
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText("$repo/$file"))
    $method = @($tree.GetRoot().DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.ValueText -ceq $name
    })
    if ($method.Count -ne 1) { throw "Expected one $name in $file" }
    $method[0].ToString()
}
$steam = 'legacy/ModEntry/ModEntry.Steam.cs'
$head = 'legacy/ModEntry/ModEntry.GhostSync.cs'
$cine = 'legacy/ModEntry/ModEntry.BossCine.cs'
$prompt = 'legacy/UI/ConnectionUI/ConnectionUI.TextPrompt.cs'
$ui = 'legacy/UI/MultiplayerUI.cs'
$dispatch = 'legacy/server/server.NetNode.Protocol.Dispatch.cs'
$bank = 'src/Platform/Haptics/SoundBank.cs'
$cache = Get-Section $bank 'private int Slot(long key)' '// Leave room'
$queue = Get-Section $ui 'private sealed class PendingSystemMessage' 'public void DebugUI'
$activation = Get-MethodText 'legacy/UI/LevelExitSync.cs' 'HandleExitTargetActivate'
$parse = (Get-MethodText $cine 'TryParseBossCinePayload').Replace('levelId = string.Empty;', 'Parses++; levelId = string.Empty;')
$pending = Get-Section 'legacy/ModEntry/ModEntry.cs' 'private readonly Dictionary<string, ' '_pendingBossCineApplyByLevel ='
$pending = $pending.Substring($pending.LastIndexOf('private readonly Dictionary'))
$flask = Get-MethodText 'legacy/FakeDeath/FakeDeath.cs' 'TryConsumeOneFlask'
$pathTypes = Get-Section $dispatch 'private enum FastPathRole' 'private bool TryHandleHostFastPathLine'
$clientPath = Get-MethodText $dispatch 'TryHandleClientFastPathLine'
$pump = Get-MethodText $steam 'TryRunSteamCallbacksSerialized'
$poll = Get-Section $steam 'private static void TryPollSteamOverlayJoinFromLaunchData' '/// <summary>'
$play = Get-MethodText $head 'PlayGhostHeadAnim'
$recordPlayback = Get-Section $head 'if (remote.HasHeadAnim &&' 'if (perfEnabled)'
$find = $cache.Replace('_clips[Slot(key)]','_clips[Publish(Slot(key))]')
$applyCine = Get-MethodText $cine 'ApplyReceivedBossCine'
$drainNotices = Get-MethodText $ui 'UpdateSystemMessages'
$promptFields = Get-Section $prompt 'private HlAction<Event>? _promptWindowHandler;' 'private double _promptCaretBlink;'
$promptHook = Get-Section $prompt 'private void EnsurePromptWindowHook()' 'private bool PromptHasSelection'
$cleanStart = Get-Section 'legacy/UI/ConnectionUI/ConnectionUI.cs' 'private void clean()' 'ClearLobbyCodeUi();'
$actions = 'legacy/Ghost/KingWeapon/KingWeaponsManager.cs'
$actionFields = Get-Section $actions 'private int pendingAttacks;' 'private long _shieldLastPulseTicks;'
$enqueue = Get-Section $actions 'public void queueAttack(' '/// <summary>Disposes'
$select = Get-Section $actions 'if(inventory == null && inv != null)' 'var item = GetWeaponItem'
$source = @"
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
namespace dc.ui { class HUD { public static HUD Class => null; public HUD ME; public void setHealings(int c,int m){} } }
static class Names { public static string AsHaxeString(this string text) => text; }
public class LowChecks {
    $actionFields
    $enqueue
    public bool Slots() {
        void Frame() { object inv=null,inventory=null; $select }
        queueAttack(0); queueInterrupt(1); queueAttack(0);
        Frame();
        if((pendingSlot,pendingAttacks,pendingInterrupts)!=(0,1,0))return false;
        pendingAttacks=0;
        Frame();
        if((pendingSlot,pendingAttacks,pendingInterrupts)!=(1,0,1))return false;
        pendingInterrupts=0;
        Frame();
        if((pendingSlot,pendingAttacks,pendingInterrupts)!=(0,1,0))return false;
        for(int i=0;i<100;i++)queueAttack(0);
        Frame();
        if(pendingAttacks!=3)return false;
        pendingAttacks=0;Frame();
        return pendingAttacks==0;
    }
    class Heal {
        public static object Class;
        public int Charges=1;
        public int get_healings()=>Charges;
        public int get_maxHealings()=>2;
        public void set_healings(int count)=>Charges=count;
        public void setFlaskGlow()=>throw new InvalidOperationException();
    }
    internal class Hero {
        public Hero mainSkillsManager=>this;
        public object Skill=new Heal();
        public object getMainSkill(object _) => Skill;
    }
    $flask
    public bool Flask() {
        var hero=new Hero();
        return TryConsumeOneFlask(hero) && ((Heal)hero.Skill).Charges==0 && !TryConsumeOneFlask(hero);
    }

    class Log {
        public Log Logger=>this;
        public void Warning(params object[] args){}
        public void Debug(params object[] args){}
        public void Information(params object[] args){}
    }
    static Log Instance=new();
    Log _log=new();
    object _sync=new();
    bool _hasRemote;
    static class GameDataSync {
        public static int Calls;
        public static void ReceiveSerializerSync(object n,string s){Calls++;throw new FormatException();}
        public static void ReceiveLevelSeed(object n,string s)=>ReceiveSerializerSync(n,s);
        public static void ReceiveLevelGraph(object n,string s)=>ReceiveSerializerSync(n,s);
    }
    $pathTypes
    $clientPath
    public bool FastPath()=>TryHandleClientFastPathLine("HXSYNC|bad") && TryHandleClientFastPathLine("LSEED|bad") &&
        TryHandleClientFastPathLine("LGRAPH|bad") && !TryHandleClientFastPathLine("OTHER|ok") && GameDataSync.Calls==3;

    class Entity { public int cx,cy; public bool isOutOfGame,isOnScreen; }
    class NetNode {
        public int id=2; public bool IsAlive=true,IsHost;
        public List<string> Payloads=new();
        public bool TryConsumeBossCineLevelIds(out List<string> rows){rows=Payloads;Payloads=new();return rows.Count>0;}
        public static void ReleaseConsumedList(List<string> rows){}
    }
    static class LobbySession { public static NetNode NetRef=new(); }
    static class ModEntry { public static Hero me=new(); }
    static class MultiplayerUI { public static void PushSystemMessage(params object[] args){} }
    bool _suppressDoorActivateHook,_localDoorOutOfGame,_localDoorOnScreen,_localInsideCircle,_localPressed;
    bool _nearestExitCacheHasValue=true,boss=true;
    int _localDoorCx,_localDoorCy;
    string _localDoorKey;
    void InvalidateNearestExitCache()=>_nearestExitCacheHasValue=false;
    bool IsEntityInsideExitCircle(Hero h,Entity e)=>true;
    bool IsInBossFight()=>boss;
    string FormatLocalized(string s)=>s;
    string BuildDoorKey(int x,int y)=>"exit";
    bool SafeRead(Func<bool> get,bool fallback)=>get();
    void UpdateLocalPlayerState(NetNode n,bool forceSend){}
    void PushReachedExitMessage(int id,Entity t,NetNode n){}
    bool AreAllPlayersReadyForDoor(string k,NetNode n)=>false;
    bool TryBeginCoordinatedTransition(NetNode n,Entity t,Hero h)=>false;
    void ApplyLocalTimerPause(bool b){}
    void TriggerExitTransition(Entity e,Hero h,Action orig){}
    $activation
    public bool Exit() {
        var door=new Entity();
        void Press()=>HandleExitTargetActivate(door,ModEntry.me,()=>throw new Exception(),null);
        Press();
        if(_localPressed)return false;
        boss=false; Press();
        return _localPressed && !_nearestExitCacheHasValue;
    }

    static class Environment { public static long TickCount64; public static bool HasShutdownStarted=>false; }
    static class SteamAPI { public static int Calls; public static void RunCallbacks()=>Calls++; }
    static class SteamApps {
        public static int Calls;
        public static int GetLaunchCommandLine(out string s,int size){Calls++;s="";if(Calls==1)throw new Exception();return 0;}
        public static string GetLaunchQueryParam(string k)=>throw new Exception();
    }
    static object s_steamCallbackPumpLock=new();
    static int s_steamCallbackShutdown;
    static bool s_steamUnavailable,s_steamApiReady=true;
    static long s_nextSteamLaunchPollTicks;
    static string s_lastSteamLaunchCommand,s_lastSteamLaunchConnectLobbyParam;
    const int SteamOverlayLaunchPollIntervalMs=500;
    static ulong TryParseLobbyIdFromConnectString(string s)=>0;
    static void EnqueueAndProcessOverlayJoin(ulong id,string reason){}
    $pump
    $poll
    public bool Steam() {
        s_steamUnavailable=true;
        if(TryRunSteamCallbacksSerialized()||SteamAPI.Calls!=0)return false;
        TryPollSteamOverlayJoinFromLaunchData();
        if(SteamApps.Calls!=0)return false;
        s_steamUnavailable=false;
        TryPollSteamOverlayJoinFromLaunchData();
        TryPollSteamOverlayJoinFromLaunchData();
        if(SteamApps.Calls!=1)return false;
        Environment.TickCount64+=60000;TryPollSteamOverlayJoinFromLaunchData();
        return SteamApps.Calls==2;
    }

    class GhostKing {
        public GhostKing head,customHeadSpr,_animManager;
        public double genSpeed;
        public int Plays;
        public GhostKing play(string s,object a,object b){Plays++;return this;}
        public void loop(object o){}
    }
    $play
    static class RuntimeHitchWatch { public static long Start()=>0; }
    void LogGhostRuntimeStepIfSlow(params object[] args){}
    public bool Head() {
        var client=new GhostKing{head=new()};
        var remote=new {HasHeadAnim=true, HeadAnim="idle", Id=2};
        int index=0,playedHeadAnims=0; bool headDirty=false;
        var clientLastHeadAnims=new string[1];
        void Tick() {
            $recordPlayback
            }
        }
        Tick();
        if(headDirty||playedHeadAnims!=0||clientLastHeadAnims[0]!=null)return false;
        client.head.customHeadSpr=new(){_animManager=client};
        Tick(); Tick();
        return headDirty && playedHeadAnims==1 && client.Plays==1 && clientLastHeadAnims[0]=="idle";
    }

    internal class SoundClip(long key) { public long Key=key; }
    SoundClip[] _clips=new SoundClip[256];
    // Publish a colliding key exactly between the empty-slot observation and the return read.
    int Publish(int i) { _clips[i]=new(257);return i; }
    $find
    public bool Sound()=>Find(1)==null && Find(257)?.Key==257;

    static int Parses;
    const int BossCineApplyPendingTtlSeconds=20;
    string levelId="A",result;
    NetNode _net=new();
    HashSet<string> _suppressBossCineEchoByLevel=new(),_completedBossCineLevels=new(),_appliedBossHeroTeleportLevels=new();
    $pending _pendingBossCineApplyByLevel = new(StringComparer.OrdinalIgnoreCase);
    void ClearBossCineCompleted(string s){}
    void MarkBossCineCompleted(string s){}
    void SuppressBossCineSend(string s){}
    bool TrySyncBossCinematicFromLocalTrigger(string level,string id)=>false;
    bool TryTriggerBossCinematic(string level,string id,double? x,double? y,int? dir,double? fx,double? fy,int? fd){
        result=level+id+dir+fx+fy+fd;return true;
    }
    $parse
    $applyCine
    public bool Cine() {
        _net.Payloads.Add("B|intro|||1|2|3|4");
        ApplyReceivedBossCine(); ApplyReceivedBossCine();
        levelId="B";ApplyReceivedBossCine();
        if(Parses!=1)throw new Exception("parses="+Parses);
        return result=="Bintro1234" && _pendingBossCineApplyByLevel.Count==0;
    }

    class SystemMessageEntry { public double ElapsedSeconds,LifetimeSeconds,FadeSeconds;public TextStub Text; }
    class TextStub { public double alpha; }
    static List<string> shown=new();
    $queue
    bool EnsureSystemMessageFlow()=>true;
    void RemoveSystemMessageAt(int i){}
    void EnqueueSystemMessageInternal(PendingSystemMessage m)=>shown.Add(m.Text);
    $drainNotices
    public bool Notices() {
        for(int i=0;i<20;i++)PushSystemMessage("old"+i);
        if(PendingSystemMessages.Count!=MaxSystemMessages)throw new Exception("pending="+PendingSystemMessages.Count);
        Environment.TickCount64+=16000;
        PushSystemMessage("fresh");
        UpdateSystemMessages(0);
        return shown.Count==1 && shown[0]=="fresh";
    }

    class Event {}
    class HlAction<T> { public HlAction(Action<T> action){} }
    class Window {
        public static Window Class=new();
        public Window getInstance()=>this;
        public HlAction<Event> Registered;
        public bool Fail;
        public void addEventTarget(HlAction<Event> h){if(Fail||Registered!=null)throw new Exception();Registered=h;}
        public void removeEventTarget(HlAction<Event> h){if(h==Registered)Registered=null;}
    }
    void OnPromptWindowEvent(Event e){}
    $promptFields
    $promptHook
    $cleanStart
    }
    public bool Prompt() {
        var first=Window.Class;
        first.Fail=true;EnsurePromptWindowHook();
        first.Fail=false;EnsurePromptWindowHook();
        if(first.Registered==null)return false;
        Window.Class=new();
        clean();clean();
        if(first.Registered!=null)return false;
        EnsurePromptWindowHook();
        return Window.Class.Registered!=null;
    }
}
"@
Add-Type -TypeDefinition $source -CompilerOptions '/optimize+','/nowarn:CS8632,CS0649,CS0169,CS0414'
$failed = 0
function Test-Case([string]$id,[scriptblock]$test) {
    try {
        $result = & $test
        if ($result -isnot [bool] -or !$result) { throw "invariant failed ($result)" }
        "PASS $id"
    } catch { $script:failed++; "FAIL $id $($_.Exception.GetBaseException().Message)" }
}
Test-Case 'HOSTILE HOST-09 consumed after parser exception' { [LowChecks]::new().FastPath() }
Test-Case 'PLAYER P06 paid flask survives glow failure' { [LowChecks]::new().Flask() }
Test-Case 'PLAYER P11 separate slots retain order and same-slot pulses stay bounded' { [LowChecks]::new().Slots() }
Test-Case 'PLAYER P12 no static scene roots' { $assembly.GetType('DeadCellsMultiplayerMod._DeadBase',$true).GetFields($static).Count -eq 0 }
Test-Case 'LOBBY L08 boss unlock discards the negative cache' { [LowChecks]::new().Exit() }
Test-Case 'LOBBY L10 bounded notices and expiry' { [LowChecks]::new().Notices() }
Test-Case 'LOBBY L12 registration retry and detach on the original window' { [LowChecks]::new().Prompt() }
Test-Case 'PLATFORM P06 one parse across three frames' { [LowChecks]::new().Cine() }
Test-Case 'PLATFORM P09 sprite arrives after the animation' { [LowChecks]::new().Head() }
Test-Case 'PLATFORM P10 unavailable SDK and throwing launch polls' { [LowChecks]::new().Steam() }
Test-Case 'PLATFORM P13 colliding publication' { [LowChecks]::new().Sound() }
Test-Case 'PLATFORM P01 process exit disconnect waits inside the retirement chain' {
    $net=New-TestServer
    $mod=$assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true)
    $mode=$assembly.GetType('TwinCells.Pairs.PairMode',$true)
    $type=$assembly.GetType('TwinCells.Pairs.PairSession',$true)
    $session=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    $peer=$type.GetField('peerPresent',$instance)
    $gate=[object]::new()
    $type.GetField('gate',$instance).SetValue($session,$gate)
    $peer.SetValue($session,$true)
    $link=$nodeType.GetField('_pairLink',$instance)
    $link.SetValue($net,[Activator]::CreateInstance($link.FieldType,@([object]::new())))
    $nodeType.GetField('_pairLock',$instance).SetValue($net,[object]::new())
    $mode.GetField('current',$static).SetValue($null,$session)
    $exitFlag=$mod.GetField('s_multiplayerShutdownStarted',$static)
    $exitFlag.SetValue($null,1)
    # A synchronous disconnect re-enters this monitor. An asynchronous one cannot
    # clear peerPresent before we let go. No timing threshold or disk I/O.
    [Threading.Monitor]::Enter($gate)
    try {
        $null=$nodeType.GetMethod('RetirePair',$instance).Invoke($net,@($null,$true))
        $chain=$mode.GetProperty('Retiring',$static).GetValue($null)
        $pending=$peer.GetValue($session) -and !$chain.IsCompleted
    } finally {
        $mode.GetField('current',$static).SetValue($null,$null)
        $exitFlag.SetValue($null,0)
        [Threading.Monitor]::Exit($gate)
    }
    $pending -and $chain.Wait(5000) -and !$peer.GetValue($session)
}
Test-Case 'PLATFORM P14 rollback clears publication and disposes watchdog' {
    $hooks=$assembly.GetType('CoopDiagHooks',$true)
    $watch=$assembly.GetType('CoopDiagWatchdog',$true)
    $timers=$assembly.GetType('CoopDiagTimers',$true)
    $hooks.GetField('Published',$static).SetValue($null,$true)
    $timers.GetField('Enabled',$static).SetValue($null,$true)
    $watch::Start()
    try {
        $entry=[Activator]::CreateInstance($assembly.GetType('CoopDiag',$true))
        $rollback=$assembly.GetType('TwinCells.Platform.IRollbackAware',$true)
        if ($rollback.IsInstanceOfType($entry)) { $null=$rollback.GetMethod('AfterRollback').Invoke($entry,$null) }
        !$hooks::Ready -and !$timers::Enabled -and !$watch.GetField('timer',$static).GetValue($null)
    } finally { $watch::Stop() }
}
Test-Case 'LOBBY L13 same-frame seat reuse retires cached and queued stats' {
    $net=New-TestServer
    $nodeType.GetField('ID',$instance).SetValue($net,1)
    $nodeType.GetField('_cts',$instance).SetValue($net,[Threading.CancellationTokenSource]::new())
    $assembly.GetType('DeadCellsMultiplayerMod.ModEntry',$true).GetField('_net',$static).SetValue($null,$net)
    $connections=$nodeType.GetField('_steamClients',$instance).GetValue($net)
    $connections[2]=New-TestPeer 101 2
    $wire=$assembly.GetType('CoopPartyHudWire',$true)
    $hud=$assembly.GetType('CoopPartyHudPatch',$true)
    $null=$wire::Bind()
    $hud.GetField('Published',$static).SetValue($null,$true)
    $peers=$hud.GetField('Peers',$static).GetValue($null)
    function Step-Stats {
        $hud.GetField('SampleMs',$static).SetValue($null,[Environment]::TickCount64)
        $null=$hud.GetMethod('AfterFrame',$static).Invoke($null,$null)
    }
    function Receive-Stats([int]$tier) {
        $null=$wire.GetMethod('BeforeHandleLine',$static).Invoke($null,@($net,"CPHUD1|S|2|$tier|1|1",2,$null,$false,$true))
    }
    Step-Stats
    Receive-Stats 7
    Step-Stats
    if (!$peers[2].Known) { throw 'missing first stats' }
    Receive-Stats 8
    $null=$nodeType.GetMethod('RemoveRemoteLocked',$instance).Invoke($net,@(2))
    $connections[2]=New-TestPeer 102 2
    Step-Stats
    if ($peers[2].Known) { throw 'retired stats visible' }
    Receive-Stats 3
    Step-Stats
    $peers[2].Known -and $peers[2].Stats.Brutality -eq 3
}
Test-Case 'LOOT L10 independently decoded loot origins' {
    $type=$assembly.GetType('TwinCells.Pairs.PairManifest',$true)
    $same=$assembly.GetType('TwinCells.Pairs.PairStore',$true).GetMethod('SamePayload',$static)
    function Read-Manifest([string]$json) { [Text.Json.JsonSerializer]::Deserialize($json,$type,[Text.Json.JsonSerializerOptions]$null) }
    $json='{"Summary":{"Level":"A","CoopMode":1,"LootOrigins":{"1":"a","2":"b"}},"Files":[]}'
    $a=Read-Manifest $json
    $b=Read-Manifest ($json.Replace('"1":"a","2":"b"','"2":"b","1":"a"'))
    $same.Invoke($null,@($a,$b)) -and !$same.Invoke($null,@($a,(Read-Manifest $json.Replace('"b"','"B"')))) -and
        !$same.Invoke($null,@($a,(Read-Manifest $json.Replace('"A"','"other"'))))
}
Test-Case 'NET NET-03 rejected presence does not wait in the worker' {
    $worker=[Reflection.Assembly]::LoadFrom("$Build/mod/TwinCells/TwinCells.SteamWorker.dll")
    $nonce=[Guid]::NewGuid().ToString('N')
    $presence=[Activator]::CreateInstance($worker.GetType('CoopSteamPresenceProposal.PresenceWorker',$true),@($nonce))
    $publisher=[Activator]::CreateInstance($worker.GetType('CoopSteamPresenceProposal.PresencePublisher',$true),@($nonce,'+connect_lobby 1'))
    $request=$publisher.Tick(0,$true)
    $calls=[Collections.Generic.List[string]]::new()
    $waits=[Collections.Generic.List[int]]::new()
    $method=$presence.GetType().GetMethod('Apply')
    $params=@($request,[Func[string,string,bool]]{param($k,$v) $calls.Add($k);return $false})
    if ($method.GetParameters().Count -eq 3) { $params+=[Action[int]]{param($ms) $waits.Add($ms)} }
    $ack=$method.Invoke($presence,$params)
    $null=$method.Invoke($presence,$params)
    if ($waits.Count) { throw "blocking waits requested $waits ms" }
    !$ack.Success -and $ack.Attempts -eq 3 -and $calls.Count -eq 3 -and $publisher.Accept($ack,0,$true) -and
        $null -eq $publisher.Tick(.24,$true) -and $publisher.Tick(.25,$true).Sequence -eq 2
}
Test-Case 'NET NET-16 current PAIR grammar matches protocol notes' {
    $grammar=$assembly.GetType('TwinCells.Pairs.PairExchange',$true).GetField('LootGrammar',$static).GetRawConstantValue()
    $product=$assembly.GetType('TwinCells.Identity.Product',$true)
    $v=$product.GetField('Version',$static).GetRawConstantValue()
    $protocol=$product.GetField('Protocol',$static).GetRawConstantValue()
    $notes=Get-Section 'docs/protocol-changelog.md' "## $v (Beta 1.1, protocol $protocol)" '## 0.5.0-beta.1 (Beta 1 with SL5'
    $notes.Contains($grammar) -and $notes.Contains('LOOT_FENCE|scope|') -and $notes.Contains('QUARANTINE')
}
if ($failed) { throw "B11 LOW failures=$failed" }
'B11 LOW PASS'
