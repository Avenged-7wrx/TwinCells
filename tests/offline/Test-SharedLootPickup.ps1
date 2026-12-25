[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build, [string]$RefDir, [string]$WorkDir=(Join-Path ([IO.Path]::GetTempPath()) "tc-loot-pickup-$PID"),
    [string]$HlbootDat=(Join-Path $PSScriptRoot '../../../TwinCells-verification-inputs/hlboot.dat'))
$ErrorActionPreference='Stop'
# These are the review's own native-prefix interpreter, physical link retirement,
# two launch acknowledgements, epoch reset and pinned enemy cache callback.
$cases=[ordered]@{
    R6CellDivergent='nativeAwards=1 totalCells=17 nullMagnetAtNativeCredit=0 faulted=False'
    R6HostLinkLoss='pickedGold=37 pickedGem=43 destroyed=True,True ledgerAfter=False,False untouched19Live=True hostNotificationCompleted=False'
    R6HostNotification='pickedGold=37 pickedGem=43 destroyed=True,True ledgerAfter=False,False untouched19Live=True hostNotificationCompleted=True'
    R6FirstScope='authoritative=29 secondPaid=29 total=29 expected=29 oneHostId=True'
    R6GorgerReset='collector=reset cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerExit='collector=exit cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerOff='collector=off cacheBefore=10 after=10 gem=0 enemyNativeCalls=1 enemyActorGone=True matchedHero=0'
    R6GorgerLive='collector=live cacheBefore=10 after=57 gem=47 enemyNativeCalls=1 enemyActorGone=True matchedHero=47'
}
if (!$RefDir) { $RefDir=(Get-Content -Raw "$PSScriptRoot/../../build/local.json" | ConvertFrom-Json).RefDir }
$failed=0
foreach($name in $cases.Keys){
    $lines=@(& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File "$PSScriptRoot/Test-SharedLootGateway.ps1" -Build $Build -RefDir $RefDir -Case $name -HlbootDat $HlbootDat -WorkDir (Join-Path $WorkDir $name))
    $lines
    if($LASTEXITCODE -or !($lines -like "VERIFIED menu Ready*; both actual run receivers case=$name *") -or
        !($lines -cmatch [regex]::Escape($cases[$name]))){$failed++; "FAIL $name expected $($cases[$name])"}
}
# Use a private copy of the two-seat PAIR fixture. Add cue cases after the
# normal transaction bootstrap, without editing the shared fixture or the DLL.
$root=Join-Path $WorkDir 'pickup-cues'
$tests="$root/tests/offline"
$null=New-Item -ItemType Directory -Force $tests,"$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/gates/Compile-InMemory.ps1" -Destination "$root/build/gates"
Copy-Item -LiteralPath "$PSScriptRoot/../../build/retarget-gameproxy.ps1" -Destination "$root/build"
Copy-Item -LiteralPath "$PSScriptRoot/fixtures" -Destination $tests -Recurse -Force
foreach($file in 'Test-LobbySequences.ps1','Test-SharedLootFix1.ps1','Test-SharedLootGateway.ps1'){
    Copy-Item -LiteralPath "$PSScriptRoot/$file" -Destination $tests
}
function Add-CueCase($file,$anchor,$insert,$after=''){
    $body=[IO.File]::ReadAllText($file)
    if($body.Split($anchor,[StringSplitOptions]::None).Length -ne 2){throw "Missing unique case entry in $file"}
    [IO.File]::WriteAllText($file,$body.Replace($anchor,$insert+$anchor+$after))
}
Add-CueCase "$tests/Test-SharedLootGateway.ps1" "'TxHost'," "'TxPickupCues','TxPickupCuts','TxPickupOff','TxPickupEnd','TxPickupDeny',"
Add-CueCase "$tests/fixtures/SharedLootTransactions.cs" 'if(row=="TxAfter")' 'if(row.StartsWith("TxPickup",StringComparison.Ordinal)){PickupCues(row);return;} '
foreach($prefix in 'Hook_GoldOre.orig_pickUp orig=(g,h)=>{','Hook_Gem.orig_pickUp orig=(g,h)=>{'){
    Add-CueCase "$tests/fixtures/SharedLootTransactions.cs" $prefix '' ' nativeAlpha=g.spr.alpha;'
}
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using dc;
using dc.en.loot;
using HarmonyLib;
using TwinCells.Diagnostics;
using TwinCells.Modes.SharedLoot;
using Math=System.Math;
using Sprite=dc.libs.heaps.slib.HSprite;

