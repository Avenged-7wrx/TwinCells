[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$HlbootDat, [switch]$PairOnly)
$ErrorActionPreference = 'Stop'
$cases = 'firstload','firstload-deferred','firstload-creating','pt3r','rune','rune-title','rune-rejoin','countdown-wrapper','queued','tcp','tcp-handshake','tcp-complete',
    'latejoin','latejoin-spawn','abort-lobby','abort-loading','abort-run','solo-continue','solo-continue-ru','solo-continue-pair',
    'solo-continue-invite','abort-invite','invites','steam','watermark','boss-fresh','boss-return','boss-before-hero','host','counts',
    'lan-stalled-id','lan-bad-id','steam-drop','steam-stays','steam-drop-fail','transfer-pt3r','transfer-before-begin'
$failed = @()
if ($PairOnly) { $cases = @() }
$private = [IO.Directory]::CreateTempSubdirectory('tc-exit-pair-').FullName
if ($cases) {
    $Build = (Resolve-Path -LiteralPath $Build).Path
    if ($RefDir) { $RefDir = (Resolve-Path -LiteralPath $RefDir).Path }
}
foreach ($case in $cases) {
    # A fresh process and working directory per case. Native substitutes, game queue and lobby are static.
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SessionTeardown.ps1" -Build $Build -RefDir $RefDir -Scenario $case
    if ($LASTEXITCODE) { $failed += $case }
}

