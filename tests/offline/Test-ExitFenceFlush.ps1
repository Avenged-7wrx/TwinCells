# Run the shipping channel, packet writer and exit UI against the two-seat PAIR fixture.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir)
$ErrorActionPreference='Stop'
if (!$RefDir) { $RefDir=(Get-Content -Raw "$PSScriptRoot/../../build/local.json" | ConvertFrom-Json).RefDir }
$root=[IO.Directory]::CreateTempSubdirectory('tc-exit-fence-').FullName
$tests="$root/tests/offline"
$null=New-Item -ItemType Directory -Force $tests,"$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/gates/Compile-InMemory.ps1" -Destination "$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/retarget-gameproxy.ps1" -Destination "$root/build"
Copy-Item -LiteralPath "$PSScriptRoot/fixtures" -Destination $tests -Recurse
foreach($file in 'Test-LobbySequences.ps1','Test-SharedLootFix1.ps1','Test-SharedLootGateway.ps1'){
    Copy-Item -LiteralPath "$PSScriptRoot/$file" -Destination $tests
}
# As in Test-SharedLootPickup, add a dispatch only to the private fixture copy.
function Add-ExitCase($file,$anchor,$insert){
    $body=[IO.File]::ReadAllText($file)
    if($body.Split($anchor,[StringSplitOptions]::None).Length -ne 2){throw "Missing unique case entry in $file"}
    [IO.File]::WriteAllText($file,$body.Replace($anchor,$insert+$anchor))
}
Add-ExitCase "$tests/Test-SharedLootGateway.ps1" "'TxHost'," "'TxExitFence',"
Add-ExitCase "$tests/fixtures/SharedLootTransactions.cs" 'if(row=="TxAfter")' 'if(row=="TxExitFence"){ExitFence();return;} '
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using TwinCells.Modes.SharedLoot;
using TwinCells.Diagnostics;

public static partial class SharedLootFix1
{
    static readonly List<string> labels = new();
    public static bool RecordCounter(object __0)
    {
        labels.Add(PairNativeFixture.Get<string>(__0,"text"));
        return false;
    }