public static partial class SharedLootFix1
{
    // The generic fixture boxes double setters. Count actual writes, including equal-value
    // writes to a detached sprite, without charging boxing to the production animation.
    sealed class Pose
    {
        internal double X,Y,Alpha;
        internal int Writes;
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<dc.h2d.Object,Pose> poses=new();
    static double nativeAlpha;
    static Pose Slot(dc.h2d.Object sprite)=>poses.GetOrCreateValue(sprite);
    public static bool GetCueX(dc.h2d.Object __instance,ref double __result){__result=Slot(__instance).X;return false;}
    public static bool GetCueY(dc.h2d.Object __instance,ref double __result){__result=Slot(__instance).Y;return false;}
    public static bool GetCueAlpha(dc.h2d.Object __instance,ref double __result){__result=Slot(__instance).Alpha;return false;}
    public static bool PutCueX(dc.h2d.Object __instance,double __0){var p=Slot(__instance);p.X=__0;p.Writes++;return false;}
    public static bool PutCueY(dc.h2d.Object __instance,double __0){var p=Slot(__instance);p.Y=__0;p.Writes++;return false;}
    public static bool PutCueAlpha(dc.h2d.Object __instance,double __0){var p=Slot(__instance);p.Alpha=__0;p.Writes++;return false;}
    static (double,double,double,int) PoseOf(Sprite s)=>(s.x,s.y,s.alpha,Slot(s).Writes);

