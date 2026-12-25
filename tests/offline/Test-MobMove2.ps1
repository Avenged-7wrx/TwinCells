# Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
# MOBMOVE2 and MOBANIM2 (docs/protocol-113.md, B55). Managed only: no socket, SDK, game or controller.
# Wire: codec, budget, dictionary, epoch gate, mailbox, traffic and cost, once per TC_RX_DECODE_OUTSIDE_LOCK value.
# World: two PetDamage peers through the real receive and animation code. Its text rows also run on a B54 build.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [ValidateSet('WireOff','WireOn','World')][string]$Part)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../..")
if (!$RefDir) { $RefDir = (Get-Content -Raw "$root/build/local.json" | ConvertFrom-Json).RefDir }
if (!$Part) {
    $checks = $failed = 0
    foreach ($name in 'WireOff','WireOn','World') {
        $env:TC_RX_DECODE_OUTSIDE_LOCK = if ($name -eq 'WireOn') { '1' } else { $null }
        $lines = @(& "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Build $Build -RefDir $RefDir -Part $name)
        $lines | ForEach-Object { if ("$_" -like 'FAIL*') { "$_ [$name]" } else { "$name $_" } }
        if ("$($lines[-1])" -notmatch '^MOB-MOVE2 checks=(\d+) passed=\d+ failed=(\d+)$') {
            "FAIL $name ended early (exit $LASTEXITCODE)"
            $failed++
            continue
        }
        $checks += [int]$Matches[1]
        $failed += [int]$Matches[2]
    }
    "MOB-MOVE2 total checks=$checks failed=$failed"
    exit [int]($failed -ne 0)
}

if ($Part -ne 'World') {
    . "$PSScriptRoot/fixtures/RestartFixture.ps1"
    if (!$assembly.GetType('DeadCellsMultiplayerMod.MobMoveBinary')) {
        'FAIL this build has no MOBMOVE2 codec'
        'MOB-MOVE2 checks=1 passed=0 failed=1'
        exit 1
    }
    $work = [IO.Directory]::CreateTempSubdirectory('tc-mob-move2-').FullName
    $null = & "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$work/GameProxy.dll"
    $refs = @('0Harmony','Steamworks.NET','Serilog','ModCore','ModCore.Common','HaxeProxy','HashlinkSharp' | ForEach-Object { "$RefDir/$_.dll" })
    $lib = & "$root/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources @("$PSScriptRoot/fixtures/MobMove2Checks.cs",
        "$PSScriptRoot/fixtures/Move2Wire.cs","$PSScriptRoot/fixtures/ReceiveProbeSink.cs") -References ($refs + "$Build/mod/TwinCells/TwinCells.dll" + "$work/GameProxy.dll")
    $test = $lib.GetType('MobMove2Checks',$true)
    function New-ReadyClient([bool]$steam) {
        $node = New-Client $steam
        Receive-Wire $node $steam 'RESTART|baseline|0|0|0'
        return $node
    }
    function Install-Ordering {
        $hub = $assembly.GetType('TwinCells.Platform.HookHub',$true)
        $network = [Enum]::Parse($assembly.GetType('TwinCells.Platform.ModuleId',$true),'Network')
        $null = $hub.GetMethod('Begin',$static).Invoke($null,@($network))
        [MobMoveQueuePatch]::Install()
        $null = $hub.GetMethod('Commit',$static).Invoke($null,@($network))
    }
    # The B54 sender (21c4369a) wrote this line for Fight(2, 2). The traffic table compares against exactly these rows.
    $golden = 'MOBMOVE|1200,1921.2455378683258,768,1,1874919424,walk~0~1,4323.1235192792,0.00291619805944409,0;1201,1970.8933876551098,768,1,1874919424,,4323.1235192792,0.05841734598778851,0'
    try {
        $text = 'MOBMOVE|' + (($test::Fight(2,2,1874919424) | ForEach-Object { $test::TextRow($_) }) -join ';')
        if ($text -cne $golden) { throw "text baseline differs from the recorded B54 line: $text" }
        'PASS text baseline is the recorded B54 line'
        $test::Codec()
        $test::Prepare()
        foreach ($steam in $false,$true) { $test::Gate((New-ReadyClient $steam),$steam) }
        $test::HostGate((New-TestServer))
        $test::Mailbox((New-ReadyClient $false),$false)
        Install-Ordering
        $test::Mailbox((New-ReadyClient $false),$true)
        $test::Cost((New-ReadyClient $false))
        foreach ($frames in $false,$true) {
            $server = New-TestServer
            $test::Link($server,(New-ReadyClient $true),$frames)
        }
        $test::InstallHost()
        $test::Budget()
        $test::Names()
        $test::Traffic()
    } catch {
        "FAIL $($_.Exception.GetBaseException())"
        exit 1
    }
    exit [int]($test::Finish() -ne 0)
}