# Use the existing native substitutes and friend assembly in a fresh process. Hold the real writer
# immediately before the durable WAITING rename and count the native capture and title calls.
$source = Join-Path $private 'PairExitRaces.cs'
[IO.File]::WriteAllText($source, @'
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DeadCellsMultiplayerMod;
using TwinCells.Pairs;

public static partial class PairNativeFixture
{
    static Action raceWrite, raceTitle, beforeDepartureCheck;
    public static bool RaceDeparture() { beforeDepartureCheck?.Invoke(); return true; }
    public static bool RaceWrite(ref bool __result) { raceWrite(); __result=true; return false; }
    public static bool RaceTitle() { raceTitle(); return SmokeExit(); }

    static void RacePump()
    {
        using (MainThreadPump.EnterFrame()) MainThreadPump.ProcessNetworkFrame();
        MainThreadPump.ProcessMainThreadQueue();
    }

    // Keep the host worker, LAN identity exchange and production bind callback. Replace the socket only.
    static readonly System.Collections.Concurrent.ConcurrentQueue<string> pairLines=new();
    public static bool RacePins(ref string __result) { __result=Path.Combine(root,LobbySession._playerId,"peers"); return false; }
    public static bool RaceSend(string __1,ref Task __result)
    {
        pairLines.Enqueue(__1.TrimEnd()); __result=Task.CompletedTask; return false;
    }

    static void Reconnect(NetNode net, PairSession pair, bool same, bool inRun=false)
    {
        var client=Blank<NetNode.ClientConnection>();
        client.TryCompleteHandshake();
        var clients=(System.Collections.IDictionary)typeof(NetNode).GetField("_clients",All).GetValue(net);
        clients[2]=client;
        LobbySession._playerId=pair.Players.Local.Value[4..];
        string Next(string prefix)
        {
            string line=null;
            if (!SpinWait.SpinUntil(()=>net.PairFailed || (line=pairLines.FirstOrDefault(x=>x.StartsWith(prefix)))!=null,5000)
                || net.PairFailed) throw new Exception("reconnect failed at "+prefix+": "+net.PairPanel.Detail);
            return line;
        }
        try
        {
            pairLines.Clear();
            net.StartPair();
            var peer=same ? pair.Players.Peer : PlayerId.Lan(Guid.NewGuid());
            string guestDir=Path.Combine(root,peer.Value[4..]);
            using var guest=new PairProof(false,LanIdentity.Open(guestDir,peer.Value[4..]),Path.Combine(guestDir,"peers"));
            string proof=guest.Identify(PairWire.Fields(Next("PAIR_ID|")));
            net.PairCommand(x=>{ x.Receive(guest.Id); x.Receive(proof); });
            var head=PairWire.Fields(Next("PAIR_HEAD|"));
            var safe=PairWire.Fields(Next("PAIR_SAFE|"));
            if (net.CurrentPairLink.Boundary!=(inRun ? null : "lobby") || PairMode.Current.Players.Peer!=peer ||
                (PairMode.Bound==pair)!=same || head[4]!=(same ? "1" : "0"))
                throw new Exception("wrong session, boundary or WAITING after reconnect");
            // The guest reads from this line whether the host waits in the lobby or still plays.
            if (safe[4]!=(inRun ? "-" : "lobby")) throw new Exception("the host in the "+(inRun ? "run" : "lobby")+" announces the window "+safe[4]);
        }
        finally
        {
            net.RetirePair(client);
            clients.Remove(2);
            if (!PairMode.Retiring.Wait(5000)) throw new Exception("reconnect worker did not retire");
        }
    }

    // Boot.onExit shuts Steam down before the process exits. Run what the mod has hooked on that call. An older build has
    // no hook. "steam=False" means that the client was left loaded.
    static string SteamQuit()
    {
        bool closed=false;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        dc.steam.Hook__Api.orig_shutdown orig=()=>closed=true;
        var hook=typeof(ModEntry).GetMethods(All).SingleOrDefault(m=>m.GetParameters() is [var p] && p.ParameterType==typeof(dc.steam.Hook__Api.orig_shutdown));
        if (hook==null) orig(); else hook.Invoke(null,new object[]{orig});
        return $"hooked={hook!=null} steam={closed} hookMs={clock.ElapsedMilliseconds}";
    }

    // The window is closed in a pair run: Main.onExit has saved in this frame, then comes the Steam shutdown, then the real
    // exit of this process with its handlers. The last handler writes down what they have left on the disk.
    public static void ExitQuit(string directory, string which)
    {
        root=directory;
        Install();
        Stub(typeof(LobbySession),"IsInActualRun",nameof(SmokeInRun));
        Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",nameof(SmokeLanguage));
        bool host=which.StartsWith("quit-host"), loot=which.EndsWith("loot"), inRun=!which.EndsWith("lobby");
        LobbySession._log=new Serilog.LoggerConfiguration().WriteTo.Sink(new SmokeLog()).CreateLogger();
        var net=LobbySession.NetRef=(NetNode)Activator.CreateInstance(typeof(NetNode),true);
        typeof(NetNode).GetField("_role",All).SetValue(net,host ? NetRole.Host : NetRole.Client);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(net,false);
        typeof(NetNode).GetProperty("PairLock",All).GetValue(net);
        LobbySession._role=host ? NetRole.Host : NetRole.Client;
        LobbySession._inActualRun=inPairWorld=inRun;
        // In the order of the game: the mod starts, then the player selects Pair in the lobby (PairNativeIO.Select).
        typeof(ModEntry).GetMethod("EnsureSteamProcessExitHook",All).Invoke(null,null);
        AppDomain.CurrentDomain.ProcessExit+=typeof(PairNativeIO).GetMethod("ProcessClosing",All).CreateDelegate<EventHandler>();
        var world=Guid.NewGuid().ToString("N");
        PairMode.Request();
        var pair=PairMode.Bind(root,new(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid())),host);
        pair.AcceptPlay("-",world,false,loot ? 17 : 0);
        typeof(NetNode).GetField("_pairLink",All).SetValue(net,new NetNode.PairLink(new object()));
        int durable=0;
        pair.Store.Checkpoint=point=>{
            if (point=="before-waiting") Thread.Sleep(400);
            if (point=="after-waiting") Interlocked.Increment(ref durable);
        };
        var game=nativeGame=Player(4);
        Populated(game,"Ossuary",13);
        if (inRun)
        {
            PairNativeIO.RestoreReady(game,game.hero);
            game.data.money=806;
            var summary=new PairSummary("Ossuary",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,loot ? 1 : 0);
            if (host) pair.Save([2],summary,NativeHero.Capture(pair.Players.Local,game),loot:loot ? new(1,17,7) : null,
                proof:loot ? new(Guid.NewGuid(),new string('a',64)) : null);
            else PairNativeIO.CaptureDepartingGuest(game.user); // SaveWorld
        }
        var question=new PairConfirmation(Guid.NewGuid(),new string('a',64),pair.Players.Peer.Value,world,1,true,new("Ossuary",17,4,2,false,""));
        string quit="";
        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>{
            string left=(typeof(PairStore).GetMethod("Departure",All).Invoke(pair.Store,new object[]{question}) as HeroRecord)?.Fields.Money.ToString() ?? "none";
            bool saved=pair.Store.Waiting()?.Files[PairStore.World][0]==2;
            File.WriteAllText(Path.Combine(root,"shutdown.txt"),$"{quit} started={ModEntry.ProcessExitStarted} bound={PairMode.Bound!=null} leaseFree={pair.Store.Closed} saved={saved}/{durable} departure={left}");
        };
        quit=SteamQuit();
        Environment.Exit(0);
    }

    public static void ExitRaces(string directory, string exitCase)
    {
        // "shutdown" ends the process under a host who waits for his writer. "shutdown-quit" takes the way through Boot.onExit.
        bool shutdown=exitCase.StartsWith("shutdown");
        root=directory;
        Install();
        Properties(typeof(dc.libs.Process),"paused destroyed");
        Stub(typeof(LobbySession),"IsInActualRun",nameof(SmokeInRun));
        Stub(typeof(LobbySession),"ForceExitToMainMenu",nameof(RaceTitle));
        Stub(typeof(dc.Main),"get_Class",nameof(SmokeMainClass));
        Stub(typeof(dc._Main),"get_ME",nameof(SmokeMain));
        Stub(typeof(dc.Main),"writeSave",nameof(RaceWrite));
        Stub(typeof(LobbySession),"get_PairPins",nameof(RacePins));
        Stub(typeof(NetNode),"SendLineToClientSafe",nameof(RaceSend));
        Stub(smokeLoot,"DepartureSaved",nameof(RaceDeparture));
        Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",nameof(SmokeLanguage));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PushSystemMessage",nameof(SmokeNotice));
        var net=LobbySession.NetRef=(NetNode)Activator.CreateInstance(typeof(NetNode),true);
        typeof(NetNode).GetField("_role",All).SetValue(net,NetRole.Host);
        typeof(NetNode).GetField("_useSteamTransport",All).SetValue(net,false);
        typeof(NetNode).GetProperty("PairLock",All).GetValue(net);
        LobbySession._inActualRun=true;
        LobbySession._role=NetRole.Host;
        var link=typeof(NetNode).GetField("_pairLink",All);
        var main=Environment.CurrentManagedThreadId;
        try
        {
            int failed=0;
            foreach (var scenario in shutdown ? new[]{"shutdown"} : new[]{"ordered","new-run","leave","failure",
                "restart-first","restart-last","loot","loot-wrong-cut","loot-recovery","link","net","retire","back-in-run",
                "other-peer","loot-retire","loot-retire-wrong-cut","loot-retire-at-check"})
            {
                LobbySession.NetRef=net;
                RunLaunchCoordinator.OnRoleChanged(NetRole.None,NetRole.Host);
                void Launch(int sequence) => RunLaunchCoordinator.CreateOrReuseHostDescriptor(
                    17,sequence,LiveKind,"PrisonStart",null,0,0,0,1,2,0);
                Launch(1);
                link.SetValue(net,new NetNode.PairLink(new object()));
                LobbySession.ClearStorageNotice();
                smokeNotices.Clear();
                inPairWorld=true;
                titleCalls=0;
                var game=nativeGame=Player(2);
                var players=new PairIdentity(PlayerId.Lan(Guid.NewGuid()),PlayerId.Lan(Guid.NewGuid()));
                PairMode.Request();
                var pair=PairMode.Bind(root,players,true);
                bool loot=scenario.StartsWith("loot");
                pair.AcceptPlay("-",Guid.NewGuid().ToString("N"),false,loot ? 17 : 0);
                var hero=NativeHero.Capture(players.Local,game);
                void Save(byte mark) => pair.Save([mark],new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O")),hero);
                int writes=0, started=0, durable=0, atTitle=-1, titleThread=0, writeThread=0;
                raceWrite=()=>{
                    writeThread=Environment.CurrentManagedThreadId;
                    if (++writes==1 && scenario=="ordered") LobbySession.PairReturnToTitle();
                    Save(2);
                };
                raceTitle=()=>{ atTitle=Volatile.Read(ref durable); titleThread=Environment.CurrentManagedThreadId; };
                void Require(bool ok,string why) { if (!ok) throw new Exception(scenario+": "+why); }
                void Until(Func<bool> done,string why) =>
                    Require(SpinWait.SpinUntil(()=>{ RacePump(); return done(); },5000),why);
                using var first=new ManualResetEventSlim();
                using var release=new ManualResetEventSlim();
                using var last=new ManualResetEventSlim();
                using var finish=new ManualResetEventSlim();
                var clock=System.Diagnostics.Stopwatch.StartNew();
                var log=new SmokeLog();
                if (shutdown)
                {
                    LobbySession._log=new Serilog.LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
                    AppDomain.CurrentDomain.ProcessExit+=(_,_)=>{ clock.Restart(); release.Set(); };
                    typeof(ModEntry).GetMethod("EnsureSteamProcessExitHook",All).Invoke(null,null);
                }
                pair.Store.Checkpoint=point=>{
                    if (point=="after-waiting")
                    {
                        Interlocked.Increment(ref durable);
                        if (scenario=="loot-recovery") throw new IOException("fault after durable cut");
                    }
                    if (point!="before-waiting") return;
                    int n=Interlocked.Increment(ref started);
                    if (n==1)
                    {
                        first.Set();
                        if (!release.Wait(10000)) throw new IOException("host stalled on first save");
                        if (shutdown) Thread.Sleep(3200); // exceeds the generic transport shutdown budget
                        if (scenario=="failure") throw new IOException("exit disk refusal");
                    }
                    if (n==3)
                    {
                        last.Set();
                        if (!finish.Wait(10000)) throw new IOException("host stalled on next save");
                    }
                };
                try
                {
                    if (scenario=="back-in-run")
                    {
                        // No EXIT. The connection dropped, and the guest is back while the host plays on.
                        release.Set(); Save(1); pair.Flush();
                        net.RetirePair(net.CurrentPairLink.Peer);
                        Reconnect(net,pair,true,inRun:true);
                        Require(inPairWorld && titleCalls==0,"the run did not go on");
                        Console.WriteLine($"PASS PAIR exit {scenario}");
                        continue;
                    }
                    if (scenario=="ordered") { Save(1); Require(first.Wait(5000),"prior save never started"); }
                    if (loot)
                    {
                        // Model an already captured full departure. EXIT arrives while SaveDraft is
                        // writing its matching (or different) proof. Neither case may invoke writeSave.
                        var run=Activator.CreateInstance(smokeLoot,All,null,new object[]{net,pair.CoopId},null);
                        smokeLoot.GetField("current",All).SetValue(null,run);
                        var channel=smokeLoot.GetField("channel",All).GetValue(run);
                        channel.GetType().GetField("scope",All).SetValue(channel,"floor");
                        var field=smokeLoot.GetField("departure",All);
                        var d=Activator.CreateInstance(field.FieldType,All,null,
                            new object[]{pair,net.CurrentPairLink,"floor",1L,0L},null);
                        var cut=Guid.NewGuid();
                        field.FieldType.GetField("Cut",All).SetValue(d,scenario.EndsWith("wrong-cut") ? Guid.NewGuid() : cut);
                        field.FieldType.GetField("Saved",All).SetValue(d,true);
                        field.SetValue(run,d);
                        pair.Save([2],new("PrisonCourtyard",17,4,2,false,DateTimeOffset.UtcNow.ToString("O"),2,1),
                            hero,loot:new(1,17,7),proof:new(cut,new string('a',64)));
                        Require(first.Wait(5000),"loot draft never started");
                    }
                    if (scenario=="restart-first") LobbySession.PausePairRestart(net,"restart-1");
                    LobbySession.PairReturnToTitle();
                    Require(first.Wait(5000) && titleCalls==0 && game.paused &&
                        (loot ? writes==0 && pair.Captures==1 : writes==1 && writeThread==main),
                        "wrong capture or early title with the writer held");
                    Require(smokeNotices.Count==1 && smokeNotices[0].StartsWith("Saving pair progress"),"missing saving hint");
                    smokeNotices.Clear();
                    if (shutdown)
                    {
                        // Observe after both production hooks. No manual Flush, pump, Leave or fixture cleanup.
                        var writer=pair.ExitWriter;
                        string quit="";
                        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>{
                            bool saved=writer.IsCompletedSuccessfully && Volatile.Read(ref durable)==1 &&
                                pair.Store.Waiting()?.Files[PairStore.World][0]==2;
                            File.WriteAllText(Path.Combine(root,"shutdown.txt"),
                                $"{quit}started={ModEntry.ProcessExitStarted} saved={saved} title={titleCalls} ms={clock.ElapsedMilliseconds} "+
                                string.Join(" ",log.Lines.Where(x=>x.Contains("[PAIR]"))));
                        };
                        if (exitCase=="shutdown-quit") quit=SteamQuit()+" ";
                        Environment.Exit(0);
                    }
                    if (scenario=="ordered")
                    {
                        LobbySession.PairReturnToTitle();
                        Require(writes==1 && pair.Captures==2,"duplicate or reentrant EXIT captured twice");
                        Save(3);
                    }
                    if (scenario=="restart-last") LobbySession.PausePairRestart(net,"restart-2");
                    if (scenario=="restart-first") {
                        LobbySession.FinishPairRestart(net);
                        Require(game.paused,"restart released the exit hold");
                    }
                    if (scenario=="new-run" || scenario.StartsWith("restart"))
                    {
                        // Same session, seed, world and native Game. Only the launch identity changes.
                        RunLaunchCoordinator.RetirePairLaunch(net.CurrentPairLink);
                        Launch(2);
                    }
                    if (scenario=="link") link.SetValue(net,new NetNode.PairLink(new object()));
                    if (scenario=="net") LobbySession.NetRef=(NetNode)Activator.CreateInstance(typeof(NetNode),true);
                    void DropLink()
                    {
                        net.RetirePair(net.CurrentPairLink.Peer);
                        RunLaunchCoordinator.OnRemoteDisconnected(NetRole.Host);
                        Require(net.CurrentPairLink==null && PairMode.Bound==pair,"retirement did not preserve the run");
                        if (loot) smokeLoot.GetField("current",All).SetValue(null,null);
                    }
                    // The reader can retire the link between the pump's comparison and DepartureSaved.
                    if (scenario=="loot-retire-at-check") beforeDepartureCheck=DropLink;
                    else if (scenario=="retire" || scenario=="other-peer" || scenario.StartsWith("loot-retire")) DropLink();
                    if (scenario=="leave")
                    {
                        clock.Restart();
                        PairMode.Leave();
                        Require(clock.ElapsedMilliseconds<500 && !PairMode.Enabled && PairMode.Bound==null && !PairMode.Retiring.IsCompleted,
                            "leaving waited for the blocked writer or released the lease early");
                    }
                    RacePump();
                    Require(titleCalls==0 && durable==0 && started==1,"first save was overtaken");
                    release.Set();
                    if (scenario=="ordered")
                    {
                        Until(()=>last.IsSet,"next save never reached WAITING");
                        Require(!SpinWait.SpinUntil(()=>{ RacePump(); return titleCalls!=0; },100) &&
                            durable==2 && pair.Store.Waiting().Files[PairStore.World][0]==2,
                            "host exited with a newer save pending or lost the exit checkpoint");
                        finish.Set();
                    }
                    if (scenario=="leave")
                    {
                        Require(PairMode.Retiring.Wait(5000),"lease did not retire");
                        PairMode.Request();
                        var reopened=PairMode.Bind(root,players,true);
                        Require(reopened.Store.Waiting().Files[PairStore.World][0]==2,"lost retiring checkpoint");
                    }
                    if (scenario=="loot-recovery")
                    {
                        Until(()=>smokeNotices.Count!=0,"lost post-rename failure");
                        Require(durable==1 && titleCalls==0 && !game.paused,"first exit ignored writer fault");
                        LobbySession.PairReturnToTitle();
                        Require(titleCalls==1 && writes==0 && pair.Captures==1,"verified WAITING could not be retried");
                    }
                    else if (scenario.EndsWith("wrong-cut"))
                    {
                        Until(()=>smokeNotices.Count!=0,"wrong cut was not refused");
                        Require(durable==1 && inPairWorld && !game.paused && titleCalls==0,"wrong cut accepted");
                    }
                    else if (scenario=="new-run" || scenario=="leave" || scenario.StartsWith("restart"))
                    {
                        if (scenario=="restart-last")
                        {
                            Until(()=>!pair.ExitPending,"stale exit did not cancel");
                            Require(game.paused,"exit released the restart hold");
                            LobbySession.FinishPairRestart(net);
                        }
                        Until(()=>durable==1 && !game.paused,"stale exit left the host paused");
                        Require(titleCalls==0 && smokeNotices.Count==0 && inPairWorld,"stale exit reached current owner");
                    }
                    else
                    {
                        if (scenario=="failure")
                        {
                            Until(()=>smokeNotices.Count!=0,"writer failure was not reported");
                            Require(inPairWorld && !game.paused && titleCalls==0 && durable==0,"refused exit tore down the run");
                            LobbySession.PairReturnToTitle();
                        }
                        Until(()=>titleCalls!=0 || !pair.ExitPending,"durable exit never reached the pump");
                        RacePump();
                        Require(!inPairWorld && !game.paused,"durable exit left the host in the run");
                        if (scenario=="loot-retire-at-check") Require(net.CurrentPairLink==null,"retirement not exercised");
                        int expected=scenario=="ordered" ? 3 : 1;
                        Require(titleThread==main && titleCalls==1 && atTitle==expected && durable==expected &&
                            pair.Store.Waiting().Files[PairStore.World][0]==(scenario=="ordered" ? 3 : 2),
                            "title was early, duplicated, off-thread or used a stale checkpoint");
                        if (scenario=="retire" || scenario=="other-peer")
                        {
                            LobbySession.ReturnPairToLobby(net);
                            Reconnect(net,pair,scenario=="retire");
                        }
                    }
                    Console.WriteLine($"PASS PAIR exit {scenario} writes={writes} durable={durable} title={titleCalls}");
                }
                catch (Exception ex) { failed++; Console.WriteLine($"FAIL PAIR exit {scenario} {ex}"); }
                finally
                {
                    beforeDepartureCheck=null;
                    release.Set(); finish.Set();
                    smokeLoot.GetField("current",All).SetValue(null,null);
                    PairMode.Leave();
                    PairMode.Retiring.GetAwaiter().GetResult();
                }
            }
            if (failed!=0) throw new Exception($"PAIR exit scenarios failed: {failed}");
        }
        finally { foreach (var p in Buffers) Marshal.FreeHGlobal(p); }
    }
}
'@)
$extra = @()
if ($HlbootDat) { $extra += @('-HlbootDat',$HlbootDat) }
$child = @('-NoProfile','-File',"$PSScriptRoot/Test-PairNative.ps1",'-Build',$Build,'-RefDir',$RefDir,'-ExitRaceSource',$source) + $extra
& (Join-Path $PSHOME 'pwsh.exe') @child -WorkDir $private
if ($LASTEXITCODE) { $failed += 'pair' }
$cases += 'pair'
# What the ProcessExit handlers leave on the disk. Behind the Steam shutdown the teardown has already released the pair, and
# a writer that is slower than the teardown keeps the Steam client loaded and still gets its 8 s.
$exits = [ordered]@{
    'shutdown' = '^started=True saved=True title=0 .*checkpoint durable'
    'shutdown-quit' = '^hooked=True steam=False hookMs=2\d{3} started=True saved=True title=0 .*checkpoint durable'
    'quit-host' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=True/1 departure=none$'
    'quit-host-loot' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=True/1 departure=none$'
    'quit-host-lobby' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=False/0 departure=none$'
    'quit-guest' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=False/0 departure=806$'
    'quit-guest-loot' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=False/0 departure=none$'
    'quit-guest-lobby' = '^hooked=True steam=True hookMs=\d+ started=True bound=False leaseFree=True saved=False/0 departure=none$'
}
foreach ($exit in $exits.Keys) {
    & (Join-Path $PSHOME 'pwsh.exe') @child -WorkDir "$private/$exit" -ExitCase $exit
    $code = $LASTEXITCODE
    $observed = Get-Content -LiteralPath "$private/$exit/shutdown.txt" -Raw -ErrorAction SilentlyContinue
    "PAIR ProcessExit ${exit}: $observed"
    if ($code -or $observed -notmatch $exits[$exit]) { $failed += $exit }
    $cases += $exit
}
if ($failed) { throw "Session exit replays failed ($($failed.Count)/$($cases.Count)): $($failed -join ', ')" }
"Session exit replays PASS $($cases.Count)/$($cases.Count)"