    static void ExitFence()
    {
        int failed=0;
        void Check(string name,bool ok)
        {
            Console.WriteLine($"FENCE {(ok?"PASS":"FAIL")} {name}");
            if(!ok) failed++;
        }
        const string key="fixture-door";
        var h=server.Channel;
        var c=peer.Channel;
        var hostTx=Get<LootChannel.Transactions>(server.Run,"candidate");
        var guestTx=Get<LootChannel.Transactions>(peer.Run,"candidate");
        bool Door(){ Me(server); return SharedLootRun.DoorCanCommit(server.Net,key); }
        bool Ready(){ Me(peer); return SharedLootRun.DoorCanPublishReady(peer.Net,true); }
        string[] Lines(bool host)=>readWire(host).Where(l=>l.StartsWith("LOOT_")).ToArray();
        void ResetDoor()
        {
            Me(server); SharedLootRun.WithdrawDoor(server.Net);
            Me(peer); SharedLootRun.DoorCanPublishReady(peer.Net,false);
            WireTurn(); WireTurn();
        }
        // The production window is written on a pool thread. Keep it out of the windows read here.
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics),"_lastFlushTicks").SetValue(null,long.MaxValue/2);
        AccessTools.Method(typeof(PerfCounters),"Finish")?.Invoke(null,null);
        long window=Stopwatch.GetTimestamp();
        string Perf()
        {
            var lines=new List<string>();
            PerfCounters.TryFlush(lines.Add,"test",window+=6*Stopwatch.Frequency);
            return lines.SingleOrDefault(l=>l.Contains(" g=LOOT_EXIT ")) ?? "";
        }
        WireTurn(); Perf();
        Want(Ready() && !Door(),"first press requires an ACK");
        var fence=Lines(true);
        Check("host packet before Frame",fence.Length==1 && fence[0]==$"LOOT_FENCE|{h.Scope}|1|door|0");
        if(fence.Length==0) fence=Outbound(server); // continue the other assertions on the base DLL
        Incoming(peer,fence);
        Want(Lines(false).Length==0,"receive must not bypass AdvanceFence");
        guestTx.Advance(long.MaxValue);
        var ack=Lines(false);
        Check("guest packet inside Advance before batch",ack.Length==1 && ack[0]==$"LOOT_FENCE_ACK|{c.Scope}|1|0");
        if(ack.Length==0) ack=Outbound(peer);
        Check("only immediate edges counted",Perf().EndsWith(" fence=1 ack=1"));
        clockMs+=3_600_000;
        Check("no repeat or timeout after one hour",Outbound(server).Length==0 && Outbound(peer).Length==0 &&
            !Door() && Lines(true).Length==0);
        Incoming(server,ack);
        Check("matching ACK releases host",Door());
        ResetDoor();

        // Ready is already on the wire. Earlier records still have to drain on both seats.
        Want(Ready(),"second ready");
        h.QueueDeparture(41);
        Check("queued host record before fence",!Door() && Lines(true).Length==0 &&
            Outbound(server).Single()==$"LOOT_SAVED|{h.Scope}|41");
        Want(!Door(),"second fence");
        fence=Outbound(server);
        Incoming(server,ack);
        Check("stale ACK cannot release a new cut",!Door());
        c.QueueDeparture(42);
        Incoming(peer,fence);
        Check("queued guest record before ACK",Outbound(peer).Single()==$"LOOT_DEPART|{c.Scope}|42");
        int flushes=0;
        var flush=c.FlushPickupPacket;
        c.FlushPickupPacket=()=>{flushes++;flush();};
        ack=Outbound(peer);
        c.FlushPickupPacket=flush;
        Check("ACK via normal frame callback",flushes==1 && ack.Single().StartsWith("LOOT_FENCE_ACK|"));
        Incoming(server,ack);
        Check("second matching receipt",Door() && Lines(true).Length==0);
        ResetDoor(); Perf();

        // Seven ordered writes, then the B15 end-of-drain wallet uses the last slot.
        for(int i=1;i<LootWire.SendsPerFrame;i++) h.QueueDeparture(i);
        var batch=Outbound(server);
        NativeAdd(Me(peer),1);
        Incoming(server,Outbound(peer));
        SharedLootRun.FinishReceive();
        var wallet=Lines(true);
        Check("batch plus wallet never sends a ninth line",batch.Length==7 && wallet.Length==1 &&
            wallet[0].StartsWith("LOOT_WALLET|") && !Door() && Lines(true).Length==0 && Perf()=="");
        Check("deferred host fence drains once",Outbound(server).Single().StartsWith("LOOT_FENCE|") &&
            Outbound(server).Length==0 && Perf()=="");
        Incoming(peer,wallet);
        ResetDoor();
        for(int i=0;i<9;i++)
        {
            Want(!Door(),$"fresh cut {i} faulted={h.Faulted} active={server.Native.Enabled}");
            SharedLootRun.WithdrawDoor(server.Net);
        }
        var burst=Lines(true);
        var same=Outbound(server);
        var next=Outbound(server);
        Check("eight immediate cuts then one FIFO retry",burst.Length==8 && same.Length==0 && next.Length==1 &&
            burst.Append(next[0]).Select(l=>long.Parse(l.Split('|')[2])).SequenceEqual(Enumerable.Range(4,9).Select(i=>(long)i)));
        ResetDoor();

        // Repeat a valid guest cut across the frame boundary. The ACK emitted by
        // Advance in FlushUntil consumes one of the slots available after that pass.
        Want(Ready() && !Door(),"guest budget setup");
        fence=Outbound(server);
        Incoming(peer,fence);
        var first=Outbound(peer).Single();
        for(int i=0;i<8;i++){ Incoming(peer,fence); guestTx.Advance(long.MaxValue); }
        var replies=Lines(false);
        var tail=Outbound(peer);
        Check("in-batch ACK reserves a slot",replies.Length==7 && replies.All(l=>l==first) && tail.SequenceEqual(new[]{first}));
        ResetDoor();

        // Counter text bypasses the lobby glyph filter. Check both languages for every reason.
        var hint=AccessTools.Method(typeof(LevelExitSync),"DoorHint").CreateDelegate<Func<DoorHold,bool,string>>();
        foreach(var reason in new[]{DoorHold.Partner,DoorHold.Claim,DoorHold.Save,DoorHold.Launch})
        {
            var en=hint(reason,false);
            var ru=hint(reason,true);
            Check($"ASCII separator {reason} EN/RU",
                System.Text.RegularExpressions.Regex.IsMatch(en,@"\A - [A-Za-z ]+\z") &&
                System.Text.RegularExpressions.Regex.IsMatch(ru,@"\A - [А-Яа-яЁё ]+\z"));
        }

        // Exercise the real dirty guard, per-door cache and text setter without the VM.
        Props(typeof(dc.h2d.Object),"x visible scaleX");
        Props(typeof(dc.h2d.Text),"textWidth");
        var setter=AccessTools.GetDeclaredMethods(typeof(dc.ui.Text)).Single(m=>
            m.Name=="set_text" && m.ReturnType==typeof(dc.String));
        Hooks.Patch(setter,prefix:new HarmonyMethod(typeof(SharedLootFix1),nameof(RecordCounter)));
        var ui=Blank<LevelExitSync>();
        Set(ui,"_log",Serilog.Log.Logger);
        Set(ui,"_localPressed",true); Set(ui,"_localInsideCircle",true); Set(ui,"_localDoorKey",key);
        Set(ui,"_transitionDoorKey",""); Set(ui,"_bossRushGateDoorKey","");
        Set(ui,"_cachedExpectedPlayerCount",2);
        var counts=new Dictionary<string,int>{{key,1}};
        Set(ui,"_readyPlayerCounts",counts);
        var visuals=(IDictionary)Activator.CreateInstance(AccessTools.Field(typeof(LevelExitSync),"_doorVisuals").FieldType);
        var visual=Blank(AccessTools.Inner(typeof(LevelExitSync),"DoorVisual"));
        Set(visual,"DoorKey",key); Set(visual,"Counter",Blank<dc.ui.Text>());
        visuals.Add((4,5),visual); Set(ui,"_doorVisuals",visuals);
        Set(ui,"_doorVisualRefreshDirty",true);
        var refresh=AccessTools.Method(typeof(LevelExitSync),"RefreshDoorVisuals").CreateDelegate<Action<NetNode>>(ui);
        void Label(string expected)
        {
            int before=labels.Count;
            refresh(activeSeat.Net); refresh(activeSeat.Net);
            Check("label "+expected,labels.Count==before+1 && labels.Last()==expected);
        }
        Me(server); Label("1/2 - Waiting for partner");
        for(int i=0;i<128;i++) refresh(server.Net);
        int writes=labels.Count;
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<4096;i++) refresh(server.Net);
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Check($"steady hint writes={labels.Count-writes} bytes={bytes}",labels.Count==writes && bytes==0);
        counts[key]=2; Set(ui,"_doorVisualRefreshDirty",true);
        Me(server);
        var coin=GoldAt(30,7);
        Init(server.Native,coin);
        for(int i=0;i<4;i++) WireTurn();
        Me(peer); TouchMoney(peer,Living().OfType<dc.en.loot.GoldOre>().Single());
        Want(!Ready(),"claim must precede ready");
        Incoming(server,Outbound(peer));
        Want(!Door(),"pending grant");
        Label("2/2 - Resolving claim");
        Incoming(peer,Outbound(server)); Incoming(server,Outbound(peer));
        for(int i=0;i<4;i++) WireTurn();
        Want(!Door(),"first clean cut after grant");
        Incoming(peer,Outbound(server)); Incoming(server,Outbound(peer));
        Want(!hostTx.PollSave(out _,out _,out _),"save must still need its peer");
        Label("2/2 - Saving");
        Outbound(server);
        Check("save still holds an acknowledged door",hostTx.HostDoor(key) && !Door());
        hostTx.ReleaseSave(); Outbound(server);
        Set(ui,"_bossRushGateDoorKey",key); Label("2/2 - Waiting for launch");
        Set(ui,"_bossRushGateDoorKey",""); Set(ui,"_localPressed",false); Label("2/2");
        Set(ui,"_localPressed",true); russian=true; Me(peer);
        Label("2/2 - Ждём запуска");
        Set(ui,"_transitionDoorKey",key); Label("2/2");
        Set(ui,"_transitionDoorKey",""); live.SetValue(null,null);
        Set(ui,"_doorVisualRefreshDirty",true); writes=labels.Count;
        refresh(peer.Net);
        Check("ordinary mode has no hint",writes==labels.Count);
        Me(peer);
        NativeFixtureExit();
        Set(ui,"_clientAwaitingCommitSinceTicks",Stopwatch.GetTimestamp()-3600L*Stopwatch.Frequency);
        Check("client still waits after one hour",!ui.TryBeginCoordinatedTransition(peer.Net,nativeExit,Me(peer)) &&
            peer.Net.LastAppliedExitTransitionSequence==0);

        // READY has left the guest, but the reopened channel has no host reply yet.
        Me(peer);
        c.Reopen(Get<LootWorld>(peer.Run,"world"),peer.Link);
        Outbound(peer);
        Want(c.IdleSender && !c.Settled && !Ready(),"idle guest still waiting for the snapshot");
        var hold=SharedLootRun.DoorStatus(peer.Net,true,false);
        Check($"unsettled guest holds claim (got {hold})",hold==DoorHold.Claim);
        Want(failed==0,$"exit fence failures={failed}");
    }
}
'@ | Set-Content -LiteralPath "$tests/fixtures/SharedLootGatewayExitFence.cs" -Encoding utf8NoBOM
$lines=@(& "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-SharedLootGateway.ps1" -Build $Build -Case TxExitFence -RefDir $RefDir -WorkDir "$root/pair")
$lines
$passed=@($lines -like "FENCE PASS *").Count
$failed=@($lines -like "FENCE FAIL *").Count
"exit fence pass=$passed fail=$failed"
exit [int]($LASTEXITCODE -ne 0 -or $failed -ne 0 -or $passed -ne 30)