# ---- World ----
$private = [IO.Directory]::CreateTempSubdirectory('tc-mob-move2-').FullName
$env:DCCM_OverridePath_CORE_ROOT = "$private/coremod"
$refs = foreach ($name in 'Serilog','Steamworks.NET','HaxeProxy','HashlinkSharp','ModCore.Common','ModCore','GameProxy','0Harmony','HashlinkNET.Bytecode') {
    $null = [Reflection.Assembly]::LoadFrom("$RefDir/$name.dll")
    if ($name -ne 'GameProxy') { "$RefDir/$name.dll" }
}
$dll = (Resolve-Path -LiteralPath "$Build/mod/TwinCells/TwinCells.dll").Path
$product = [Reflection.Assembly]::LoadFrom($dll)
$null = & "$root/build/retarget-gameproxy.ps1" -In "$RefDir/GameProxy.dll" -Out "$private/GameProxy.dll"
$modern = $null -ne $product.GetType('DeadCellsMultiplayerMod.MobMoveBinary')
@'
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using HarmonyLib;

// AnimManager with the parts that the replay uses, after hlboot f1182 (play), f1186 (loop) and f1210 (_update): play drops
// the stack, pushes a clip that runs once and can put a registered transition in front. loop makes the last one endless.
// Step adds genSpeed * speed per level frame, and Mob.postUpdate keeps genSpeed at 0.5 (f1087). A clip that has run out
// leaves the stack with no plays left. One that another play() replaces keeps them.
public static class Animator
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly AnimManager Manager = (AnimManager)RuntimeHelpers.GetUninitializedObject(typeof(AnimManager));
    static readonly ConditionalWeakTable<object, string> texts = new();
    static readonly List<AnimInstance> clips = new();
    static double counter;
    public static int Plays, Loops, FrameCallbacks, Length = 12;
    public static string Transition = "";
    public static bool Boss;
    public static AnimInstance? Top => clips.Count == 0 ? null : clips[0];
    public static AnimInstance? Last => clips.Count == 0 ? null : clips[^1];
    public static string Group => Top?.group is { } text ? text.ToString() : "";
    static Type fields = null!;
    static void Put<T>(object owner, T value, string name) =>
        fields.MakeGenericType(typeof(T)).GetMethod("Set")!.Invoke(null, new object?[] { owner, value, name });
    static void Show()
    {
        var stack = (ArrayObj)RuntimeHelpers.GetUninitializedObject(typeof(ArrayObj));
        Put(stack, new List<object>(clips), "items");
        Put(stack, clips.Count, "length");
        Manager.stack = stack;
    }
    public static void End() { clips.Clear(); counter = 0; Show(); }
    public static void Reset() { Plays = Loops = FrameCallbacks = 0; End(); }
    public static void Step(int frames)
    {
        while (frames-- > 0 && Top is { } clip)
        {
            counter += 0.5 * clip.speed;
            while (counter > 1)
            {
                counter--;
                if (++clip.animCursor < clip.frames.length) continue;
                clip.animCursor = 0;
                if (--clip.plays > 0) continue;
                clips.RemoveAt(0);
                counter = 0;
                Show();
                break;
            }
        }
    }
    // The guest's own script plays something. Not counted, it is no work of the mod.
    public static void Local(string group, int plays, int length)
    {
        End();
        clips.Add(New(Word(group), length));
        Last!.plays = plays;
        Show();
    }
    static dc.String Word(string text)
    {
        var word = (dc.String)RuntimeHelpers.GetUninitializedObject(typeof(dc.String));
        texts.Add(word, text);
        return word;
    }
    static AnimInstance New(dc.String group, int length)
    {
        var clip = (AnimInstance)RuntimeHelpers.GetUninitializedObject(typeof(AnimInstance));
        var frames = (ArrayBytes_Int)RuntimeHelpers.GetUninitializedObject(typeof(ArrayBytes_Int));
        Put(frames, length, "length");
        clip.group = group; clip.frames = frames; clip.plays = 1; clip.speed = 1; clip.animCursor = 0;
        return clip;
    }
    static bool Animate(ref AnimManager __result) { __result = Manager; return false; }
    static bool Text(string __0, ref dc.String __result) { __result = Word(__0); return false; }
    static bool Read(object __instance, ref string __result) { __result = texts.TryGetValue(__instance, out var text) ? text : ""; return false; }
    static bool Play(dc.String __0, ref AnimManager __result)
    {
        Plays++;
        End();
        if (Transition.Length != 0) clips.Add(New(Word(Transition), 8));
        clips.Add(New(__0, Length));
        Show();
        __result = Manager;
        return false;
    }
    static bool Loop(ref AnimManager __result) { Loops++; Last!.plays = 999999; __result = Manager; return false; }
    static bool SetFrame(ref AnimManager __result) { FrameCallbacks++; __result = Manager; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool IsBoss(ref bool __result) { __result = Boss; return false; }
    static bool Empty(ref string __result) { __result = ""; return false; }
    static bool Skip() => false;
    public static void Install(Type sync, Type peers)
    {
        fields = peers.GetNestedType("Fields`1", Any)!;
        var on = peers.GetMethod("FieldsOn", Any)!;
        on.Invoke(null, new object[] { typeof(AnimManager), "stack" });
        on.Invoke(null, new object[] { typeof(AnimInstance), "group reverse speed plays animCursor frames" });
        on.Invoke(null, new object[] { typeof(dc.Entity), "dx dy bdx bdy" });
        var hooks = new Harmony("TwinCells.Offline.MobMove2World");
        void Stub(Type t, string method, string prefix) => hooks.Patch(AccessTools.Method(t, method) ?? throw new MissingMethodException(t.Name, method),
            new HarmonyMethod(typeof(Animator), prefix) { priority = 900 });
        Stub(sync, "BuildHostMobStatePayload", nameof(Empty));
        Stub(sync, "HasValidLivingPlayerCombatTarget", nameof(Yes));
        Stub(sync, "SpriteHasAnimGroup", nameof(Yes));
        Stub(typeof(HSprite), "get__animManager", nameof(Animate));
        Stub(typeof(HSprite), "get_groupName", nameof(Skip));
        Stub(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", nameof(Read));
        Stub(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Text));
        Stub(typeof(AnimManager), "play", nameof(Play));
        Stub(typeof(AnimManager), "loop", nameof(Loop));
        Stub(typeof(AnimManager), "setFrame", nameof(SetFrame));
        Stub(sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!, "IsBossMob", nameof(IsBoss));
        End();
    }
}
'@ | Set-Content -LiteralPath "$private/Animator.cs" -Encoding utf8NoBOM
$sources = @("$PSScriptRoot/fixtures/PetDamageChecks.cs","$private/Animator.cs")
if ($modern) { $sources += "$PSScriptRoot/fixtures/Move2Wire.cs" }
$lib = & "$root/build/gates/Compile-InMemory.ps1" -AsPartsFixture -Sources $sources -References ($refs + "$private/GameProxy.dll" + $dll)
$peer = $lib.GetType('PetDamageChecks',$true)
$anim = $lib.GetType('Animator',$true)
$sync = $product.GetType('DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization',$true)
$any = [Reflection.BindingFlags]'Static,Instance,Public,NonPublic'
$null = $peer.GetMethod('Install',$any).Invoke($null,$null)
$anim::Install($sync,$peer)
$world = $peer.GetMethod('NewWorld',$any).Invoke($null,@($null,$null))
$net = $world.Client.Net
$mob = $world.Replica
$id = $world.NetId
$gen = $sync.GetField('s_levelIdentityToken',$any).GetValue($null)
$targets = $sync.GetField('clientMobTargets',$any).GetValue($null)
$mob.spr = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([dc.libs.heaps.slib.HSprite])
$fast = [NetNode].GetMethod('TryHandleFastPathLine',$any)
$ordered = [NetNode].GetMethod('HandleLine',$any)
$buffer = [NetNode].GetMethod('TryBufferMobTraffic',$any)
$script:passed = $script:failed = 0
function Assert-World([bool]$ok, [string]$name) {
    if ($ok) { $script:passed++; "PASS $name"; return }
    $script:failed++
    $at = $targets[$mob]
    "FAIL $name (x=$($at.X) t=$($at.Time) anim=$($at.AnimPayload) life=$($at.Life) plays=$($anim::Plays) loops=$($anim::Loops))"
}
# The offline text form reaches the same mailbox and apply code. One call is one consumed guest frame.
function Send-Text([string[]]$lines) {
    foreach ($line in $lines) {
        if (!$fast.Invoke($net,@($line,1)) -and !$buffer.Invoke($net,@($line,1))) { $null = $ordered.Invoke($net,@($line,1,$null)) }
    }
    $null = $peer.GetMethod('Frame',$any).Invoke($null,@($world.Client))
}
function Get-Move([double]$time, [string]$clip='') { "MOBMOVE|$id,$(250+$time),168,-1,$gen,$clip,$time,0.1,0" }
function Get-State([double]$time, [string]$clip='', [int]$life=90) { "MOBSTATE|$id,$(250+$time),168,-1,$life,100,$gen,$clip,,,$time,0,0" }
function Test-Target([double]$time, [string]$clip) { $targets[$mob].Time -eq $time -and $targets[$mob].X -eq 250+$time -and $targets[$mob].AnimPayload -ceq $clip }