    static void PickupCues(string row)
    {
        Props(typeof(Entity),"sprAlpha invisibilityAlpha");
        foreach(var (name,tag) in new[]{("x","X"),("y","Y"),("alpha","Alpha")})
        {
            Stub(typeof(dc.h2d.Object),"get_"+name,typeof(SharedLootFix1),"GetCue"+tag);
            Stub(typeof(dc.h2d.Object),"set_"+name,typeof(SharedLootFix1),"PutCue"+tag);
        }
        const double alpha=.8125, easingTarget=.9375, x=31.25, y=-11.75;
        var hero=Me(peer);
        var target=Blank<Sprite>();
        target.x=x+80; target.y=y+40;
        PairNativeFixture.Set(hero,target,"spr");
        // The production window is written on a pool thread. Keep it out of the windows read here.
        AccessTools.Field(typeof(DeadCellsMultiplayerMod.Network.NetTrafficDiagnostics),"_lastFlushTicks").SetValue(null,long.MaxValue/2);
        AccessTools.Method(typeof(PerfCounters),"Finish")?.Invoke(null,null);
        long window=Stopwatch.GetTimestamp();
        string Perf()
        {
            var lines=new List<string>();
            PerfCounters.TryFlush(lines.Add,"guest",window+=6*Stopwatch.Frequency);
            return lines.SingleOrDefault(l=>l.Contains(" g=LOOT ")) ?? "";
        }
        Sprite Attach(Entity actor)
        {
            var sprite=Blank<Sprite>();
            sprite.x=x; sprite.y=y; sprite.alpha=alpha;
            // Exercise the real double accessors on a backed proxy, with the VM fields stubbed.
            if(actor.HashlinkObj is null) Set(actor,"<HashlinkObj>k__BackingField",Blank<Hashlink.Proxy.Objects.HashlinkObject>());
            actor.sprAlpha=easingTarget;
            actor.invisibilityAlpha=.875;
            PairNativeFixture.Set(actor,sprite,"spr");
            return sprite;
        }
        bool Restored(Sprite s)=>s.alpha==alpha;
        bool NoCues()=>Get<System.Collections.IDictionary>(peer.Run,"pickups").Count==0;
        void Touch(Entity actor)
        {
            if(actor is GenericCell cell) TouchCell(peer,cell);
            else TouchMoney(peer,actor);
        }
        string Claim()=>readWire(false).Single(l=>l.StartsWith("LOOT_CLAIM|"));
        void Deny(string claim)
        {
            var f=claim.Split('|');
            Incoming(peer,$"LOOT_DENY|{f[1]}|{f[2]}|1|{f[3]}|busy|A");
        }
        if(row=="TxPickupDeny")
        {
            long stamp=Stopwatch.Frequency;
            Set(peer.Run,"pickupTimestamp",(Func<long>)(()=>stamp));
            Me(server); Init(server.Native,GoldAt(30,1)); PumpGame(); Me(peer);
            var held=Living().OfType<GoldOre>().Single();
            var sprite=Attach(held);
            Touch(held);
            string request=Claim();
            // The native frame moved the drop after contact. Our tween then runs before LOOT_DENY.
            sprite.x=x+3; sprite.y=y-2;
            stamp+=Stopwatch.Frequency/20;
            SharedLootRun.Frame();
            Want(sprite.x>x+3 && sprite.y>y-2 && sprite.alpha<alpha,"missing 50 ms tween");
            Deny(request);
            Want(sprite.x==x+3 && sprite.y==y-2 && Restored(sprite) && held.sprAlpha==easingTarget &&
                !held.destroyed && NoCues() && clientCalls==0,"Deny during tween lost the last native projection");
            Touch(held);
            request=Claim();
            held.sprAlpha=0; // A hidden unpaid target must also be restored on release.
            Deny(request);
            Want(held.sprAlpha==easingTarget && Restored(sprite) && clientCalls==0,"Deny left unpaid target invisible");
            Console.WriteLine("CUE PASS Deny at 50 ms restores native x/y and unpaid alpha");
            return;
        }
        if(row is "TxPickupOff" or "TxPickupEnd")
        {
            bool off=row=="TxPickupOff";
            Me(server);
            for(int i=0;i<9;i++) Init(server.Native,GoldAt(30+i,1));
            var original=HostDrop(off?SliceKind.Gold:SliceKind.Gem);
            PairNativeFixture.Set(original,1,"value");
            Init(server.Native,original);
            PumpGame(); Me(peer);
            var copies=Living().Where(e=>e is GoldOre or Gem).ToArray();
            Want(copies.Length==10,"disposal backlog");
            var held=copies.Single(e=>e.cx==4);
            var unpaid=copies.Single(e=>e.cx==30);
            var visual=Attach(held);
            var unpaidVisual=Attach(unpaid);
            int balance=Money;
            Touch(held);
            Incoming(server,Claim());
            Incoming(peer,readWire(true).Single(l=>l.StartsWith("LOOT_GRANT|")));
            Want(visual.alpha==0 && Money==balance+1 && clientCalls==1 && !held.destroyed &&
                Outbound(peer).Any(l=>l.StartsWith("LOOT_DONE|")),"withhold DONE before "+row);
            Touch(unpaid); Claim();
            Want(!Restored(unpaidVisual),"unpaid cue before "+row);
            if(off) peer.Channel.Fault("pickup-test",false);
            else SharedLootRun.End("pickup-test");
            Want(Restored(unpaidVisual) && unpaid.sprAlpha==easingTarget && (!off || NoCues()),"release without grant "+row);
            SharedLootRun.Frame();
            // Since NET13 LOOTA the cut itself removes the paid copy: its COMMIT cannot arrive any more, and it must not pay again.
            Want(held.destroyed && visual.alpha==0,"paid actor must go with the cut "+row);
            for(int i=0;i<16 && !peer.Native.DisposalComplete;i++) SharedLootRun.Frame();
            Want(peer.Native.DisposalComplete && clientCalls==1 && Money==balance+1,"bounded retirement "+row);
            Console.WriteLine("CUE PASS "+row+" 10 replicas, the paid one gone with the cut, unpaid restored");
            return;
        }
        if(row=="TxPickupCuts")
        {
            foreach(string end in new[]{"lease quarantine","disconnect and recut","OFF"})
            {
                Me(server); Init(server.Native,GoldAt(21,1)); PumpGame(); Me(peer);
                var held=Living().OfType<GoldOre>().Single();
                var visual=Attach(held);
                int calls=clientCalls, before=Money;
                Touch(held);
                string request=Claim();
                clockMs+=30000;
                SharedLootRun.Frame();
                Want(Restored(visual) && held.sprAlpha==easingTarget && clientCalls==calls,"visual lease");
                // The claim is still alive. The host starts its own lease only now.
                Incoming(server,request);
                var grant=Outbound(server).Single(l=>l.StartsWith("LOOT_GRANT|"));
                Incoming(peer,grant);
                Want(nativeAlpha==0 && visual.alpha==0 && Money==before+1 && clientCalls==calls+1,"late grant after visual timeout");
                Want(Outbound(peer).Any(l=>l.StartsWith("LOOT_DONE|")),"withhold DONE");
                visual.alpha=.16;
                if(end=="OFF")
                {
                    SharedLootRun.Frame();
                    peer.Channel.Fault("pickup-test",false);
                    Want(NoCues(),"OFF retained the detached floor");
                }
                else if(end=="disconnect and recut")
                {
                    CloseWire();
                    SharedLootRun.Frame();
                    Want(held.destroyed,"a paid copy must not outlive the lost link");
                    OpenWire(); PumpGame();
                }
                else
                {
                    clockMs+=30000;
                    SharedLootRun.Frame();
                    Want(visual.alpha==0 && !held.destroyed,"granted hold expired");
                    var expired=Outbound(server).Single(l=>l.StartsWith("LOOT_QUARANTINE|"));
                    Incoming(peer,expired);
                    Incoming(peer,grant);
                }
                Me(peer); SharedLootRun.Frame();
                Want(held.destroyed && (visual.alpha==0 || end=="disconnect and recut") && NoCues() && clientCalls==calls+1,"late grant retirement");
                Console.WriteLine("CUE PASS late grant "+end);
            }
            return;
        }
        // Grant before the first Frame. The native prefix pays, but does not destroy this coin.
        Me(server); Init(server.Native,GoldAt(20,1)); PumpGame(); Me(peer);
        var fast=Living().OfType<GoldOre>().Single();
        var quick=Attach(fast);
        int startMoney=Money;
        Touch(fast);
        var fastClaim=Claim();
        Incoming(server,fastClaim);
        string fastGrant=readWire(true).Single(l=>l.StartsWith("LOOT_GRANT|"));
        Incoming(peer,fastGrant);
        Want(nativeAlpha==0 && quick.alpha==0 && !fast.destroyed && Money==startMoney+1 && clientCalls==1,
            "grant before Frame must hide and pay once");
        var hidden=PoseOf(quick);
        SharedLootRun.Frame();
        Want(PoseOf(quick)==hidden,"granted tween still armed");
        quick.alpha=.16; // Entity.spriteUpdate rebuilds alpha each native frame.
        SharedLootRun.Frame();
        Want(quick.alpha==0 && !fast.destroyed,"native alpha resurfaced before commit");
        Incoming(peer,fastGrant);
        Touch(fast);
        Want(quick.alpha==0 && !fast.destroyed && Money==startMoney+1 && clientCalls==1,"repeat after grant");
        for(int i=0;i<8;i++)WireTurn();
        Want(fast.destroyed && quick.alpha==0 && NoCues() && clientCalls==1 && server.Channel.Ledger.Balance==startMoney+1,
            "commit revived coin");
        Console.WriteLine("CUE PASS gold grant before Frame, native alpha, duplicate, commit");

        // Drive the visual clock independently of the 30 s lease clock.
        long ticks=Stopwatch.Frequency;
        Set(peer.Run,"pickupTimestamp",(Func<long>)(()=>ticks));
        Perf();
        foreach(var kind in new[]{SliceKind.Gold,SliceKind.Gem,SliceKind.Cell})
        {
            Me(server);
            var original=HostDrop(kind);
            PairNativeFixture.Set(original,1,"value");
            Init(server.Native,original);
            for(int i=0;i<6;i++)WireTurn();
            Me(peer);
            var actor=Living().Single(e=>e.GetType()==original.GetType());
            var s=Attach(actor);
            int money=Money,cells=hero.cells,items=hero.inventory.items.length,calls=clientCalls;
            int cx=actor.cx,cy=actor.cy,bank=server.Channel.Ledger.Balance;
            bool Pending()=>!actor.destroyed && actor.cx==cx && actor.cy==cy && Money==money &&
                hero.cells==cells && hero.inventory.items.length==items && clientCalls==calls &&
                server.Channel.Ledger.Balance==bank;

            Touch(actor); Touch(actor);
            string first=Claim();
            Want(s.x>x && s.y>y && s.alpha<alpha && Pending(),kind+" immediate contact cue without credit");
            long begin=ticks;
            ticks+=Stopwatch.Frequency/800; // 1.25 ms with the lease clock still parked
            SharedLootRun.Frame();
            Want(Math.Abs(s.x-(x+80*(.1+.9*.0125)))<.001 && Pending(),kind+" sub-tick tween");
            ticks=begin+Stopwatch.Frequency/20;
            clockMs+=50;
            SharedLootRun.Frame();
            Want(Math.Abs(s.x-(x+44))<.001 && Math.Abs(s.y-(y+22))<.001 && s.alpha>0 && Pending(),kind+" halfway");
            if(kind==SliceKind.Gold)
            {
                var advance=AccessTools.Method(typeof(SharedLootRun),"AdvancePickupCues").CreateDelegate<Action>(peer.Run);
                var pose=Slot(s);
                for(int i=0;i<128;i++)advance();
                int before=pose.Writes;
                long start=GC.GetAllocatedBytesForCurrentThread();
                for(int i=1;i<=4096;i++)
                {
                    ticks=begin+Stopwatch.Frequency/20+i*Stopwatch.Frequency/65536; // 50..112.5 ms
                    advance();
                }
                long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
                int writes=pose.Writes-before;
                Console.WriteLine($"CUE allocation frames=4096 writes={writes} bytes={bytes}");
                Want(writes>=3276*3 && s.alpha==0,"missing varying sprite writes");
                Want(bytes==0,"pending frames allocated "+bytes);
            }
            else ticks=begin+Stopwatch.Frequency/10;
            clockMs+=50;
            SharedLootRun.Frame();
            Want(s.alpha==0 && Pending(),kind+" 100ms hold");
            s.x=x+3; s.y=y-2; // native projection immediately before Deny
            Deny(first);
            Want(s.alpha==alpha && s.x==x+3 && s.y==y-2 && Pending() && Perf()=="",kind+" deny lost native position");
            Touch(actor);
            string request=Claim();
            Deny(first); // a replay cannot cancel the newer intent
            Want(!Restored(s) && Pending(),kind+" stale denial");
            Incoming(server,request);
            var grant=readWire(true).First(l=>l.StartsWith("LOOT_GRANT|"));
            Me(peer);
            bool faded=kind==SliceKind.Gem;
            ticks+=Stopwatch.Frequency/160; // 6.25 ms, independent of TickCount64
            if(faded) ticks+=Stopwatch.Frequency/10;
            SharedLootRun.Frame();
            Want((faded?s.alpha==0:s.alpha>0 && s.alpha<alpha) && Pending(),kind+" no payment before local grant");
            var beforeGrant=PoseOf(s);
            nativeAlpha=double.NaN;
            Incoming(peer,grant);
            bool cell=kind==SliceKind.Cell;
            bool GrantedOnce()=>clientCalls==calls+1 && Money==money+(cell?0:1) &&
                hero.cells==cells+(cell?1:0) && hero.inventory.items.length==items;
            Want((cell || nativeAlpha==0) && s.alpha==(cell?alpha:0) && actor.destroyed==cell && GrantedOnce(),kind+" grant after Frame");
            if(faded) Want(PoseOf(s)==beforeGrant,"already faded gem flashed at grant");
            var log=Perf();
            Want(log.EndsWith(faded ? "claimGrantP50=106.25 claimGrantP95=106.25 claimGrantMax=106.25 refused16=0" :
                "claimGrantP50=6.25 claimGrantP95=6.25 claimGrantMax=6.25 refused16=0"),"grant histogram "+log);
            Incoming(peer,grant);
            ticks+=Stopwatch.Frequency/100;
            SharedLootRun.Frame();
            Want(GrantedOnce() && s.alpha==(cell?alpha:0),kind+" duplicate or late tween");
            for(int i=0;i<8;i++)WireTurn();
            Want(actor.destroyed && s.alpha==(cell?alpha:0) && clientCalls==calls+1 && Perf()=="" && server.Channel.Ledger.Balance==bank+(kind==SliceKind.Cell?0:1),
                kind+" replayed grant or settlement");
            Console.WriteLine("CUE PASS "+kind+" contact deny retry grant replay "+log);
        }
        Me(server);
        for(int i=0;i<17;i++)Init(server.Native,GoldAt(30+i,1));
        PumpGame(); Me(peer);
        var coins=Living().OfType<GoldOre>().ToArray();
        var sprites=coins.Select(Attach).ToArray();
        Want(coins.Length==17,"burst replicas");
        foreach(var coin in coins) Touch(coin);
        Touch(coins[0]); // duplicate at the cap is not a new refusal
        var claims=new List<string>();
        for(int i=0;i<4;i++)claims.AddRange(Outbound(peer).Where(l=>l.StartsWith("LOOT_CLAIM|")));
        for(int frame=0;frame<64;frame++){SharedLootRun.Frame();Touch(coins[16]);}
        var cap=Perf();
        Want(claims.Count==16 && Restored(sprites[16]) && cap.EndsWith("claimGrantMax=0 refused16=1"),"repeated refusal "+cap);
        SharedLootRun.Frame(); Touch(coins[16]);
        Want(Perf()=="","flush restarted cap episode");
        Deny(claims[0]);
        Touch(coins[0]); claims[0]=Claim();
        Touch(coins[16]);
        Want(Perf().EndsWith("refused16=1"),"new cap episode");
        Console.WriteLine("CUE PASS refused once in 64 frames and again after refill "+cap);
        int paid=clientCalls;
        Incoming(server,claims.ToArray());
        var grants=new List<string>();
        for(int i=0;i<4;i++)grants.AddRange(Outbound(server));
        Want(grants.Count==16 && grants.All(l=>l.StartsWith("LOOT_GRANT|")),"held grants");
        ticks+=Stopwatch.Frequency/10;
        clockMs+=29999;
        Me(peer); SharedLootRun.Frame();
        Want(sprites.Take(16).All(s=>s.alpha==0),"early timeout");
        clockMs++;
        SharedLootRun.Frame();
        Want(sprites.All(Restored),"visual timeout");
        Touch(coins[0]);
        Want(Restored(sprites[0]) && Outbound(peer).Length==0,"visual timeout reopened claim");
        for(int i=0;i<4;i++)Incoming(peer,Outbound(server));
        Incoming(peer,grants.ToArray());
        Want(clientCalls==paid && Perf()=="" && coins.Take(16).All(e=>e.destroyed),"quarantine and delayed grants");
        Console.WriteLine("CUE PASS cap timeout quarantine");
        var last=coins[16];
        Touch(last);
        string old=Claim();
        var replaced=Attach(last);
        replaced.alpha=.4;
        var prior=PoseOf(sprites[16]);
        var replacement=PoseOf(replaced);
        ticks+=Stopwatch.Frequency/100;
        SharedLootRun.Frame();
        Want(PoseOf(sprites[16])==prior && PoseOf(replaced)==replacement,"replacement Frame touched sprite");
        Deny(old);
        Want(PoseOf(sprites[16])==prior && PoseOf(replaced)==replacement,"replacement Deny touched sprite");

        Touch(last);
        string reused=Claim();
        int uid=last.__uid;
        PairNativeFixture.Set(last,uid+1,"__uid");
        var stale=PoseOf(replaced);
        ticks+=Stopwatch.Frequency/100;
        SharedLootRun.Frame();
        Want(PoseOf(replaced)==stale,"UID Frame touched sprite");
        Deny(reused);
        Want(PoseOf(replaced)==stale,"UID Deny touched sprite");
        PairNativeFixture.Set(last,uid,"__uid");
        Console.WriteLine("CUE PASS detached sprite and changed UID");
        var retired=Attach(last);
        Touch(last); Claim();
        Want(peer.Native.TryOccurrence(last,out var id) && !Restored(retired),"retirement setup");
        Incoming(peer,new LootRecord(LootOp.Retire,id,Revision:2,Reason:"lost").Encode());
        Want(Restored(retired) && last.destroyed,"retire did not restore before despawn");
        Console.WriteLine("CUE PASS retirement");
        Me(server); Init(server.Native,GoldAt(54,1)); PumpGame(); Me(peer);
        var dead=Living().OfType<GoldOre>().Single();
        var gone=Attach(dead);
        Touch(dead);
        string pending=Claim();
        dead.destroy();
        var snapshot=PoseOf(gone);
        ticks+=Stopwatch.Frequency/100;
        SharedLootRun.Frame();
        Want(dead.destroyed && PoseOf(gone)==snapshot,"destroyed Frame touched sprite");
        Deny(pending); // matching Deny runs Release
        Want(PoseOf(gone)==snapshot && clientCalls==paid,"destroyed Release touched sprite");
        Console.WriteLine("CUE PASS destroyed pending actor");
        Me(server); Init(server.Native,GoldAt(55,1)); PumpGame(); Me(peer);
        var next=Living().OfType<GoldOre>().Single();
        var cut=Attach(next);
        Touch(next); Claim();
        Want(!Restored(cut),"level change setup");
        var world=Get<LootWorld>(peer.Run,"world");
        peer.Channel.Enter(world with { Ticket=world.Ticket with { Floor=world.Ticket.Floor+1 } },peer.Link);
        Want(Restored(cut) && clientCalls==paid && peer.Channel.Scope!=world.Scope,"level cut");
        Console.WriteLine("CUE PASS level cut");
    }
}
'@ | Set-Content -LiteralPath "$tests/fixtures/SharedLootGatewayPickupCues.cs" -Encoding utf8NoBOM
$cueCases=[ordered]@{TxPickupCues=10;TxPickupCuts=3;TxPickupOff=1;TxPickupEnd=1;TxPickupDeny=1}
foreach($name in $cueCases.Keys){
    $lines=@(& "$PSHOME/pwsh.exe" -NoProfile -File "$tests/Test-SharedLootGateway.ps1" -Build $Build -Case $name -RefDir $RefDir -WorkDir "$root/$name")
    $lines
    if($LASTEXITCODE -or @($lines -like "CUE PASS *").Count -ne $cueCases[$name]){$failed++; "FAIL $name"}
}
"pickup review cases=$($cases.Count+$cueCases.Count) failures=$failed"
exit [int]($failed -ne 0)