# Audit A13. A reliable state is retransmitted while newer moves go on. Its pose is old, its animation is news.
Send-Text (Get-State 20 'run~0~1')
Send-Text (Get-Move 32)
Assert-World (Test-Target 32 'run~0~1') 'blank move inherits the animation'
Send-Text (Get-State 31 'hit~0~1' 70)
Assert-World ((Test-Target 32 'hit~0~1') -and $targets[$mob].Life -eq 70) 'A13: a late state still delivers its animation and HP under the newer pose'
Send-Text (Get-State 30 'old~0~1' 60)
Assert-World (Test-Target 32 'hit~0~1') 'an older state cannot take the animation back'
Send-Text (Get-Move 40)
Send-Text (Get-Move 39 'atk~0~1')
Assert-World (Test-Target 40 'atk~0~1') 'a reordered move delivers its animation and never its pose'
Send-Text (Get-Move 38 'hit~0~1')
Assert-World (Test-Target 40 'atk~0~1') 'an older edge is dropped after the drain'
Send-Text (Get-State 50 'stun~0~1')
Send-Text (Get-Move 50 'walk~0~1')
Assert-World (Test-Target 50 'stun~0~1') 'a reliable animation wins an exact tie'
Send-Text (Get-Move 51 'walk~0~1')
Assert-World (Test-Target 51 'walk~0~1') 'the next move wins again'
Send-Text (Get-Move 55 'idle~0~1')
Send-Text (Get-State 52 'run~0~1'),(Get-State 56)
Assert-World (Test-Target 56 'idle~0~1') 'an animation inherited inside a batch keeps the time of its own row'
Send-Text (Get-Move 0 'late~0~1')
Assert-World (Test-Target 56 'idle~0~1') 'an untimed move cannot replace timed values'
Send-Text (Get-Move 59 'hit~0~1'),(Get-State 60 'run~0~1'),(Get-Move 61)
Assert-World (Test-Target 61 'run~0~1') 'a state between a change and its fold wins'

if ($modern) {
    $wire = $lib.GetType('Move2Wire',$true)
    $wire::OpenGate(1,$gen)
    function New-Row([double]$time, [int]$slot=0, [int]$flags=0, [int]$frame=0) { $wire::Row($id,250+$time,168,-1,$time,0.1,0,$slot,$flags,$frame,$gen) }
    function Get-Wire([object[]]$rows) { $wire::Line(1,[NetNode+MobMoveSnapshot[]]$rows) }
    function Show-Clip { $sync.GetMethod('ApplyAnimPayload',$any).Invoke($null,@($mob,$targets[$mob].AnimPayload)) }
    Send-Text ($wire::Anim(1,'swing~0~1')),($wire::Anim(2,'walk~0~1'))
    $anim::Reset()
    Send-Text (Get-Wire (New-Row 70 1 4 5))
    $shown = Show-Clip
    Assert-World ((Test-Target 70 'swing~0~1') -and $shown -and $anim::Group -ceq 'swing' -and $anim::Plays -eq 1 -and !$anim::Loops -and
        $anim::Top.animCursor -eq 5 -and !$anim::FrameCallbacks) 'one-shot starts at its frame, without a loop or a frame callback'
    Send-Text (Get-Wire (New-Row 71 1 4 6))
    $repeat = Show-Clip
    Send-Text (Get-Wire (New-Row 72))
    $empty = Show-Clip
    $anim::End()
    Send-Text (Get-State 73 'swing~0~1')
    $keyframe = Show-Clip
    Assert-World (!$repeat -and !$empty -and !$keyframe -and $anim::Plays -eq 1) 'repeat, empty row and keyframe never restart a one-shot'
    Send-Text (Get-Wire (New-Row 74 2 2))
    $shown = Show-Clip
    Assert-World ($shown -and $anim::Plays -eq 2 -and $anim::Loops -eq 1 -and $anim::Top.animCursor -eq 0) 'the loop bit loops'
    Send-Text (Get-Wire (New-Row 75 1 4 12))
    $null = Show-Clip
    Assert-World ($anim::Plays -eq 3 -and $anim::Loops -eq 1 -and $anim::Top.animCursor -eq 0) 'a frame outside the local clip is ignored'
    Send-Text (Get-State 76 'dance~0~1')
    $null = Show-Clip
    Assert-World ($anim::Plays -eq 4 -and $anim::Loops -eq 2) 'a clip that only a reliable state names loops as before'
    Send-Text (Get-Wire (New-Row 76.5 1 4 2))
    Send-Text (Get-State 77 'swing~0~1')
    $null = Show-Clip
    Assert-World ($anim::Plays -eq 5 -and $anim::Loops -eq 2 -and $anim::Top.animCursor -eq 2) 'a keyframe for the same clip keeps what the move said about it'
    Send-Text (Get-State 77.2 'walk~0~1')
    $null = Show-Clip
    Send-Text (Get-Wire (New-Row 77.5 1 4 3)),(Get-State 77.7 'swing~0~1')
    $null = Show-Clip
    Assert-World ($anim::Plays -eq 7 -and $anim::Loops -eq 3 -and $anim::Top.animCursor -eq 3) 'a keyframe in the same guest frame does not hide how the clip plays'
    # A registered transition plays first. Frame and speed belong to the clip behind it.
    $anim::Transition = 'turn'
    Send-Text ($wire::Anim(3,'dash~0~0.8'))
    Send-Text (Get-Wire (New-Row 78 3 4 7))
    $null = Show-Clip
    Assert-World ($anim::Group -ceq 'turn' -and $anim::Top.animCursor -eq 0 -and $anim::Top.speed -eq 1 -and
        $anim::Last.animCursor -eq 7 -and $anim::Last.speed -eq 0.8) "a transition keeps its own start (cursor $($anim::Top.animCursor), $($anim::Last.animCursor))"
    $anim::Transition = ''
    Send-Text (Get-Wire (New-Row 79 1 4 2))
    $null = Show-Clip

    # Definition behind motion.
    Send-Text (Get-Wire (New-Row 80 5 2))
    Assert-World (Test-Target 80 'swing~0~1') 'unknown slot applies the pose only'
    Send-Text (Get-Wire (New-Row 81))
    Send-Text ($wire::Anim(5,'run~0~0.8'))
    Assert-World (Test-Target 81 'run~0~0.8') 'late definition changes the animation, not the newer pose'
    Send-Text (Get-Wire (New-Row 82 6))
    Send-Text (Get-State 83 'stun~0~1')
    Send-Text ($wire::Anim(6,'jump~0~1'))
    Assert-World (Test-Target 83 'stun~0~1') 'an authoritative animation in between retires the late one'
    Send-Text (Get-Wire (New-Row 84 7))
    $token = $sync.GetField('s_levelIdentityToken',$any)
    $token.SetValue($null,$gen+1)
    Send-Text ($wire::Anim(7,'jump~0~1'))
    $token.SetValue($null,$gen)
    Assert-World (Test-Target 84 'stun~0~1') 'a late animation never crosses into another world'
    Send-Text (Get-Wire (New-Row 85 8))
    $dead = $sync.GetField('s_acceptedDeaths',$any).GetValue($null)
    $null = $dead.Add($id)
    Send-Text ($wire::Anim(8,'jump~0~1'))
    $null = $dead.Remove($id)
    Assert-World (Test-Target 85 'stun~0~1') 'a late animation never reaches a dead birth'

    # The change and its first repeat are lost. The second repeat, or a state for a mob at rest, repairs it.
    Send-Text ($wire::Anim(9,'windup~0~1'))
    Send-Text (Get-Wire (New-Row 92 9))
    Assert-World (Test-Target 92 'windup~0~1') 'the second repeat alone delivers the change'
    Send-Text (Get-State 100 'rest~0~1')
    Assert-World (Test-Target 100 'rest~0~1') 'a keyframe repairs a mob that never moves again'

    # A boss falls back to a local clip after a one-shot. Repairing that would show the action twice.
    $anim::Boss = $true
    $force = $sync.GetMethod('ApplyBossAnimPayloadForce',$any)
    $applied = $sync.GetField('clientLastAppliedAnimPayloadByMob',$any).GetValue($null)
    function Show-Boss {
        $result = "$($force.Invoke($null,@($mob,$targets[$mob].AnimPayload)))"
        if ($result -ne 'Failed') { $applied[$mob] = $targets[$mob].AnimPayload }
        return $result
    }
    # Every level frame, as Mob.postUpdate does. The boss result of the last one counts.
    function Step-Level([int]$frames) {
        for ($i = 0; $i -lt $frames; $i++) {
            $world.Client.Level.ftime += 1
            $anim::Step(1)
            $result = Show-Boss
        }
        return $result
    }
    $anim::Reset()
    Send-Text (Get-Wire (New-Row 110 1 4 5))
    $first = Show-Boss
    $during = Step-Level 23
    $running = $anim::Group
    $null = Step-Level 7
    $anim::Local('idle',999999,30)
    $after = Step-Level 30
    Assert-World ($first -ceq 'Changed' -and $during -ceq 'Unchanged' -and $running -ceq 'swing' -and $after -ceq 'Unchanged' -and $anim::Plays -eq 1 -and
        !$anim::Loops -and !$anim::FrameCallbacks) "boss one-shot plays once and never seeks ($first $during $after)"
    Send-Text (Get-Wire (New-Row 111 2 2))
    $null = Show-Boss
    $null = Step-Level 30
    $anim::Local('idle',999999,30)
    $looped = Show-Boss
    Assert-World ($looped -ceq 'Changed' -and $anim::Plays -eq 3 -and $anim::Loops -eq 2) "a boss loop is still repaired after a local change ($looped)"
    $anim::Length = 60
    Send-Text (Get-Wire (New-Row 112 1))
    $again = Show-Boss
    Assert-World ($again -ceq 'Changed' -and $anim::Plays -eq 4) "the same one-shot plays again after another clip ($again)"

    # A mob plays 60 entries in about 120 level frames. A local clip before that end is drift, a later one is not.
    $null = Step-Level 70
    $anim::Local('idle',999999,30)
    $early = Show-Boss
    Assert-World ($early -ceq 'Changed' -and $anim::Group -ceq 'swing' -and $anim::Plays -eq 5) "a local clip in the middle of a boss one-shot is repaired ($early)"
    $null = Step-Level 125
    $anim::Local('idle',999999,30)
    $late = Show-Boss
    Assert-World ($late -ceq 'Unchanged' -and $anim::Plays -eq 5) "a local clip after its end is not ($late)"
    $anim::Length = 12

    # The guest's own copy of the boss script can show the host's clip already. Then nothing is played, but it is still the
    # clip that counts, not the one-shot before it.
    Send-Text ($wire::Anim(10,'spin~0~1'))
    Send-Text (Get-Wire (New-Row 113 10 2))
    $anim::Local('spin',999999,12)
    $found = Step-Level 40
    $anim::Local('idle',999999,30)
    $lost = Show-Boss
    Assert-World ($found -ceq 'Unchanged' -and $lost -ceq 'Changed' -and $anim::Plays -eq 6 -and $anim::Loops -eq 3) "a loop that the guest already showed is repaired after a local change ($found $lost)"
    Send-Text (Get-Wire (New-Row 114 1))
    $anim::Local('swing',1,12)
    $found = Step-Level 30
    $anim::Local('idle',999999,30)
    $done = Step-Level 30
    Assert-World ($found -ceq 'Unchanged' -and $done -ceq 'Unchanged' -and $anim::Plays -eq 6) "a one-shot that the guest played itself is not repeated ($found $done)"
    Send-Text (Get-Wire (New-Row 115 2 2))
    $anim::Local('walk',1,12)
    $null = Step-Level 24
    $before = $anim::Plays
    $null = Step-Level 6
    Assert-World ($before -eq 6 -and $anim::Plays -eq 7 -and $anim::Loops -eq 4 -and $anim::Group -ceq 'walk') "a host loop goes on after the guest's single run of it ($before)"

    # play() can put a registered transition in front. The clip behind it decides about the end.
    $anim::Transition = 'turn'
    Send-Text (Get-Wire (New-Row 116 1))
    $null = Show-Boss
    $null = Step-Level 19
    $behind = $anim::Group
    $anim::Transition = ''
    $anim::Local('idle',999999,30)
    $null = Step-Level 2
    Assert-World ($behind -ceq 'swing' -and $anim::Group -ceq 'swing' -and $anim::Plays -eq 9) "the end of a transition is not the end of the clip ($behind $($anim::Group))"

    # What the host says about the clip that is playing now.
    $cue = $sync.GetMethod('ReadHostMoveCue',$any)
    function Read-Cue([string]$payload='x~0~1') {
        $row = @($world.HostEnemy,[NetNode+MobMoveSnapshot]::new(1,1,2,1,$payload,$gen,5,0,0))
        $null = $cue.Invoke($null,$row)
        foreach ($name in 'AnimFlags','AnimFrame') { [NetNode+MobMoveSnapshot].GetProperty($name,$any).GetValue($row[1]) }
    }
    $world.HostEnemy.spr = $mob.spr
    $anim::Top.animCursor = 7
    $single = @(Read-Cue)
    $anim::Top.plays = 999990
    $loop = @(Read-Cue)
    $blank = @(Read-Cue '')
    $anim::End()
    $rest = @(Read-Cue)
    Assert-World ("$single" -ceq '4 7' -and "$loop" -ceq '6 7' -and "$blank" -ceq '0 0' -and "$rest" -ceq '0 0') "host reads loop and frame, a finished clip says neither ($single, $loop, $blank, $rest)"
} else {
    'FAIL this build has no MOBMOVE2 animation path'
    $script:failed++
}
"MOB-MOVE2 checks=$($script:passed+$script:failed) passed=$script:passed failed=$script:failed"
exit [int]($script:failed -ne 0)
