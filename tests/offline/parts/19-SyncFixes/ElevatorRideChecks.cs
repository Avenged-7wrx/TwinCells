using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Newtonsoft.Json;

// Managed checks of the U11 elevator fix (PLAN-ALPHA2.md issue 4), compiled by alpha2-elevator\Test-Managed.ps1 together
// with EVERY CoopSyncFixes source of the folder under test (the production text, never a copy) and the pack's reference
// set. Three groups:
//   rules   CoopSyncFixesElevatorRide (pure): rider test equal to Alpha1, RIDE freshness/send/accept rules, pin window,
//           deadband and error buckets, optional token, fault gate, log limiter;
//   pins    every IL pin against the release base DLL file (System.Reflection.Metadata, read only) and against the
//           runtime-loaded base assembly (the API production uses);
//   csf     the real CoopSyncFixes members by reflection: Alpha1 JSON text kept for SUB/ACT/ACK/STATE, RIDE round trip,
//           the Alpha1 ElevatorProbe.ManagedChecks regression set (STATE/ACK acceptance, mandatory +csfelev1), the
//           whole handshake validator chain with and without +csfelev2, and the glue (which method calls which rule).
// Not a game test: no native object is touched, no hook is installed (the test process never runs Initialize).
// M1 B10a-cont (derived from Alpha2 tests/suite-files/CoopSyncFixes/ElevatorRideChecks.cs, C8469F76; migration design 4.1 row B10
// "ElevatorRideChecks without the pin section"; port review 6 P2): M1 deletes CoopSyncFixesElevatorRide.Pins and
// PinMatches with their two call sites (GetILAsByteArray and the 64-hex literals; G-IL -Scope legacy pins the seven legacy
// bodies, M0b changed four of them on purpose), so the pins group is comment lines (its 24 checks), the 7 checks "pin matches
// the loaded base assembly" of the csf group are comment lines, and the two glue checks of InitializeElevatorRide and
// InitializeElevatorProtocol no longer list CoopSyncFixesElevatorRide.PinMatches among the calls they expect (their names stay
// Alpha2's). The four direct calls of the advertisers AdvertiseElevators and AdvertiseElevatorRide pass their arguments for
// the parameter count the build gives them: each is a postfix on two targets, so the parts pass adds the trailing
// MethodBase __originalMethod of its counter, which is null for an ordinary call (src/Platform/PatchCounters.cs Hit; G-PARITY
// COUNTER). Check also writes one named result line per check into Results ("PASS <name>" / "FAIL <name>"). baseDll is read
// by no check now. Everything else is Alpha2's, compiled by build/gates/G9.ps1 into the bound suite bound.SyncFixes (mode
// elevator) against the CoopSyncFixes inside TwinCells.dll (InternalsVisibleTo of TwinCells.Tests.Parts).
public static class CoopSyncFixesElevatorRideChecks
{
    static readonly List<string> Failed=new();static int Total;public static readonly List<string> Results=new();
    static void Check(bool ok,string name){Total++;Results.Add((ok?"PASS ":"FAIL ")+name);if(!ok)Failed.Add(name);}
    const BindingFlags S=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    const BindingFlags I=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;

    public static string[] Run(string baseDll,out int total,out string[] notes)
    {
        Failed.Clear();Results.Clear();Total=0;var log=new List<string>();
        Rules();
        DrawHeight();
        LiftEdges();
        StartRequests();
        OwnLifts();
        // Pins(baseDll,log);   // M1 B10a-cont: the pin section is not run (header)
        try{Csf(log);}catch(Exception e){Check(false,"csf group threw "+e.GetBaseException().GetType().Name+": "+e.GetBaseException().Message);}
        try{HostStateSends();}catch(Exception e){Check(false,"host STATE group threw "+e.GetBaseException().GetType().Name+": "+e.GetBaseException().Message);}
        total=Total;notes=log.ToArray();return Failed.ToArray();
    }

    static void DrawHeight()
    {
        var lift = new IntPtr(1);
        var rider = new IntPtr(2);
        long hz = System.Diagnostics.Stopwatch.Frequency;
        foreach (int fps in new[] { 60, 144, 240 })
        foreach (int direction in new[] { -1, 1 })
        {
            var draw = new CoopSyncFixesElevatorRide.DrawHeight();
            double previous = 2400;
            bool bounded = true;
            int advanced = 0, moving = 0;
            for (int frame = 0; frame <= 2 * fps; frame++)
            {
                double raw = 2400 + direction * 10 * Math.Min(30, 30 * frame / fps);
                double y = draw.Sample(frame * hz / fps, frame, lift, rider, raw);
                double lag = (raw - y) * direction;
                bounded &= lag >= -0.00001 && lag <= 12.00001 && (y - previous) * direction >= -0.00001;
                if (frame >= fps / 4 && frame <= fps)
                {
                    moving++;
                    if (Math.Abs(y - previous) > 0.00001) advanced++;
                }
                if (frame > fps + fps / 30 + 1) bounded &= y == raw;
                previous = y;
            }
            Check(bounded && advanced * 100 >= 95 * moving,
                $"draw height: each direction blends 30 Hz physics with at least 95% moving frames, 12 px bound and exact stop (dir={direction}, fps={fps})");
        }

        var reset = new CoopSyncFixesElevatorRide.DrawHeight();
        Check(reset.Sample(0, 0, lift, rider, 100) == 100 && reset.Sample(hz / 30, 1, lift, rider, 110) == 100,
            "draw height: a continuous step starts from the previous displayed height");
        Check(reset.Sample(hz / 25, 2, lift, new IntPtr(3), 114) == 114,
            "draw height: a replaced ghost starts on the new native foot");
        Check(reset.Sample(hz / 20, 3, new IntPtr(4), new IntPtr(3), 118) == 118,
            "draw height: a replaced lift starts on the new native foot");
        var nextLift = new IntPtr(4);
        var nextRider = new IntPtr(3);
        Check(reset.Sample(hz / 15, 5, nextLift, nextRider, 122) == 122,
            "draw height: a missed draw frame drops the old segment");
        Check(reset.Sample(hz / 2, 6, nextLift, nextRider, 126) == 126 &&
            reset.Sample(hz / 3, 7, nextLift, nextRider, 130) == 130,
            "draw height: a stall or a backward clock drops the old segment");
        Check(reset.Sample(hz / 3, 8, nextLift, nextRider, 165) == 165,
            "draw height: travel over one cell cuts to the native position");
    }

    // ---------------- rules ----------------
    static bool Alpha1Rider(int heroCx,double heroFoot,double heroVy,int liftCx,int cWid,double oldFoot)=>
        heroCx>=liftCx-cWid*.5 && heroCx<liftCx+cWid*.5 && Math.Abs(heroFoot-oldFoot)<=2 && heroVy>=0;   // Alpha1 Elevators.cs:202-204
    static void Rules()
    {
        // Rider test: equal to the Alpha1 expression on a grid with every boundary.
        int same=0,cases=0;
        foreach(int w in new[]{1,3,4,5})foreach(int dx in new[]{-4,-3,-2,-1,0,1,2,3,4})foreach(double df in new[]{-2.0001,-2,-1,0,1,1.9999,2,2.0001,30})
        foreach(double vy in new[]{-0.5,-1e-9,0,1e-9,0.5})
        {
            cases++;int cx=156;double lf=2304;
            if(CoopSyncFixesElevatorRide.RiderOn(cx+dx,lf+df,vy,cx,w,lf)==Alpha1Rider(cx+dx,lf+df,vy,cx,w,lf))same++;
        }
        Check(same==cases && cases==4*9*9*5,"rider test equals Alpha1 Elevators.cs:202-204 on "+cases+" grid cases");
        Check(CoopSyncFixesElevatorRide.RiderOn(154,2304,0,156,4,2304),"rider: left edge column (cx-w/2) included");
        Check(!CoopSyncFixesElevatorRide.RiderOn(158,2304,0,156,4,2304),"rider: right edge column (cx+w/2) excluded");
        Check(CoopSyncFixesElevatorRide.RiderOn(156,2306,0,156,4,2304) && !CoopSyncFixesElevatorRide.RiderOn(156,2306.01,0,156,4,2304),"rider: feet within 2 px");
        Check(!CoopSyncFixesElevatorRide.RiderOn(156,2304,-0.01,156,4,2304),"rider: a rising (jumping) hero does not ride");

        // RIDE validity: 1500 ms, the protocol's own message bound (checked against FreshElevatorMessage in the csf group).
        // The first native run (a2-U11-elevator-2) dropped the pin with 400 ms on partner stalls of 300-500 ms.
        Check(!CoopSyncFixesElevatorRide.RideFresh(1000,0),"fresh: never-received is stale");
        Check(CoopSyncFixesElevatorRide.RideFresh(1000,1000) && CoopSyncFixesElevatorRide.RideFresh(2500,1000),"fresh: 0..1500 ms");
        Check(!CoopSyncFixesElevatorRide.RideFresh(2501,1000),"fresh: 1501 ms is stale");
        Check(CoopSyncFixesElevatorRide.RideFresh(1520,1000),"fresh: a 420 ms report gap (the a2-U11-elevator-2 none-up drop) is still presented");
        Check(!CoopSyncFixesElevatorRide.RideFresh(999,1000),"fresh: a future stamp is refused");
        Check(CoopSyncFixesElevatorRide.FreshMs==1500,"fresh: window 1500 ms");
        // Worst gap between two RIDE arrivals: 100 ms send period + the plan's (200-80) ms jitter + a 1 s stall of either
        // game + two 60 fps frames of pump phase; it must stay inside the window, with the send period at 10 Hz.
        Check(CoopSyncFixesElevatorRide.SendIntervalMs+(200-80)+1000+2*17<CoopSyncFixesElevatorRide.FreshMs,"fresh: window covers the jitter test plus a 1 s partner stall at 10 Hz");

        // Lift motion and the pin window.
        Check(!CoopSyncFixesElevatorRide.LiftMoving(2304,2304,0,0),"moving: lift at rest");
        Check(!CoopSyncFixesElevatorRide.LiftMoving(2304.5,2304,0,0) && CoopSyncFixesElevatorRide.LiftMoving(2304.51,2304,0,0),"moving: 0.5 px target tolerance");
        Check(CoopSyncFixesElevatorRide.LiftMoving(2304,2304,0.06,0) && !CoopSyncFixesElevatorRide.LiftMoving(2304,2304,0.03,0.02),"moving: velocity tolerance 0.05 cell/tick (dy+bdy)");
        Check(CoopSyncFixesElevatorRide.LiftMoving(2600,2304,-0.36,0),"moving: mid-ride");
        Check(!CoopSyncFixesElevatorRide.LiftMoving(double.NaN,2304,double.NaN,0),"moving: NaN is not motion");
        Check(CoopSyncFixesElevatorRide.PinWindow(true,5000,0,false) && CoopSyncFixesElevatorRide.PinWindow(true,5000,0,true),"pin: while the host lift moves");
        Check(!CoopSyncFixesElevatorRide.PinWindow(false,5000,0,false) && !CoopSyncFixesElevatorRide.PinWindow(false,5000,0,true),"pin: never moved, no pin");
        Check(CoopSyncFixesElevatorRide.PinWindow(false,5600,5000,true) && !CoopSyncFixesElevatorRide.PinWindow(false,5601,5000,true),"pin: held 600 ms after the stop once the partner stands on the platform");
        Check(CoopSyncFixesElevatorRide.PinWindow(false,5601,5000,false) && CoopSyncFixesElevatorRide.PinWindow(false,6500,5000,false) && !CoopSyncFixesElevatorRide.PinWindow(false,6501,5000,false),"pin: held up to 1500 ms while the partner has not arrived");
        Check(CoopSyncFixesElevatorRide.StopHoldMs==600 && CoopSyncFixesElevatorRide.StopHoldMaxMs==1500 && CoopSyncFixesElevatorRide.StopHoldMaxMs<=CoopSyncFixesElevatorRide.FreshMs,"pin: stop hold 600..1500 ms, never beyond the RIDE window");
        Check(!CoopSyncFixesElevatorRide.PinWindow(false,4999,5000,false) && !CoopSyncFixesElevatorRide.PinWindow(false,4999,5000,true),"pin: clock going back refused");
        Check(CoopSyncFixesElevatorRide.Settled(2304,2304) && CoopSyncFixesElevatorRide.Settled(2306,2304) && CoopSyncFixesElevatorRide.Settled(2302,2304),"settled: feet within 2 px of the platform");
        Check(!CoopSyncFixesElevatorRide.Settled(2306.01,2304) && !CoopSyncFixesElevatorRide.Settled(2301.99,2304) && !CoopSyncFixesElevatorRide.Settled(4390,4296.5),"settled: a lagging POS (2 px or more off) has not arrived");
        Check(!CoopSyncFixesElevatorRide.Settled(double.NaN,2304) && !CoopSyncFixesElevatorRide.Settled(2304,double.PositiveInfinity),"settled: non-finite is never settled");

        // Partner position must lie on the platform columns and inside the shaft (track 154:157:95:118:4, cx=156).
        Check(CoopSyncFixesElevatorRide.RemoteOnLift(3744,2600,156,4,95,118),"onlift: centre of the shaft");
        Check(CoopSyncFixesElevatorRide.RemoteOnLift(3687.61,2600,156,4,95,118) && !CoopSyncFixesElevatorRide.RemoteOnLift(3687.59,2600,156,4,95,118),"onlift: left margin 0.35 cell ((156-2-0.35)*24)");
        Check(!CoopSyncFixesElevatorRide.RemoteOnLift(3800.4,2600,156,4,95,118) && CoopSyncFixesElevatorRide.RemoteOnLift(3800.3,2600,156,4,95,118),"onlift: right margin exclusive");
        Check(CoopSyncFixesElevatorRide.RemoteOnLift(3744,2256,156,4,95,118) && !CoopSyncFixesElevatorRide.RemoteOnLift(3744,2255.9,156,4,95,118),"onlift: top of shaft minus 2 cells");
        Check(CoopSyncFixesElevatorRide.RemoteOnLift(3744,2904,156,4,95,118) && !CoopSyncFixesElevatorRide.RemoteOnLift(3744,2904.1,156,4,95,118),"onlift: bottom of shaft plus 2 cells");
        Check(!CoopSyncFixesElevatorRide.RemoteOnLift(double.NaN,2600,156,4,95,118) && !CoopSyncFixesElevatorRide.RemoteOnLift(3744,double.PositiveInfinity,156,4,95,118),"onlift: non-finite POS refused");
        Check(CoopSyncFixesElevatorRide.PinnedY(2304)==2303.8,"pin: feet 0.2 px above the platform top, as the base mod draws a POS");

        // Client send schedule.
        const int N=CoopSyncFixesElevatorRide.SendNone,On=CoopSyncFixesElevatorRide.SendOn,Off=CoopSyncFixesElevatorRide.SendOff;
        Check(CoopSyncFixesElevatorRide.SendAction("1:2:3:4:1",null,1000,0)==On,"send: ride start sends at once");
        Check(CoopSyncFixesElevatorRide.SendAction("1:2:3:4:1","1:2:3:4:1",1050,1000)==N,"send: no resend before 100 ms");
        Check(CoopSyncFixesElevatorRide.SendAction("1:2:3:4:1","1:2:3:4:1",1100,1000)==On,"send: resend every 100 ms");
        Check(CoopSyncFixesElevatorRide.SendAction("5:6:7:8:1","1:2:3:4:1",1010,1000)==On,"send: a new track is sent at once");
        Check(CoopSyncFixesElevatorRide.SendAction(null,"1:2:3:4:1",1010,1000)==Off,"send: ride end sends one RIDE off");
        Check(CoopSyncFixesElevatorRide.SendAction(null,null,5000,1000)==N,"send: nothing while not riding");
        Check(CoopSyncFixesElevatorRide.SendAction("1:2:3:4:1","1:2:3:4:1",900,1000)==On,"send: clock going back resends");

        // Host message kinds: explicit dispatch, RIDE only while RIDE runs.
        Check(CoopSyncFixesElevatorRide.HostKind("SUB",false)==CoopSyncFixesElevatorRide.HostSub && CoopSyncFixesElevatorRide.HostKind("ACT",false)==CoopSyncFixesElevatorRide.HostAct,"kind: SUB/ACT unchanged");
        Check(CoopSyncFixesElevatorRide.HostKind("RIDE",true)==CoopSyncFixesElevatorRide.HostRide && CoopSyncFixesElevatorRide.HostKind("RIDE",false)==CoopSyncFixesElevatorRide.HostDrop,"kind: RIDE only with RIDE running");
        foreach(var k in new[]{"ACK","STATE","ride","",null,"ACT "})Check(CoopSyncFixesElevatorRide.HostKind(k,true)==CoopSyncFixesElevatorRide.HostDrop,"kind: '"+k+"' is dropped (not an activation)");

        // RIDE validation.
        Check(CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",1,12.5,1) && CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",0,0,7),"ride: valid on/off");
        Check(!CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",2,0,1) && !CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",-1,0,1),"ride: flag 0/1 only");
        Check(!CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",1,0,0),"ride: sequence must be positive");
        Check(!CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",1,double.NaN,1) && !CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",1,1537,1) && CoopSyncFixesElevatorRide.ValidRide("154:157:95:118:4",1,-1536,1),"ride: offset finite, within 64 cells");
        foreach(var t in new[]{null,"","154:157:95:118","154:157:95:118:4:1","a:157:95:118:4","157:154:95:118:4","154:157:118:95:4","154:157:95:118:0","154:157:95:118:101","+154:157:95:118:4","0154:157:95:118:4"," 154:157:95:118:4",new string('1',201)})
            Check(!CoopSyncFixesElevatorRide.ValidTrack(t),"track: refused '"+(t?.Length>40?t.Substring(0,40)+"...":t)+"'");
        Check(CoopSyncFixesElevatorRide.ValidTrack("-2:3:0:0:1"),"track: canonical negative accepted");

        // (B) Deadband and error histogram.
        Check(CoopSyncFixesElevatorRide.DeadbandPx(0)==6,"deadband: 6 px at rest (plan)");
        Check(Math.Abs(CoopSyncFixesElevatorRide.DeadbandPx(-0.3642)-(0.3642*24+2))<1e-9,"deadband: one native tick + 2 px at speed");
        Check(CoopSyncFixesElevatorRide.DeadbandPx(0.1)==6,"deadband: floor 6 px while slow");
        Check(CoopSyncFixesElevatorRide.DeadbandPx(5)==24 && CoopSyncFixesElevatorRide.DeadbandPx(double.PositiveInfinity)==24,"deadband: capped at one cell");
        Check(CoopSyncFixesElevatorRide.SkipState("t","t",-1,-1,2304,2304,-8.9,-0.3517),"deadband: a one-tick phase error at full speed is skipped");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","t",-1,-1,2304,2304,-17.9,-0.3517),"deadband: a two-tick error is applied");
        Check(CoopSyncFixesElevatorRide.SkipState("t","t",1,1,2856,2856,6,0) && !CoopSyncFixesElevatorRide.SkipState("t","t",1,1,2856,2856,6.01,0),"deadband: 6 px edge while slow");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","t",0,-1,2304,2304,1,-0.3),"deadband: a stop (direction change) always snaps");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","t",-1,0,2304,2856,1,0),"deadband: a start always snaps");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","t",-1,-1,2304,2856,1,-0.3),"deadband: a new target always snaps");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","u",-1,-1,2304,2304,1,-0.3) && !CoopSyncFixesElevatorRide.SkipState(null,null,-1,-1,2304,2304,1,-0.3),"deadband: other or unknown track snaps");
        Check(!CoopSyncFixesElevatorRide.SkipState("t","t",-1,-1,2304,2304,double.NaN,-0.3) && !CoopSyncFixesElevatorRide.SkipState("t","t",-1,-1,2304,2304,1,double.NaN),"deadband: non-finite input snaps");
        double[] edges={0,1,1.0001,3,3.0001,6,6.0001,12,12.0001,24,24.0001,48,48.0001,1e9,double.NaN};int[] want={0,0,1,1,2,2,3,3,4,4,5,5,6,6,6};
        bool bucketsOk=true;for(int i=0;i<edges.Length;i++)bucketsOk&=CoopSyncFixesElevatorRide.ErrorBucket(edges[i])==want[i];
        Check(bucketsOk && CoopSyncFixesElevatorRide.ErrorBucketCount==7,"histogram: bucket edges 1/3/6/12/24/48 px");

        // Fault gate and log limiter.
        Check(!CoopSyncFixesElevatorRide.FaultTrips(2) && CoopSyncFixesElevatorRide.FaultTrips(3),"fault gate: trips at 3");
        long window=0;int used=0;int allowed=0;for(int i=0;i<30;i++)if(CoopSyncFixesElevatorRide.LogAllowed(1000+i,ref window,ref used))allowed++;
        Check(allowed==20,"log: 20 lines per minute");
        Check(CoopSyncFixesElevatorRide.LogAllowed(61000,ref window,ref used) && used==1,"log: a new window after 60 s");
        Check(CoopSyncFixesElevatorRide.LogAllowed(500,ref window,ref used) && window==500,"log: clock going back opens a new window");

        // Optional capability token.
        const string a2="WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n";
        Check(CoopSyncFixesElevatorRide.HasToken(a2) && !CoopSyncFixesElevatorRide.HasToken("WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1\n"),"token: present/absent");
        Check(!CoopSyncFixesElevatorRide.HasToken("WELCOME|19|0.8.91+csfelev20") && !CoopSyncFixesElevatorRide.HasToken("WELCOME|19|0.8.91+csfelev2+csfelev2"),"token: longer or repeated token is not ours");
        Check(!CoopSyncFixesElevatorRide.HasToken("WELCOME|0.8.91+csfelev2") && !CoopSyncFixesElevatorRide.HasToken(null),"token: needs the 3-field line");
        string s=a2;Check(CoopSyncFixesElevatorRide.TryStripToken(ref s) && s=="WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1","token: strip exactly ours");
        s="HELLO|19|0.8.91+csf1.3a+csfelev2+csfcine1+csfelev1";Check(CoopSyncFixesElevatorRide.TryStripToken(ref s) && s=="HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1","token: strip in the middle");
        s="HELLO|19|0.8.91+csf1.3a\n";Check(!CoopSyncFixesElevatorRide.TryStripToken(ref s) && s=="HELLO|19|0.8.91+csf1.3a\n","token: absent leaves the line untouched");
        s="HELLO|19|0.8.91+csfelev20";Check(!CoopSyncFixesElevatorRide.TryStripToken(ref s) && s=="HELLO|19|0.8.91+csfelev20","token: a longer token is left to the strict validators");
        Check(CoopSyncFixesElevatorRide.AppendToken("HELLO|19|0.8.91+csfelev1\r\n")=="HELLO|19|0.8.91+csfelev1+csfelev2\n","token: append after trimming the line end");
    }

    // ---------------- pins (M1 B10a-cont: not run; the group is comment lines, see the header) ----------------
//M1     static Dictionary<string,byte[]> FileIl(string dll,IEnumerable<(string Owner,string Name)> want)
//M1     {
//M1         var map=new Dictionary<string,byte[]>();var keys=new HashSet<string>(want.Select(w=>w.Owner+"."+w.Name));
//M1         using var fs=File.OpenRead(dll);using var pe=new PEReader(fs);var md=pe.GetMetadataReader();
//M1         foreach(var th in md.TypeDefinitions)
//M1         {
//M1             var t=md.GetTypeDefinition(th);var ns=md.GetString(t.Namespace);var tn=md.GetString(t.Name);
//M1             string owner=ns=="DeadCellsMultiplayerMod" && tn=="ModEntry"?"ModEntry":ns=="" && tn=="NetNode"?"NetNode":null;if(owner==null)continue;
//M1             foreach(var mh in t.GetMethods())
//M1             {
//M1                 var m=md.GetMethodDefinition(mh);var key=owner+"."+md.GetString(m.Name);
//M1                 if(!keys.Contains(key) || m.RelativeVirtualAddress==0)continue;
//M1                 if(map.ContainsKey(key)){map[key]=null;continue;}   // an overload makes the name ambiguous
//M1                 map[key]=pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes();
//M1             }
//M1         }
//M1         return map;
//M1     }
//M1     static void Pins(string baseDll,List<string> log)
//M1     {
//M1         var pins=CoopSyncFixesElevatorRide.Pins;
//M1         Check(pins.Length==7 && pins.Select(p=>p.Owner+"."+p.Name).Distinct().Count()==7,"pins: seven distinct members");
//M1         bool fileOk=File.Exists(baseDll);
//M1         Check(fileOk && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(baseDll)))=="378BE6B0B8517A2C2F50A7A95DD240A4F9026F34AE0FDE1A40576D0E77520D28","pins: the base DLL read is the release 378BE6B0");
//M1         if(!fileOk)return;
//M1         var il=FileIl(baseDll,pins.Select(p=>(p.Owner,p.Name)));
//M1         foreach(var p in pins)
//M1         {
//M1             il.TryGetValue(p.Owner+"."+p.Name,out var bytes);
//M1             Check(bytes!=null && CoopSyncFixesElevatorRide.PinMatches(p.Owner,p.Name,bytes),"pin matches the release file: "+p.Owner+"."+p.Name);
//M1             if(bytes!=null){var copy=(byte[])bytes.Clone();copy[copy.Length/2]^=0x01;Check(!CoopSyncFixesElevatorRide.PinMatches(p.Owner,p.Name,copy),"pin refuses a changed byte: "+p.Owner+"."+p.Name);
//M1                 Check(!CoopSyncFixesElevatorRide.PinMatches(p.Owner,p.Name,bytes.Take(bytes.Length-1).ToArray()),"pin refuses a shorter body: "+p.Owner+"."+p.Name);}
//M1             log.Add("pin "+p.Owner+"."+p.Name+" il="+p.Length+" sha="+p.Sha.Substring(0,16));
//M1         }
//M1         Check(!CoopSyncFixesElevatorRide.PinMatches("NetNode","HandleLine",new byte[]{0}) && !CoopSyncFixesElevatorRide.PinMatches("ModEntry","ReceiveGhostCoords",null),"pin: unknown member or null IL refused");
//M1     }

    // ---------------- csf (reflection on the real CoopSyncFixes) ----------------
#pragma warning disable 0649   // assigned by reflection only
    sealed class Alpha1Message   // field-for-field copy of the Alpha1 ElevatorMessage (ElevatorProtocol.cs:20-28, seed FFF00CA3)
    {
        public int V=1,Sender,Cx,Cy,Left,Right,Top,Bottom,Width,MoveDir;
        public long Epoch,Sequence,Request,BuildSerial;
        public string Kind,Token,Floor,Boot,Track,ConnectionNonce;
        [JsonIgnore] public object ReceivedConnection;
        [JsonIgnore] public long ReceivedAt;
        public double Xr,Yr,Ty,Dy,Bdy,Speed;
    }
#pragma warning restore 0649
    static readonly Dictionary<short,OpCode> Ops=typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static).Select(f=>(OpCode)f.GetValue(null)).ToDictionary(o=>o.Value);
    // Called methods ("Type.Name"), string literals ("\"text") and fields ("F:Type.Name") of one method body.
    static List<string> Uses(MethodBase m,bool branches=false)
    {
        var il=m.GetMethodBody().GetILAsByteArray();var module=m.Module;var list=new List<string>();
        for(int i=0;i<il.Length;)
        {
            short v=il[i]==0xFE?(short)(0xFE00|il[i+1]):il[i];i+=il[i]==0xFE?2:1;
            if(!Ops.TryGetValue(v,out var op))throw new InvalidOperationException("unknown opcode in "+m.Name);
            if(branches && op.FlowControl==FlowControl.Cond_Branch)list.Add("branch");
            int size=op.OperandType switch{OperandType.InlineNone=>0,OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar=>1,
                OperandType.InlineVar=>2,OperandType.InlineI8 or OperandType.InlineR=>8,OperandType.InlineSwitch=>4+4*BitConverter.ToInt32(il,i),_=>4};
            int token=size==4?BitConverter.ToInt32(il,i):0;
            try
            {
                if(op.OperandType==OperandType.InlineMethod){var t=module.ResolveMethod(token);list.Add(t.DeclaringType?.Name+"."+t.Name);}
                else if(op.OperandType==OperandType.InlineString)list.Add("\""+module.ResolveString(token));
                else if(op.OperandType==OperandType.InlineField){var f=module.ResolveField(token);list.Add("F:"+f.DeclaringType?.Name+"."+f.Name);}
            }catch{list.Add("?unresolved");}
            i+=size;
        }
        return list;
    }
    sealed class RideLog : Serilog.Core.ILogEventSink
    {
        public readonly List<Serilog.Events.LogEvent> Lines=new();
        public void Emit(Serilog.Events.LogEvent line)=>Lines.Add(line);
        public object Value(int index,string key)=>((Serilog.Events.ScalarValue)Lines[index].Properties[key]).Value;
    }

    // B08. Exercise the same session records and decisions as the two network roles, without native objects.
    static void LiftEdges()
    {
        var csf=typeof(CoopSyncFixes);
        object New(string name)=>Activator.CreateInstance(csf.GetNestedType(name,BindingFlags.NonPublic),true);
        object Get(object owner,string name)=>owner.GetType().GetField(name,I).GetValue(owner);
        void Set(object owner,string name,object value)=>owner.GetType().GetField(name,I).SetValue(owner,value);
        MethodInfo Method(string name)=>csf.GetMethod(name,S)??throw new MissingMethodException(name);
        object Call(string name,params object[] args)=>Method(name).Invoke(null,args);
        void Group(string name,Action checks)
        {
            try{checks();}catch(Exception e){Check(false,"B08 "+name+" "+e.GetBaseException().Message);}
        }
        const string track="10:13:20:30:4",other="15:18:20:30:4",floor="lift-floor";
        var token=Guid.NewGuid().ToString("N");var boot=Guid.NewGuid().ToString("N");
        object Guest()
        {
            var s=New("ElevatorSession");
            Set(s,"Floor",floor);Set(s,"Token",token);Set(s,"LocalBuildSerial",4L);
            Set(s,"WelcomeAccepted",true);Set(s,"RemoteRide",true);
            return s;
        }
        object Message(string kind,long seq=1)
        {
            var m=New("ElevatorMessage");
            Set(m,"Kind",kind);Set(m,"Sender",1);Set(m,"Floor",floor);Set(m,"Token",token);
            Set(m,"BuildSerial",4L);Set(m,"Boot",boot);Set(m,"Epoch",5L);Set(m,"Sequence",seq);
            Set(m,"Track",track);Set(m,"Ride",1);Set(m,"Offset",3.5);Set(m,"ReceivedAt",1000L);
            return m;
        }
        bool Ack(object s)=>(bool)Call("AcceptElevatorClientMessage",s,Message("ACK"));
        var enabled=csf.GetField("ElevatorModuleInitialized",S);var ready=csf.GetField("ElevatorRideInitialized",S);
        var wasEnabled=enabled.GetValue(null);var wasReady=ready.GetValue(null);
        try
        {
            enabled.SetValue(null,true);ready.SetValue(null,true);
            Group("urgent",()=>
            {
                var s=New("ElevatorSession");
                void Capture(int dir,double speed,double target,string key=track)=>
                    Call("RecordHostElevatorState",s,key,1L,(10,13,20,30,4),(12,20,0d,1d,target,dir,speed,0d,2d));
                bool Due(long now)=>(bool)Call("TakeElevatorSend",s,now);
                bool Urgent()=>(bool)Get(s,"UrgentSend");
                Capture(1,0,504);Check(!Urgent() && Due(1000) && !Due(1099),"B08 idle capture respects cadence");
                Capture(1,0.2,504);Check(Urgent() && Due(1099) && !Urgent(),"B08 moving edge consumes urgency once");
                Capture(1,0.3,504);Capture(-1,0,504,other);
                Check(!Urgent() && !Due(1100),"B08 velocity changes and other tracks do not cause false edges");
                Capture(-1,0.3,504);Check(Urgent() && Due(1101),"B08 reversal bypasses cadence");
                Capture(-1,0,504);Check(Urgent() && Due(1102),"B08 stopped with same direction and target");
                Capture(-1,0,744);Capture(-1,0,744);
                Check(Urgent() && Due(1103) && !Due(1202) && Due(1203),"B08 target edge survives repeated capture and resets cadence");
                Capture(-1,0,720);Check(Urgent(),"B08 target alone while moving");
                var pump=Uses(Method("PumpElevators"));
                Check(pump.Any(x=>x.EndsWith(".onActivate",StringComparison.Ordinal)) && pump.Contains("CoopSyncFixes.TakeElevatorSend") &&
                    !pump.Contains("F:ElevatorSession.UrgentSend") && !pump.Contains("CoopSyncFixes.RecordHostElevatorState"),
                    "B08 ACT never marks or captures urgent STATE");
            });
            Group("intent",()=>
            {
                var s=Guest();var hero=new IntPtr(7);
                void Press(string key,long now)=>Call("QueueElevatorIntent",s,key,hero,now);
                string Take(long now,IntPtr h,bool riding)=>(string)Call("TakeElevatorIntent",s,h,riding,now);
                Press(other,900);Press(track,1000);
                Check(Take(1050,hero,true)==null && Ack(s) && Take(1499,hero,true)==track && Take(1499,hero,true)==null,
                    "B08 latest intent waits for ACK, replays once");
                Press(track,2000);Check(Take(2001,new IntPtr(8),true)==null && Take(2002,hero,true)==null,"B08 wrong hero drops intent");
                Press(track,3000);Check(Take(3500,hero,true)==null,"B08 intent expires at 500 ms");
                Press(track,4000);Check(Take(4050,hero,false)==null && Take(4051,hero,true)==null,"B08 no longer riding drops intent");
                Press(track,5000);Set(s,"RemoteRide",false);Check(Take(5010,hero,true)==null,"B08 no replay without token");
                var allow=Uses(Method("AllowElevatorActivation"));var replay=Uses(Method("ReplayElevatorIntent"));
                Check(allow.Contains("CoopSyncFixes.QueueElevatorIntent") && allow.Contains("CoopSyncFixes.SubscribeElevator") &&
                    Uses(Method("PumpElevators")).Contains("CoopSyncFixes.ReplayElevatorIntent") &&
                    replay.Contains("CoopSyncFixes.LocalElevatorPlayerDowned") && replay.Contains("CoopSyncFixesElevatorRide.RiderOn") &&
                    replay.Contains("CoopSyncFixes.SendElevatorAct") && allow.Contains("CoopSyncFixes.SendElevatorAct"),
                    "B08 pre-ACK SUB and replay share the live ACT sender");
                var act=Uses(Method("SendElevatorAct"));
                Check(!allow.Contains("F:InteractionSync.LocalLiftRequested") && act.IndexOf("CoopSyncFixes.SendElevatorRequest")>=0 &&
                    act.IndexOf("F:InteractionSync.LocalLiftRequested")>act.IndexOf("CoopSyncFixes.SendElevatorRequest"),
                    "B08 local feedback follows ACT submission");
            });
            Group("scan",()=>
            {
                var scan=New("ElevatorScan");var level=new IntPtr(3);var entities=new IntPtr(4);
                Set(scan,"Pointer",level);Set(scan,"Entities",entities);Set(scan,"Build",2);Set(scan,"Length",5);Set(scan,"Mutation",7L);
                Set(scan,"At",1000L);
                bool Reuse(long now,int build=2,int length=5,long mutation=7,int ptr=3,int list=4)=>
                    (bool)Call("SameElevatorScan",scan,new IntPtr(ptr),new IntPtr(list),build,now,length,mutation);
                Check(Reuse(1001) && Reuse(2999) && !Reuse(3000) && !Reuse(999),"B08 two-second scan lifetime and clock regression");
                Check(!Reuse(1500,3) && !Reuse(1500,length:6) && !Reuse(1500,mutation:8) &&
                    !Reuse(1500,ptr:2) && !Reuse(1500,list:3),"B08 build, length, mutation and pointer invalidation");
                var s=New("ElevatorSession");var peer=New("ElevatorPeer");
                bool Live(long now)=>(bool)Call("HasLiveElevatorPeer",s,now);
                Check(!Live(4000),"B08 no subscribers, no host STATE scan");
                ((System.Collections.IDictionary)Get(s,"Peers"))[2]=peer;Set(peer,"LastSeen",1000L);
                Check(Live(4000) && !Live(4001),"B08 last live peer expires after 3000 ms");
                var scanUses=Uses(Method("CurrentSimpleElevators"));
                Check(scanUses.Contains("CoopSyncFixes.SameElevatorScan") && !scanUses.Any(x=>x.Contains("ftime")) &&
                    scanUses.Contains("F:ElevatorScan.Indices") && scanUses.Contains("F:ElevatorScan.Tracks"),
                    "B08 scan keeps per-entry revalidation across frames");
            });
            Group("host observation",()=>
            {
                var pump=Uses(Method("PumpElevators"),true);
                int live=pump.IndexOf("CoopSyncFixes.HasLiveElevatorPeer"),observe=pump.IndexOf("CoopSyncFixes.TryObserveHostElevatorRide");
                int gate=live<0?-1:pump.IndexOf("branch",live);
                Check(live>=0 && live<observe && observe<gate && gate<pump.IndexOf("CoopSyncFixes.CurrentSimpleElevators"),
                    "B08 host ride observation precedes the live-peer return and STATE scan");
                var observer=Method("TryObserveHostElevatorRide");
                var ride=Uses(observer,true);
                int log=ride.IndexOf("CoopSyncFixes.ObserveElevatorRideEpisode");
                Check(observer.GetParameters().Last().ParameterType==typeof(bool) && log>=0 &&
                    ride.IndexOf("branch",log)>log && ride.IndexOf("branch",log)<ride.IndexOf("CoopSyncFixes.UniqueSimpleElevator"),
                    "B08 host observes before gating the RIDE track scan");
                Check(Uses(Method("RefreshElevatorSession")).Contains("CoopSyncFixes.RefreshElevatorFloor") &&
                    Uses(Method("RefreshElevatorFloor")).Contains("CoopSyncFixes.StopElevatorRideEpisode"),
                    "B08 session refresh closes the host episode on a floor change");
            });
            Group("host ride log",()=>
            {
                var s=New("ElevatorSession");var level=new IntPtr(7);var lift=new IntPtr(8);
                var host=(NetNode)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
                Set(host,"_role",NetRole.Host);
                void Floor(IntPtr pointer,string id)=>Call("RefreshElevatorFloor",host,s,pointer,1,id);
                void Board(long now)=>Call("StartElevatorRideEpisode",s,lift,level,now,"SimpleElevator",floor,track,"host-authority");
                bool Closed()=>(IntPtr)Get(s,"RideLogLift")==IntPtr.Zero && (IntPtr)Get(s,"RideLogLevel")==IntPtr.Zero;
                var sink=new RideLog();var previous=Serilog.Log.Logger;
                var saved=new[]{"ElevatorRideLogWindow","ElevatorRideLogUsed","ElevatorRideLogSuppressed","ElevatorStateErrorRideMax"}
                    .Select(n=>csf.GetField(n,S)).ToDictionary(f=>f,f=>f.GetValue(null));
                using var logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
                try
                {
                    Serilog.Log.Logger=logger;
                    Floor(level,floor);
                    Board(1000);
                    Check(sink.Lines.Count==1 && sink.Lines[0].MessageTemplate.Text.Contains("Elevator ride start ") &&
                        Equals(sink.Value(0,"Sync"),"host-authority") && Equals(sink.Value(0,"Track"),track),
                        "B08 host logs boarding without a subscriber");
                    // No local hero means a step off. No native level or transport is needed on this path.
                    bool live=(bool)Call("HasLiveElevatorPeer",s,3600L);
                    Call("TryObserveHostElevatorRide",host,s,null,3600L,live);
                    Check(!live && Closed() && sink.Lines.Count==2 && sink.Lines[1].MessageTemplate.Text.Contains("Elevator ride stop ") &&
                        Equals(sink.Value(1,"Seconds"),2.6) && Equals(sink.Value(1,"Track"),track) && (long)Get(s,"RideSequence")==0,
                        "B08 host logs step off at 2.6 seconds without a subscriber or RIDE send");
                    Board(Environment.TickCount64);
                    Floor(level,floor);
                    Check(!Closed() && sink.Lines.Count==3,"B08 refresh on the same floor keeps the second ride open");
                    Floor(level,"next");Floor(level,"next");
                    Check(Closed() && sink.Lines.Count==4 && sink.Lines[3].MessageTemplate.Text.Contains("Elevator ride stop ") &&
                        Equals(sink.Value(3,"Level"),floor),"B08 floor change closes exactly once with the old level id");
                    Board(Environment.TickCount64);
                    Floor(new IntPtr(9),"next");
                    Check(Closed() && sink.Lines.Count==6 && sink.Lines[5].MessageTemplate.Text.Contains("Elevator ride stop "),
                        "B08 level pointer change closes a ride even with the same floor key");
                }
                finally
                {
                    Serilog.Log.Logger=previous;
                    foreach(var pair in saved)pair.Key.SetValue(null,pair.Value);
                }
            });
            Group("host send",()=>
            {
                var peer=New("ElevatorPeer");var connection=new object();Set(peer,"Connection",connection);
                Set(peer,"LastSeen",1000L);
                int Action(string key,long now)=>(int)Call("HostRideAction",peer,key,now);
                Check(Action(track,1000)==0,"B08 missing peer capability cannot send host RIDE");
                var lobby=New("ElevatorSession");
                ((System.Collections.IDictionary)Get(lobby,"Peers"))[2]=peer;
                bool Regular(long at)=>(bool)Call("TakeRegularElevatorSend",lobby,at);
                Set(lobby,"UrgentSend",true);
                Check(Regular(1000) && !Regular(1099) && Regular(1100),"B08 non-token clock ignores urgency");
                Call("RememberElevatorHello",connection,"HELLO|112|build+csfelev1+csfelev20");
                Check(Action(track,1000)==0,"B08 longer token cannot enable host RIDE");
                connection=new object();Set(peer,"Connection",connection);
                Call("RememberElevatorHello",connection,"HELLO|112|build+csfelev1+csfelev2");
                Check(Action(track,1000)==1 && !Regular(1200),"B08 negotiated host RIDE on with separate STATE clock");
                Set(peer,"SentRideTrack",track);Set(peer,"SentRideAt",1000L);
                Check(Action(track,1099)==0 && Action(track,1100)==1 && Action(null,1001)==2 && Action(track,4001)==0,
                    "B08 host pacing, immediate off and stale subscription");
                ready.SetValue(null,false);Check(Action(track,1100)==0,"B08 no RIDE when WELCOME advertiser disabled");
                ready.SetValue(null,true);Set(peer,"Connection",new object());
                Check(Action(track,1100)==0,"B08 reused slot cannot inherit negotiation");
            });
            Group("transport negotiation",()=>
            {
                object Bare(Type type)=>System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
                foreach(bool steam in new[]{false,true})
                {
                    var node=(NetNode)Bare(typeof(NetNode));Set(node,"_role",NetRole.Host);Set(node,"_clientsLock",new object());
                    Set(node,"_useSteamTransport",steam);
                    var table=typeof(NetNode).GetField(steam?"_steamClients":"_clients",I);
                    var clients=(System.Collections.IDictionary)Activator.CreateInstance(table.FieldType);
                    table.SetValue(node,clients);
                    var peer=New("ElevatorPeer");Set(peer,"LastSeen",1000L);
                    int Hello(bool offered,bool complete)
                    {
                        var client=Bare(table.FieldType.GetGenericArguments()[1]);
                        if(complete)Set(client,"_handshakeComplete",1);
                        clients[2]=client;Set(peer,"Connection",client);
                        var hello="HELLO|112|build+csfelev1"+(offered?"+csfelev2":"");
                        Call("ReadElevatorWire",node,hello,2,null,false);
                        Set(client,"_handshakeComplete",1);
                        return (int)Call("HostRideAction",peer,track,1000L);
                    }
                    Check(Hello(true,false)==1 && Hello(false,false)==0 && Hello(true,true)==0,
                        "B08 initial HELLO only, transport scoped "+(steam?"Steam":"TCP"));
                }

                var guest=(NetNode)Bare(typeof(NetNode));Set(guest,"_role",NetRole.Client);Set(guest,"ID",2);
                using var lifetime=new System.Threading.CancellationTokenSource();
                Set(guest,"_cts",lifetime);Set(guest,"_client",Bare(typeof(System.Net.Sockets.TcpClient)));
                var context=New("JoinContext");Set(context,"Nonce","fixture");
                var joins=csf.GetField("ClientConnections",S).GetValue(null);
                joins.GetType().GetMethod("Add",I).Invoke(joins,new[]{guest,context});
                var sessions=csf.GetField("ElevatorSessions",S).GetValue(null);
                var session=Guest();Set(session,"RemoteRide",false);Set(session,"WelcomeAccepted",false);
                sessions.GetType().GetMethod("Add",I).Invoke(sessions,new[]{guest,session});
                var old=DeadCellsMultiplayerMod.ModEntry._net;
                try
                {
                    DeadCellsMultiplayerMod.ModEntry._net=guest;
                    void Welcome(bool offered)
                    {
                        var welcome="WELCOME|112|build+csfelev1"+(offered?"+csfelev2":"");
                        Call("ObserveElevatorHandshake",guest,"WELCOME",false);
                        Call("ObserveElevatorRideHandshake",guest,welcome,"WELCOME",false);
                    }
                    int Receive(string kind,string nonce)
                    {
                        var m=Message(kind);Set(m,"ConnectionNonce",nonce);
                        var line=(string)Call("ElevatorEncode",m);
                        Call("RecordReceivedLineAge",guest,line,null,Environment.TickCount64);
                        Call("ReadElevatorWire",guest,line,null,null,false);
                        return (int)Get(session,"Queued");
                    }
                    Welcome(false);
                    Check(Receive("RIDE","fixture")==0 && Receive("STATE","fixture")==1 && Receive("ACK","fixture")==2,
                        "B08 wire without WELCOME token keeps only STATE and ACK");
                    Welcome(true);
                    Check(Receive("RIDE","other")==2 && Receive("ACT","fixture")==2 && Receive("RIDE","fixture")==3,
                        "B08 negotiated guest wire admits only current connection host RIDE");
                }
                finally{DeadCellsMultiplayerMod.ModEntry._net=old;}
            });
            Group("guest pin",()=>
            {
                var s=Guest();var peers=(System.Collections.IDictionary)Get(s,"Peers");var ride=Message("RIDE");
                bool Accept(object m,bool host=false,long now=1010)=>(bool)Call("TryAcceptHostElevatorRide",s,m,host,null,now);
                Check(!Accept(ride) && Ack(s) && !Accept(ride,true),"B08 only a guest with an ACK accepts host RIDE");
                Set(s,"RemoteRide",false);Check(!Accept(ride),"B08 missing WELCOME +csfelev2 blocks host RIDE");
                Set(s,"RemoteRide",true);Set(s,"WelcomeAccepted",false);Check(!Accept(ride),"B08 WELCOME must be accepted");
                Set(s,"WelcomeAccepted",true);ready.SetValue(null,false);Check(!Accept(ride),"B08 RIDE fault gate at guest");
                ready.SetValue(null,true);
                foreach(var field in new Dictionary<string,object>{{"Token","other"},{"Floor","other"},{"Boot","other"},{"Sender",2},
                    {"Epoch",4L},{"BuildSerial",5L},{"Track","bad"},{"Offset",double.NaN},{"Ride",2},{"Kind","ACT"}})
                {
                    var bad=Message("RIDE");Set(bad,field.Key,field.Value);
                    Check(!Accept(bad),"B08 invalid host RIDE "+field.Key);
                }
                Set(s,"RideTrack",other);
                Check(!Accept(ride,false,2501) && Accept(ride) && !Accept(ride) && peers.Count==1 && peers.Contains(1),
                    "B08 fresh ordered host report targets remote id 1 only");
                var late=Message("RIDE",3);Set(late,"ReceivedAt",4001L);
                Check(!Accept(late,false,4001),"B08 fresh RIDE refused after subscription expired");
                var record=peers[1];
                Check((bool)Get(record,"RideOn") && (string)Get(record,"RideTrack")==track && (double)Get(record,"RideOffset")==3.5 &&
                    (string)Get(s,"RideTrack")==other,"B08 host record independent from local rider");
                var off=Message("RIDE",2);Set(off,"Ride",0);
                Check(Accept(off) && !(bool)Get(record,"RideOn") && !Accept(ride),"B08 RIDE off retains sequence fence");
                var next=Message("ACK");Set(next,"Epoch",6L);
                Check((bool)Call("AcceptElevatorClientMessage",s,next) && peers.Count==0 && !Accept(ride),"B08 new ACK epoch clears host pin");
                var draw=new CoopSyncFixesElevatorRide.DrawHeight();var lift=new IntPtr(9);var ghost=new IntPtr(11);
                draw.Sample(1,10,lift,ghost,240);
                var sample=draw.Sample(2,11,lift,ghost,252);
                Check(CoopSyncFixesElevatorRide.PinnedY(252)==251.8 && CoopSyncFixesElevatorRide.PinnedY(sample)==239.8,
                    "B08 host body uses lift height while sprite begins at previous drawn Y");
                Check(Uses(Method("ReadElevatorWire")).Contains("CoopSyncFixes.GuestElevatorKind") &&
                    Uses(Method("PumpElevators")).Contains("CoopSyncFixes.TryAcceptHostElevatorRide") &&
                    Uses(Method("TryObserveHostElevatorRide")).Contains("CoopSyncFixes.HostRideAction") &&
                    Uses(Method("PinElevatorRider")).Contains("CoopSyncFixes.UniqueSimpleElevator"),
                    "B08 WELCOME gate, guest dispatch, host send and unique local pin wired");
            });
        }
        finally{enabled.SetValue(null,wasEnabled);ready.SetValue(null,wasReady);}
    }

    // ---------------- B59: a guest starts its own lift (docs/protocol-113.md) ----------------
    // Members by name, so that a build without them fails each case under its own name instead of stopping the file.
    static class Lift
    {
        internal static readonly Type Fixes=typeof(CoopSyncFixes);
        internal static readonly Type Prediction=Fixes.Assembly.GetType("TwinCells.Network.LiftPrediction"),Motion=Fixes.Assembly.GetType("TwinCells.Network.LiftMotion"),
            Table=Fixes.Assembly.GetType("TwinCells.Network.Extensions113"),Flag=Fixes.Assembly.GetType("TwinCells.Network.Extension113");
        internal const string Floor="00000000-0000-0000-0000-000000000001:1:2:PrisonStart:0:3",Token="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Nonce="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",Boot="cccccccccccccccccccccccccccccccc";
        internal static object New(string name)=>Activator.CreateInstance(Fixes.GetNestedType(name,BindingFlags.NonPublic)??throw new MissingMemberException(name),true);
        internal static FieldInfo Field(object owner,string name)=>owner.GetType().GetField(name,I)??throw new MissingFieldException(owner.GetType().Name,name);
        internal static object Get(object owner,string name)=>owner.GetType().GetProperty(name,I)?.GetValue(owner)??Field(owner,name).GetValue(owner);
        internal static void Set(object owner,string name,object value)=>Field(owner,name).SetValue(owner,value);
        internal static MethodInfo Method(string name)=>Fixes.GetMethod(name,S)??throw new MissingMethodException("CoopSyncFixes",name);
        internal static object Call(string name,params object[] args)=>Method(name).Invoke(null,args);
        internal static bool Has(string name)=>Fixes.GetMethod(name,S)!=null;
        internal static object CallOr(string name,object missing,params object[] args)=>Has(name)?Call(name,args):missing;
        internal static bool MayStart(bool requests,bool occupied,double x,double y,int cx,int width,double foot,int top,int bottom)=>
            typeof(CoopSyncFixesElevatorRide).GetMethod("RemoteMayStart",S) is {} rule?(bool)rule.Invoke(null,new object[]{requests,occupied,x,y,cx,width,foot,top,bottom}):
                CoopSyncFixesElevatorRide.RemoteAtLift(requests,x,y,cx,width,foot,top,bottom);
        internal static FieldInfo Static(string name)=>Fixes.GetField(name,S)??throw new MissingFieldException("CoopSyncFixes",name);
        internal static System.Collections.IDictionary Map(object owner,string name)=>(System.Collections.IDictionary)Get(owner,name);
        internal static object Peer(bool requests=true)
        {
            var peer=New("ElevatorPeer");Set(peer,"Connection",new object());Set(peer,"Token",Token);Set(peer,"Floor",Floor);Set(peer,"BuildSerial",1L);
            Set(peer,"LastSeen",1000L);if(requests)Set(peer,"Requests",true);
            return peer;
        }
        internal static object Host()
        {var s=New("ElevatorSession");Set(s,"Floor",Floor);Set(s,"Boot",Boot);Set(s,"Epoch",9L);return s;}
        internal static object Guest()
        {
            var s=New("ElevatorSession");Set(s,"Floor",Floor);Set(s,"Token",Token);Set(s,"LocalBuildSerial",1L);Set(s,"WelcomeAccepted",true);
            Set(s,"RemoteBoot",Boot);Set(s,"RemoteEpoch",9L);Set(s,"LastAck",1000L);
            return s;
        }
        internal static object Message(string kind,params (string Name,object Value)[] fields)
        {
            var m=New("ElevatorMessage");Set(m,"Kind",kind);Set(m,"Token",Token);Set(m,"Floor",Floor);Set(m,"Boot",Boot);Set(m,"Epoch",9L);Set(m,"BuildSerial",1L);
            Set(m,"ConnectionNonce",Nonce);Set(m,"Track","2:4:2:8:2");Set(m,"ReceivedAt",1000L);
            foreach(var f in fields)Set(m,f.Name,f.Value);
            return m;
        }
        // The moving STATE of the specification.
        internal static object State(long request=0,long sequence=21,params (string Name,object Value)[] fields)
        {
            var m=Message("STATE",("Cx",3),("Cy",6),("Left",2),("Right",4),("Top",2),("Bottom",8),("Width",2),("MoveDir",-1),("Sequence",sequence),("Request",request),
                ("Xr",.5),("Yr",.5),("Ty",72.0),("Dy",-.1),("Speed",1.0));
            foreach(var f in fields)Set(m,f.Name,f.Value);
            return m;
        }
        internal static object Predict(long request,string track="2:4:2:8:2",long now=1000,double? rtt=null)=>
            Activator.CreateInstance(Prediction??throw new MissingMemberException("LiftPrediction"),I,null,new object[]{track,request,new IntPtr(1),new IntPtr(2),now,rtt},null);
        internal static string Stage(object prediction)=>Get(prediction,"Stage").ToString();
        internal static string Outcome(object prediction)=>Get(prediction,"Outcome").ToString();
        internal static object MotionOf(double foot,double target,double dy,int dir,double push=0,bool? moving=null)
        {
            var m=Activator.CreateInstance(Motion??throw new MissingMemberException("LiftMotion"));
            Set(m,"Foot",foot);Set(m,"Target",target);Set(m,"Dy",dy);Set(m,"Dir",dir);Set(m,"Push",push);
            Set(m,"Moving",moving??CoopSyncFixesElevatorRide.LiftMoving(foot,target,dy,0));
            return m;
        }
        internal static string Tick(object prediction,long now,bool riding,ref object lift,object state,object truth,double tolerance=6)
        {
            object[] args={now,riding,lift,state,truth,tolerance};
            var verdict=Prediction.GetMethod("Tick",I).Invoke(prediction,args).ToString();
            lift=args[2];return verdict;
        }
        internal static double Number(object motion,string name)=>Convert.ToDouble(Get(motion,name));
    }
    static void Case(string name,Action checks)
    {try{checks();}catch(Exception e){Check(false,"B59 "+name+": "+e.GetBaseException().GetType().Name+" "+e.GetBaseException().Message);}}

    // The native lift, from the game's bytecode: SimpleElevator.onActivate f@17642, Elevator.fixedUpdate f@8051, onArrival f@8047 and
    // the vertical part of Entity.updatePositionXY f@949. Acceleration .01, speed 2, friction .98, cells of 24 px, 30 ticks a second.
    sealed class NativeLift
    {
        internal const double Push=.02,Friction=.98;
        internal readonly double Top,Bottom;internal double Foot,Target,Dy,Rider;internal int Dir,Arrivals;internal bool Aboard=true;
        internal NativeLift(int cells,bool up){Top=504;Bottom=504+24*cells;Foot=Target=Rider=up?Bottom:Top;}
        internal bool Rests=>Foot==Target;
        internal int Row=>(int)Math.Ceiling(Foot/24)-1;   // endpoints keep yr=1
        internal double InRow=>Foot/24-Row;
        internal void Activate(){Target=Foot==Top?Bottom:Top;Dir=Foot<Target?1:-1;}
        internal void Tick()
        {
            bool carries=!Rests && Aboard && Math.Abs(Rider-Foot)<=2;
            if(!Rests)
            {
                if(Dir==1 && Foot>Target-10 || Dir==-1 && Foot<Target+10){Foot=Target;Dy=0;Arrivals++;}
                else Dy+=Foot<Target?Push:-Push;
                if(Dy>0 && Foot>=Bottom){Foot=Bottom;Dy=0;}
                if(Dy<0 && Foot<=Top){Foot=Top;Dy=0;}
            }
            Foot+=Dy*24;Dy*=Friction;if(Math.Abs(Dy)<=.01)Dy=0;
            if(carries)Rider=Foot;
        }
    }

    // One press on a guest that rides, against one host, both at 60 frames and 30 physics ticks a second. As in the game a frame runs
    // the native update first and the elevator pump after it. The messages, the pacing and the bookkeeping on both sides are the real
    // ones, and so are the decisions before a native tick. NativeLift stands in for the lift. The loops around them (PumpElevators,
    // BeforeElevatorPhysics, GuideElevator) read native objects, so the glue checks cover their order.
    sealed class LiftRide
    {
        internal int Rtt=80,Cells=24,Lose=-1,LeaveAfter=-1,AnswerAfter,StallFrom=-1,StallFor,CatchUp=1,HitchAt=-1,HitchFor,HitchTicks,Jitter;internal bool Up,Predict=true,GuestPresses=true;internal double PressAt=1500,HostPhase,HostPresses=double.NaN;internal string Answer="accept";
        internal double? Measured;
        // Results. Steps are the rider's pixels per physics tick, counted in the direction of the trip.
        internal double Start=-1,Decided=-1,Pop,Back,Return,Jolt,Ease,Slowest=1,Final,HostFinal,Gap,Correction;internal int HardSnaps,BackSnaps,Arrivals,Unheard;
        internal string Outcome="None";internal readonly List<string> Requests=new();

        internal LiftRide Run()
        {
            const long clock=100000;const double frame=1000/60.0;
            string track="10:13:20:"+(20+Cells)+":4";
            var host=Lift.Host();var guest=Lift.Guest();var peer=Lift.Peer(Predict);
            Lift.Set(peer,"LastSeen",clock);Lift.Map(host,"Peers")[2]=peer;Lift.Set(guest,"LastAck",clock);
            var hostLift=new NativeLift(Cells,Up);var lift=new NativeLift(Cells,Up);double rest=lift.Foot;int trip=Up?-1:1;
            var toGuest=new Queue<(double At,string Line)>();var toHost=new Queue<(double At,object Act)>();
            // GAMEFIX D6. The host's game stands still for a moment and catches up some of its ticks. Lines come late, but in order.
            var dice=new Random(Rtt*31+Cells+(int)HostPhase+HitchAt);double lastAt=0;bool hitched=false;
            void Post(double t,string line){lastAt=Math.Max(lastAt,t+Rtt/2.0+dice.Next(Jitter+1));toGuest.Enqueue((lastAt,line));}
            long sequence=0,request=0;int states=0;bool pressed=false,answered=false,hostPressed=false,caughtUp=false;object late=null;
            object prediction=null;double pressedAt=0,previous=0;int decided=0;bool heard=false;

            void Capture()=>Lift.Call("RecordHostElevatorState",host,track,++sequence,(10,13,20,20+Cells,4),
                (12,hostLift.Row,0d,hostLift.InRow,hostLift.Target,hostLift.Dir,hostLift.Dy,0d,2d));
            string Encode(object m)=>(string)Lift.Call("EncodeElevatorPeerMessage",peer,m,Lift.Nonce);
            void HostFrame(double t,bool physics)
            {
                long now=clock+(long)t;
                if(HitchAt>=0 && pressed && t>=pressedAt+HitchAt && !hitched)
                {
                    if(t<pressedAt+HitchAt+HitchFor)return;
                    hitched=true;for(int i=0;i<HitchTicks;i++){hostLift.Tick();Capture();}
                }
                if(physics){hostLift.Tick();Capture();}
                if(late==null && toHost.Count>0 && toHost.Peek().At<=t)late=toHost.Dequeue().Act;
                if(pressed && !hostPressed && t>=pressedAt+HostPresses){hostPressed=true;hostLift.Activate();}
                if(late!=null && !answered && Answer!="silence" && t>=AnswerAfter)
                {
                    answered=true;bool started=false;
                    if(!Predict || (bool)Lift.Call("TakeElevatorRequest",host,peer,late,Lift.Get(peer,"Connection"),clock))
                    {
                        if(Answer=="accept" && hostLift.Rests){hostLift.Activate();started=!hostLift.Rests;}
                        var nack=Predict?Lift.Call("AnswerElevatorRequest",host,peer,late,started):null;
                        if(nack!=null)Post(t,Encode(nack));
                    }
                }
                if((bool)Lift.Call("TakeElevatorSend",host,now) && Lift.Map(host,"Latest")[track] is {} state)
                {
                    var motion=Activator.CreateInstance(Lift.Fixes.GetNestedType("ElevatorMotion",BindingFlags.NonPublic),state);
                    if((bool)Lift.Call("ElevatorStateDue",peer,state,motion,now))
                    {
                        Lift.Set(state,"Token",Lift.Token);if(Predict)Lift.Call("StampElevatorRequest",host,peer,state);
                        var line=Encode(state);
                        if(pressed && ((long)Lift.Get(state,"Request")!=0 || !Predict && !hostLift.Rests || Answer!="accept")){if(states++!=Lose)Post(t,line);Requests.Add(Lift.Get(state,"Request")+(hostLift.Rests?"s":"m"));}
                        else Post(t,line);
                        var sent=Lift.Map(peer,"SentStates");sent[track]=Activator.CreateInstance(sent.GetType().GetGenericArguments()[1],motion,now);
                        if(Predict)Lift.Call("CompleteElevatorRequest",host,state);
                        Lift.Set(state,"Request",0L);
                    }
                }
            }
            void GuestFrame(double t,bool physics)
            {
                if(StallFrom>=0 && pressed && t>=pressedAt+StallFrom && !caughtUp)
                {
                    if(t<pressedAt+StallFrom+StallFor)return;
                    caughtUp=true;for(int i=1;i<CatchUp;i++)Physics(clock+(long)t,t);physics=true;
                }
                long now=clock+(long)t;
                if(physics)Physics(now,t);
                if(!pressed && t>=PressAt)
                {
                    pressed=true;
                    if(GuestPresses)toHost.Enqueue((t+Rtt/2.0,Lift.Message("ACT",("Track",track),("Request",++request))));
                    if(GuestPresses && Predict && Lift.Prediction!=null)
                    {
                        if(!(bool)Lift.Call("RestsLikeHost",Lift.Map(guest,"Truth")[track],lift.Row,lift.InRow,lift.Target))throw new InvalidOperationException("no rollback tuple");
                        prediction=Lift.Predict(request,track,now,Measured);Lift.Set(guest,"Prediction",prediction);
                        lift.Activate();
                    }
                    pressedAt=t;
                }
                if(LeaveAfter>=0 && pressed && t>=pressedAt+LeaveAfter)lift.Aboard=false;
                while(toGuest.Count>0 && toGuest.Peek().At<=t)
                {
                    var (at,line)=toGuest.Dequeue();
                    var m=Lift.Fixes.GetNestedType("ElevatorMessage",BindingFlags.NonPublic).GetMethod("FromLine",S).Invoke(null,new object[]{line});
                    Lift.Set(m,"ReceivedAt",clock+(long)at);Lift.Set(m,"Sender",1);Lift.Set(guest,"LastAck",now);
                    if((string)Lift.Get(m,"Kind")=="NACK")Lift.Call("AcceptElevatorNack",guest,m,now);
                    else Lift.Call("AcceptElevatorClientMessage",guest,m);
                }
                if(Predict)Lift.Call("ExpireElevatorPrediction",guest,now);
            }
            void Physics(long now,double t)
            {
                double before=lift.Rider;var latest=Lift.Map(guest,"Latest");var state=latest[track];latest.Remove(track);bool exact=false,returning=false;object steer=null;
                if(Predict && prediction==null && state!=null && pressed && lift.Aboard && Math.Abs(lift.Rider-lift.Foot)<=2 && Lift.Has("ShouldFollowElevator") &&
                    (bool)Lift.Call("ShouldFollowElevator",Lift.MotionOf(lift.Foot,lift.Target,lift.Dy,lift.Dir,NativeLift.Push),state))
                    Lift.Set(guest,"Prediction",prediction=Lift.Prediction.GetMethod("Follow",S).Invoke(null,new object[]{track,new IntPtr(1),new IntPtr(2),now}));
                var open=prediction;
                if(open!=null)
                {
                    object[] guided={guest,lift.Aboard,now,Lift.MotionOf(lift.Foot,lift.Target,lift.Dy,lift.Dir,NativeLift.Push),state};
                    var said=Lift.Method("StepElevatorPrediction").Invoke(null,guided);var verdict=said.ToString();state=guided[4];exact=verdict=="Restore";
                    // Without the rule of its own the build tells the pad on Restore, one tick after the lift is back.
                    heard|=Lift.Has("ElevatorStartTakenBack")?(bool)Lift.Call("ElevatorStartTakenBack",open,said,state):exact;
                    if(verdict=="Native"){lift.Target=Lift.Number(guided[3],"Target");lift.Dy=Lift.Number(guided[3],"Dy");lift.Dir=(int)Lift.Get(guided[3],"Dir");}
                    steer=Lift.Static("ElevatorSteered").GetValue(null);Lift.Static("ElevatorSteered").SetValue(null,null);
                    if(Outcome=="None" && Lift.Outcome(open)!="None"){Outcome=Lift.Outcome(open);Decided=t-pressedAt;Correction=(double)Lift.Get(open,"CorrectionPx");}
                    returning=Lift.Stage(open)=="Returning";
                    prediction=Lift.Field(guest,"Prediction").GetValue(guest);if(Ease==0 && Outcome!="None" && (prediction==null || Lift.Stage(prediction)=="Following"))Ease=t-pressedAt-Decided+100/3.0;
                }
                if(state!=null)
                {
                    double foot=((int)Lift.Get(state,"Cy")+(double)Lift.Get(state,"Yr"))*24,error=foot-lift.Foot;
                    if(exact || !CoopSyncFixesElevatorRide.SkipState(track,track,(int)Lift.Get(state,"MoveDir"),lift.Dir,(double)Lift.Get(state,"Ty"),lift.Target,error,lift.Dy))
                    {
                        bool riding=lift.Aboard && Math.Abs(lift.Rider-lift.Foot)<=2;
                        if(pressed && riding){Pop=Math.Max(Pop,Math.Abs(error));if(Math.Abs(error)>.01)HardSnaps++;if(CoopSyncFixesElevatorRide.BackSnap(error,lift.Dir,(int)Lift.Get(state,"MoveDir")))BackSnaps++;}
                        lift.Foot=foot;lift.Target=(double)Lift.Get(state,"Ty");lift.Dir=(int)Lift.Get(state,"MoveDir");lift.Dy=(double)Lift.Get(state,"Dy");
                        if(riding)lift.Rider=foot;
                    }
                }
                bool blending=steer!=null;
                double own=lift.Rests?0:((lift.Dy)*lift.Dir+NativeLift.Push)*24;
                if(blending)own=(((double)Lift.Prediction.GetField("_velocity",I).GetValue(steer))*lift.Dir+NativeLift.Push)*24;
                int arrivals=lift.Arrivals;lift.Tick();
                if(returning && lift.Rests && !heard)Unheard++;   // the pad sees the arrival of a lift that never left
                if(steer!=null)
                {
                    var motion=Lift.MotionOf(lift.Foot,lift.Target,lift.Dy,lift.Dir,NativeLift.Push);object[] args={motion,NativeLift.Friction};
                    if((bool)Lift.Prediction.GetMethod("Settle",I).Invoke(steer,args))lift.Dy=Lift.Number(args[0],"Dy");
                }
                if(!pressed)return;
                double step=(lift.Rider-before)*trip;
                if(Start<0 && lift.Foot!=rest)Start=t-pressedAt;
                if(Outcome!="None" && decided++<12 && lift.Arrivals==arrivals)Jolt=Math.Max(Jolt,Math.Abs(step-previous));   // 400 ms from the decision
                previous=step;
                if(lift.Arrivals!=arrivals)return;   // the game's own arrival puts a lift that ran past the end back by up to one step
                if(returning)Return=Math.Max(Return,Math.Abs(step));
                else if(Outcome!="None" || !Predict)Back=Math.Min(Back,step);
                if(blending && own>0)Slowest=Math.Min(Slowest,step/own);
                if(lift.Aboard)Gap=Math.Max(Gap,Math.Abs(lift.Rider-lift.Foot));
            }
            double nextGuest=0,nextHost=HostPhase;int guestFrames=0,hostFrames=0;
            Capture();
            while(Math.Min(nextGuest,nextHost)<9000)
            {
                if(nextGuest<=nextHost){GuestFrame(nextGuest,guestFrames++%2==0);nextGuest+=frame;}
                else{HostFrame(nextHost,hostFrames++%2==0);nextHost+=frame;}
            }
            Final=lift.Foot;HostFinal=hostLift.Foot;Arrivals=lift.Arrivals;
            return this;
        }
    }
    // LIFTA (audit C3). The guest rides a lift while the host leaves the map through a door and comes back. What he says about his room
    // travels on the same ordered line as the lift messages. His map stands still from the first moment of the door, so his lift neither
    // moves nor answers. The marker of his new room (ZROOM) comes when the maps switch, the announcement (CSFEPOCH) after the door's
    // cinematic: 0.3-0.5 s and 0.3-0.4 s in the game's logs. Messages, pacing and decisions are the product's, as in LiftRide. Offline is
    // the same press on a lift without any network.
    sealed class RoomRide
    {
        internal int Rtt=80,Cells=24;internal bool Up,HostFar;internal double HostPhase,Leaves=0,Marks=350,Announces=700,Returns=double.PositiveInfinity,StepsOff=double.PositiveInfinity,
            Jumps=double.PositiveInfinity,HostPress=double.PositiveInfinity,HostStaysUntil=double.NegativeInfinity,Pause,Until=14000;internal double[] Presses={1500};internal bool InShaft=true;
        // Results. Pop is how far a written tuple moved the platform under a player in its shaft. Calls are the ACTs without a press.
        internal double Start=-1,Pop,Drift,Back,Final,HostFinal,TakenAfter=-1;internal int Acts,Calls,Held,Arrivals,Started;internal bool Own,Open;internal string Outcome="None";

        internal RoomRide Run()
        {
            const long clock=100000;const double frame=1000/60.0;
            string track="10:13:20:"+(20+Cells)+":4";bool rule=Lift.Has("OwnElevator"),reads=Lift.Has("HostMarkedElsewhere");
            var host=Lift.Host();var guest=Lift.Guest();Lift.Set(guest,"RemoteBoot",null);Lift.Set(guest,"RemoteEpoch",0L);Lift.Set(guest,"LastAck",0L);
            var lift=new NativeLift(Cells,Up);var offline=new NativeLift(Cells,Up);var hostLift=new NativeLift(Cells,HostFar?!Up:Up);
            var toGuest=new Queue<(double At,string Line,Action News)>();var toHost=new Queue<(double At,object Message)>();
            var connection=new object();var peers=Lift.Map(host,"Peers");var seat=BareNode(NetRole.Host);
            long sequence=0,request=0;bool here=Leaves>0,announced=false,marked=false,left=false,back=false,hostPressed=false;int presses=0;double marker=double.NaN,farewell=double.NaN,rested=0;
            object Prediction()=>Lift.Field(guest,"Prediction").GetValue(guest);
            bool Elsewhere()=>announced || marked && reads;
            bool Mine()=>rule && (bool)Lift.Call("OwnElevator",guest,track);
            double Flight(double t)=>t+Rtt/2.0;
            void Say(double t,Action news)=>toGuest.Enqueue((Flight(t),null,news));
            void Ask(double t)=>toHost.Enqueue((Flight(t),Lift.Message("ACT",("Track",track),("Request",++request),("Epoch",Lift.Get(guest,"RemoteEpoch")),("ReceivedAt",clock+(long)t))));

            void Capture()=>Lift.Call("RecordHostElevatorState",host,track,++sequence,(10,13,20,20+Cells,4),(12,hostLift.Row,0d,hostLift.InRow,hostLift.Target,hostLift.Dir,hostLift.Dy,0d,2d));
            string Encode(object peer,object m)=>(string)Lift.Call("EncodeElevatorPeerMessage",peer,m,Lift.Nonce);
            void Enter(string floor){peers.Clear();Lift.Call("RefreshElevatorFloor",seat,host,new IntPtr(floor==Lift.Floor?1:2),1,floor);}
            void HostFrame(double t,bool physics)
            {
                long now=clock+(long)t;
                if(!left && t>=Leaves){left=true;here=false;marker=t+Marks;farewell=t+Announces;Enter("side room");}
                if(marker<=t){marker=double.NaN;Say(t,()=>marked=true);}
                if(farewell<=t){farewell=double.NaN;Say(t,()=>announced=true);}
                if(left && !back && t>=Returns-350 && marked)Say(t,()=>marked=false);
                if(!back && t>=Returns){back=here=true;marker=farewell=double.NaN;Enter(Lift.Floor);Capture();Say(t,()=>marked=announced=false);}
                if(here && !hostPressed && t>=HostPress && hostLift.Rests){hostPressed=true;hostLift.Activate();}
                if(here && physics){hostLift.Tick();Capture();}
                while(toHost.Count>0 && toHost.Peek().At<=t)
                {
                    var m=toHost.Dequeue().Message;if(!here)continue;   // another floor key
                    if((string)Lift.Get(m,"Kind")=="SUB")
                    {
                        object[] args={host,m,connection,false,false};var peer=Lift.Method("ElevatorSubscriber").Invoke(null,args);
                        if(peer==null)continue;
                        Lift.Set(peer,"Requests",true);Lift.Set(peer,"LastSeen",now);
                        var ack=Lift.New("ElevatorMessage");Lift.Call("StampElevator",ack,host,"ACK",Lift.Token);toGuest.Enqueue((Flight(t),Encode(peer,ack),null));
                    }
                    else if(peers[2] is {} asked && (bool)Lift.Call("TakeElevatorRequest",host,asked,m,connection,now))
                    {
                        bool started=false;
                        if(hostLift.Rests && Lift.MayStart(true,t<HostStaysUntil,300,lift.Rider,12,4,hostLift.Foot,20,20+Cells)){hostLift.Activate();started=!hostLift.Rests;}
                        if(Lift.Call("AnswerElevatorRequest",host,asked,m,started) is {} nack)toGuest.Enqueue((Flight(t),Encode(asked,nack),null));
                    }
                }
                if(!here || peers[2] is not {} reader || !(bool)Lift.Call("TakeElevatorSend",host,now) || Lift.Map(host,"Latest")[track] is not {} state)return;
                var motion=Activator.CreateInstance(Lift.Fixes.GetNestedType("ElevatorMotion",BindingFlags.NonPublic),state);
                if(!(bool)Lift.Call("ElevatorStateDue",reader,state,motion,now))return;
                Lift.Set(state,"Token",Lift.Token);Lift.Call("StampElevatorRequest",host,reader,state);toGuest.Enqueue((Flight(t),Encode(reader,state),null));
                var sent=Lift.Map(reader,"SentStates");sent[track]=Activator.CreateInstance(sent.GetType().GetGenericArguments()[1],motion,now);
                Lift.Call("CompleteElevatorRequest",host,state);Lift.Set(state,"Request",0L);
            }
            void GuestFrame(double t,bool physics)
            {
                long now=clock+(long)t;
                if(physics){int arrivals=lift.Arrivals;Physics(t);if(lift.Arrivals!=arrivals)rested=t;}
                if(InShaft && t>=StepsOff)InShaft=lift.Aboard=offline.Aboard=false;
                if(InShaft && t>=Jumps)
                {
                    bool air=t<Jumps+500;if(lift.Aboard==air)lift.Aboard=!air;   // in the air above the platform, then on it again
                    if(!air && lift.Rider!=lift.Foot && Math.Abs(lift.Rider-lift.Foot)>2)lift.Rider=lift.Foot;
                }
                if(presses<Presses.Length && t>=Presses[presses] && lift.Rests && t>=rested+Pause)
                {
                    presses++;double was=lift.Target;
                    if(Elsewhere() && rule)Lift.Call("ObserveElevatorHost",guest,true);
                    if(Mine())lift.Activate();
                    else if((long)Lift.Get(guest,"RemoteEpoch")>0)
                    {
                        Acts++;Ask(t);
                        if(now-(long)Lift.Get(guest,"LastAck")<=3000 && Lift.Map(guest,"Truth")[track] is {} truth && (bool)Lift.Call("FreshElevatorMessage",truth,now) && (bool)Lift.Call("RestsLikeHost",truth,lift.Row,lift.InRow,lift.Target))
                        {Lift.Set(guest,"Prediction",Lift.Predict(request,track,now,Rtt));lift.Activate();}
                    }
                    if(lift.Target!=was){Started++;offline.Activate();if(Start<0)Start=t;}
                }
                while(toGuest.Count>0 && toGuest.Peek().At<=t)
                {
                    var (at,line,news)=toGuest.Dequeue();if(news!=null){news();continue;}
                    var m=Lift.Fixes.GetNestedType("ElevatorMessage",BindingFlags.NonPublic).GetMethod("FromLine",S).Invoke(null,new object[]{line});
                    Lift.Set(m,"ReceivedAt",clock+(long)at);Lift.Set(m,"Sender",1);
                    if((string)Lift.Get(m,"Kind")=="NACK")Lift.Call("AcceptElevatorNack",guest,m,now);else Lift.Call("AcceptElevatorClientMessage",guest,m);
                }
                if(rule && (bool)Lift.CallOr("ElevatorHostInDoubt",true,guest,now))Lift.Call("ObserveElevatorHost",guest,Elsewhere());
                Lift.Call("ExpireElevatorPrediction",guest,now);
                if(now-(long)Lift.Get(guest,"LastSubscribe")>=1000){Lift.Set(guest,"LastSubscribe",now);toHost.Enqueue((Flight(t),Lift.Message("SUB",("Sender",2),("ReceivedAt",now))));}
                if(back && TakenAfter<0 && t>=Returns && !Mine())TakenAfter=t-Returns;
            }
            void Physics(double t)
            {
                long now=clock+(long)t;var latest=Lift.Map(guest,"Latest");var state=latest[track];latest.Remove(track);bool exact=false;object steer=null;double before=lift.Foot;
                if(state!=null && !(bool)Lift.Call("FreshElevatorMessage",state,now))state=null;
                var motion=Lift.MotionOf(lift.Foot,lift.Target,lift.Dy,lift.Dir,NativeLift.Push);
                if(state!=null && Mine() && !(bool)Lift.Call("TakeOverElevator",guest,state,InShaft,motion))
                {
                    if((bool)Lift.CallOr("ElevatorCallDue",false,guest,state,lift.Aboard,motion,now)){Lift.Set(guest,"LastCall",now);Calls++;Ask(t);}
                    state=null;Held++;
                }
                if(Prediction() is {} open)
                {
                    object[] guided={guest,lift.Aboard,now,motion,state};
                    var verdict=Lift.Method("StepElevatorPrediction").Invoke(null,guided).ToString();state=guided[4];exact=verdict=="Restore";
                    if(verdict=="Native"){lift.Target=Lift.Number(guided[3],"Target");lift.Dy=Lift.Number(guided[3],"Dy");lift.Dir=(int)Lift.Get(guided[3],"Dir");}
                    steer=Lift.Static("ElevatorSteered").GetValue(null);Lift.Static("ElevatorSteered").SetValue(null,null);
                    if(Lift.Outcome(open)!="None")Outcome=Lift.Outcome(open);
                }
                if(state!=null)
                {
                    double foot=((int)Lift.Get(state,"Cy")+(double)Lift.Get(state,"Yr"))*24,error=foot-lift.Foot;
                    if(exact || !CoopSyncFixesElevatorRide.SkipState(track,track,(int)Lift.Get(state,"MoveDir"),lift.Dir,(double)Lift.Get(state,"Ty"),lift.Target,error,lift.Dy))
                    {
                        if(InShaft)Pop=Math.Max(Pop,Math.Abs(error));
                        bool riding=lift.Aboard && Math.Abs(lift.Rider-lift.Foot)<=2;
                        lift.Foot=foot;lift.Target=(double)Lift.Get(state,"Ty");lift.Dir=(int)Lift.Get(state,"MoveDir");lift.Dy=(double)Lift.Get(state,"Dy");if(riding)lift.Rider=foot;
                    }
                }
                int trip=lift.Foot<lift.Target?1:-1;
                lift.Tick();offline.Tick();
                if(steer!=null){object[] args={Lift.MotionOf(lift.Foot,lift.Target,lift.Dy,lift.Dir,NativeLift.Push),NativeLift.Friction};if((bool)Lift.Prediction.GetMethod("Settle",I).Invoke(steer,args))lift.Dy=Lift.Number(args[0],"Dy");}
                if(!InShaft)return;
                Drift=Math.Max(Drift,Math.Abs(lift.Foot-offline.Foot));
                if(lift.Foot!=lift.Target)Back=Math.Min(Back,(lift.Foot-before)*trip);
            }
            double nextGuest=0,nextHost=HostPhase;int guestFrames=0,hostFrames=0;
            Capture();
            while(Math.Min(nextGuest,nextHost)<Until)
            {
                if(nextGuest<=nextHost){GuestFrame(nextGuest,guestFrames++%2==0);nextGuest+=frame;}
                else{HostFrame(nextHost,hostFrames++%2==0);nextHost+=frame;}
            }
            Final=lift.Foot;HostFinal=hostLift.Foot;Arrivals=lift.Arrivals;Own=Mine();Open=Prediction()!=null;
            return this;
        }
    }
    static void OwnLifts()
    {
        static string Px(double value)=>value.ToString("0.0",System.Globalization.CultureInfo.InvariantCulture);
        var deadband=Lift.Static("ElevatorDeadbandEnabled");var had=deadband.GetValue(null);deadband.SetValue(null,true);
        RoomRide[] Sweep(int rtt,Action<RoomRide> setup)
        {
            var rides=new List<RoomRide>();
            foreach(int cells in new[]{6,24})foreach(bool up in new[]{false,true})foreach(var phase in new double[]{0,9,17,26})
            {var ride=new RoomRide{Rtt=rtt,Cells=cells,Up=up,HostPhase=phase};setup(ride);rides.Add(ride.Run());}
            return rides.ToArray();
        }
        static string Numbers(RoomRide[] rides)=>": "+rides.Count(r=>r.Started>0)+" of "+rides.Length+" started, off the offline ride by "+Px(rides.Max(r=>r.Drift))+" px, pop "+Px(rides.Max(r=>r.Pop))+" px, step back "+Px(Math.Abs(rides.Min(r=>r.Back)))+" px";
        // The whole ride is the offline one: same tick for the start, same height on every tick, and no written position.
        static bool Offline(RoomRide r)=>r.Start>=1500 && r.Start<1534 && r.Drift==0 && r.Pop==0 && r.Back>=0 && r.Acts==0;
        // One lift again: it follows the host, and both copies stand on one floor.
        static bool Shared(RoomRide r)=>!r.Own && !r.Open && r.Final==r.HostFinal;
        foreach(int rtt in new[]{30,80,200})
        {
            Case("apart rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>r.Presses=new double[]{1500,6000});
                Check(rides.All(r=>Offline(r) && r.Arrivals==2 && r.Own && !r.Open),"LIFTA with the host in another room both rides are the offline ones, rtt="+rtt+Numbers(rides));
            });
            Case("host returns rtt="+rtt,()=>
            {
                // He comes back during the ride. His lift still stands where the guest's ride began, or already at its end.
                foreach(bool far in new[]{false,true})
                {
                    var rides=new[]{100,400,800,1300,2500}.SelectMany(after=>Sweep(rtt,r=>{r.HostFar=far;r.Returns=1500+after;})).ToArray();
                    Check(rides.All(r=>Offline(r) && r.Arrivals==1 && Shared(r) && r.Calls==(far?0:1)),
                        "LIFTA the host comes back during the ride, his lift at the "+(far?"other end: it is one lift again at the stop":"same end: the ride goes on, then his empty lift comes as well")+", rtt="+rtt+", at most "+Px(rides.Max(r=>r.TakenAfter))+" ms after he came"+Numbers(rides));
                    rides=new[]{100,800,2500}.SelectMany(after=>Sweep(rtt,r=>{r.HostFar=far;r.Returns=1500+after;r.StepsOff=6000;r.HostStaysUntil=99999;})).ToArray();
                    Check(rides.All(r=>r.Pop==0 && r.Drift==0 && Shared(r)),"LIFTA after the guest has left the shaft the lift follows the host again, rtt="+rtt+(far?", other end":"")+Numbers(rides));
                }
                var next=Sweep(rtt,r=>{r.HostFar=true;r.Returns=1900;r.Presses=new double[]{1500,7000};});
                Check(next.All(r=>r.Outcome=="Confirmed" && r.Acts==1 && r.Pop==0 && r.Back>=0 && Shared(r)),"LIFTA the next press is asked and predicted as before, rtt="+rtt+Numbers(next));
                // The host stays on his own copy, so it cannot come. The guest rides to him and presses again soon after the stop.
                next=new double[]{50,100,300,600,900}.SelectMany(pause=>Sweep(rtt,r=>{r.Returns=1900;r.Presses=new double[]{1500,7000,7001};r.Pause=pause;r.HostStaysUntil=99999;})).ToArray();
                Check(next.All(r=>r.Started==3 && r.Acts==1 && r.Outcome=="Confirmed" && r.Pop==0 && Shared(r)),"LIFTA the guest rides to the floor of the host's lift: 50 ms later it is one lift, and a press is asked, rtt="+rtt+": "+next.Count(r=>r.Acts==0)+" of "+next.Length+" left the host behind"+Numbers(next));
                next=Sweep(rtt,r=>{r.Returns=1900;r.HostPress=7000;r.HostStaysUntil=99999;});
                Check(next.All(r=>Offline(r) && Shared(r)),"LIFTA the host rides up to the guest who waits on the lift, rtt="+rtt+Numbers(next));
            });
            Case("host's lift comes rtt="+rtt,()=>
            {
                // The guest waits on the platform. His lift does not move, the host's empty one comes from the other floor.
                var rides=Sweep(rtt,r=>{r.Presses=Array.Empty<double>();r.HostFar=true;r.Returns=3000;});
                Check(rides.All(r=>r.Pop==0 && r.Drift==0 && r.Held>0 && Shared(r) && r.Calls==1 && r.Final==(r.Up?504+24*r.Cells:504)),"LIFTA the guest stands on a lift that the host has left on the other floor: the host's comes to him, rtt="+rtt+", at most "+Px(rides.Max(r=>r.TakenAfter))+" ms after he came"+Numbers(rides));
                rides=new double[]{50,150}.SelectMany(pause=>Sweep(rtt,r=>{r.Returns=1700;r.Presses=new double[]{1500,1501};r.Pause=pause;})).ToArray();
                Check(rides.All(r=>Offline(r) && r.Arrivals==2 && Shared(r) && r.Calls==2),"LIFTA a press while the host's lift is on its way rides natively, and they meet at its end, rtt="+rtt+Numbers(rides));
                rides=Sweep(rtt,r=>{r.Returns=1900;r.HostStaysUntil=99999;});
                Check(rides.All(r=>Offline(r) && r.Own && r.Final!=r.HostFinal && r.Calls>=8 && r.Calls<=12),"LIFTA the lift is not taken from under the host: asked at most once a second ("+rides.Max(r=>r.Calls)+" times), rtt="+rtt+Numbers(rides));
                rides=Sweep(rtt,r=>{r.Returns=1900;r.HostStaysUntil=8000;});
                Check(rides.All(r=>Offline(r) && Shared(r)),"LIFTA it comes when the host has left its shaft, rtt="+rtt+Numbers(rides));
            });
            Case("host leaves rtt="+rtt,()=>
            {
                // A press at any moment around the host's way through the door, and a second one three seconds later.
                var rides=new List<(RoomRide Ride,double Press,double News)>();double wait=Math.Max(300,2*rtt),window=0;
                foreach(var (marks,announces) in new[]{(300,600),(400,750),(500,900)})foreach(bool up in new[]{false,true})
                {
                    int lost=0;
                    for(int at=-rtt/2-60;at<=announces+rtt+60;at+=20)
                    {
                        var ride=new RoomRide{Rtt=rtt,Up=up,HostPhase=at&15,Leaves=1700,Marks=marks,Announces=announces,Presses=new double[]{1700+at,5000},Until=9000}.Run();
                        rides.Add((ride,at,marks+rtt/2.0));if(ride.Outcome=="TimedOut")lost+=20;
                    }
                    window=Math.Max(window,lost);
                }
                var all=rides.Select(r=>r.Ride).ToArray();
                Check(rides.All(r=>r.Ride.Pop<.01 && !r.Ride.Open && r.Ride.Own && r.Ride.Started==2 && r.Ride.Arrivals==(r.Ride.Outcome=="TimedOut"?1:2) &&
                    (r.Ride.Outcome=="TimedOut"?r.Press+wait<=r.News+51:r.Ride.Back>=0 && (r.Ride.Outcome!="None" || r.Ride.Drift==0))),
                    "LIFTA the host goes through a door around the press: no way back once his room marker is here within the wait, rtt="+rtt+". Taken back: "+rides.Count(r=>r.Ride.Outcome=="TimedOut")+" of "+rides.Count+", all pressed within "+Px(window)+" ms"+Numbers(all));
                Check(window<=500+rtt-wait+60,"LIFTA only a press in the first part of the door can be taken back, rtt="+rtt+": "+Px(window)+" ms for the slowest door");
                Check(rides.Where(r=>r.Press>=r.News+34).All(r=>r.Ride.Acts==0 && r.Ride.Drift==0 && r.Ride.Outcome=="None"),"LIFTA from the marker on a press is not asked, rtt="+rtt+": "+rides.Count(r=>r.Press>=r.News+34 && r.Ride.Acts>0)+" asked");
                // He starts the lift and leaves at once, so his copy stops in the shaft. After his return it goes on.
                // After 40 ms he can be gone before his lift has moved. Then no answer came, and the guest is on the first floor again.
                foreach(int after in new[]{40,80,120,400})
                {
                    all=Sweep(rtt,r=>{r.Leaves=1500+rtt/2.0+after;r.Returns=7000;});
                    Check(all.All(r=>r.Pop<.01 && Shared(r) && (r.Outcome=="Confirmed"?r.Back>=0 && r.Arrivals==1:after==40 && r.Outcome=="TimedOut" && r.Arrivals==0)),
                        "LIFTA the host leaves "+after+" ms into the ride and returns to his own unfinished one, rtt="+rtt+": "+all.Count(r=>r.Outcome=="TimedOut")+" taken back"+Numbers(all));
                }
            });
            Case("host's unfinished ride rtt="+rtt,()=>
            {
                // The guest rides on alone, to the other end and back, and starts the first trip again. The host returns at any moment of
                // it, and his unfinished ride goes on from where he left it, a few ticks before or behind the guest's.
                var rides=new[]{120,250,400}.SelectMany(after=>Enumerable.Range(0,25).SelectMany(step=>new[]{false,true}.Select(up=>
                    new RoomRide{Rtt=rtt,Up=up,Leaves=1500+rtt/2.0+after,Returns=9000+step*20,HostPhase=step&15,Presses=new double[]{1500,5000,9000},Until=16000}.Run()))).ToArray();
                Check(rides.All(r=>r.Started==3 && r.Arrivals==3 && r.Pop<.01 && Shared(r)),"LIFTA two rides on the same trip a few ticks apart stay two until the stop, rtt="+rtt+": "+rides.Count(r=>r.Pop>=.01)+" of "+rides.Length+" pulled"+Numbers(rides));
            });
            Case("silence rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>{r.Leaves=1400;r.Marks=r.Announces=double.PositiveInfinity;r.Presses=new double[]{1500,9000};});
                Check(rides.All(r=>r.Outcome=="TimedOut" && r.Started==1 && r.Acts==2 && !r.Own && r.Pop<.01),"LIFTA silence alone is no other room: the first press is taken back, a later one waits, rtt="+rtt+Numbers(rides));
            });
            Case("shaft rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>{r.Presses=Array.Empty<double>();r.HostFar=true;r.InShaft=false;r.Returns=3000;});
                Check(rides.All(r=>r.Final==r.HostFinal && r.TakenAfter>0 && r.TakenAfter<=rtt*1.5+120 && r.Calls==0),"LIFTA an empty lift follows the returned host with his first STATE, at most "+Px(rides.Max(r=>r.TakenAfter))+" ms after he came, rtt="+rtt);
                rides=new[]{1600,1900,2300}.SelectMany(at=>Sweep(rtt,r=>{r.Returns=1700;r.Jumps=at;})).ToArray();
                Check(rides.All(r=>r.Pop==0 && r.Held>0 && Shared(r)),"LIFTA a jump does not take the lift away under the guest, rtt="+rtt+Numbers(rides));
            });
        }
        Case("take over",()=>
        {
            const string track="10:13:20:44:4";
            object State(double foot,double target,double dy,int dir)
            {int row=(int)Math.Ceiling(foot/24)-1;return Lift.State(0,21,("Track",track),("Left",10),("Right",13),("Top",20),("Bottom",44),("Width",4),("Cx",12),("Cy",row),("Yr",foot/24-row),("Ty",target),("MoveDir",dir),("Dy",dy),("Speed",2.0));}
            bool Takes(object state,bool occupied,double foot,double target,double dy,int dir)
            {
                var guest=Lift.Guest();Lift.Call("ObserveElevatorHost",guest,true);
                bool takes=(bool)Lift.Call("TakeOverElevator",guest,state,occupied,Lift.MotionOf(foot,target,dy,dir,.02));
                if(takes==(bool)Lift.Call("OwnElevator",guest,track))throw new InvalidOperationException("the answer and the record differ");
                bool rests=(double)Lift.Get(state,"Ty")==((int)Lift.Get(state,"Cy")+(double)Lift.Get(state,"Yr"))*24;
                if(ReferenceEquals(Lift.Map(guest,"Latest")[track],state)!=(!takes && rests))throw new InvalidOperationException("only a resting STATE that does not fit yet waits");
                return takes;
            }
            Check(Takes(State(504,504,0,0),false,1080,1080,0,1) && Takes(State(504,504,0,0),false,700,1080,.2,1) && Takes(State(600,1080,.2,1),false,504,504,0,1),"LIFTA an empty shaft takes every tuple");
            Check(Takes(State(1080,1080,0,-1),true,1080,1080,0,1) && !Takes(State(504,504,0,0),true,1080,1080,0,1),"LIFTA a rider at rest: only the same floor");
            Check(!Takes(State(1070,1080,.2,1),true,1080,1080,0,1) && !Takes(State(1080,1080,0,1),true,1075,1080,.2,1),"LIFTA one lift there and the other still on its way do not fit");
            Check(!Takes(State(700,1080,.2,1),true,700,1080,.2,1) && !Takes(State(700,1080,.2,1),true,701,1080,.1,1) && !Takes(State(700,504,-.2,-1),true,700,1080,.2,1),"LIFTA two running lifts wait for the stop, also side by side");
            var had=deadband.GetValue(null);deadband.SetValue(null,false);
            try{Check(Takes(State(1080,1080,0,-1),true,1080,1080,0,1) && !Takes(State(1079,1079,0,-1),true,1080,1080,0,1),"LIFTA the deadband does not count here");}finally{deadband.SetValue(null,had);}
            var caller=Lift.Guest();Lift.Set(caller,"LastCall",5000L);
            bool Due(object state,bool riding=true,double foot=1080,double target=1080,double dy=0,long now=6000)=>(bool)Lift.Call("ElevatorCallDue",caller,state,riding,Lift.MotionOf(foot,target,dy,1,.02),now);
            Check(Due(State(504,504,0,0)) && !Due(State(504,504,0,0),now:5999),"LIFTA the guest asks for the host's lift at most once a second");
            Check(!Due(State(504,504,0,0),riding:false) && !Due(State(504,504,0,0),foot:1000,dy:.2) && !Due(State(504,1080,0,1)) && !Due(State(1080,1080,0,1)),"LIFTA only while he stands on his resting lift and the host's rests on the other floor");
            // The host's lift rests at 504, the other end is 744.
            bool May(bool requests,bool occupied,double y,double foot=504,double x=300)=>Lift.MayStart(requests,occupied,x,y,12,4,foot,20,30);
            Check(May(true,false,744) && May(true,false,697) && May(true,false,504,744) && !May(true,false,695) && !May(true,false,744,x:200) && !May(true,false,double.NaN),"LIFTA the host's empty lift comes to a guest at the other end, not to one in between or beside the shaft");
            Check(!May(true,true,744) && !May(false,false,744) && May(true,true,504) && May(true,true,560) && May(false,true,504),"LIFTA it stays while the host is in its shaft. A guest at the lift itself starts it as before");
        });
        Case("own session",()=>
        {
            const string track="2:4:2:8:2";var guest=Lift.Guest();
            bool Mine(string t=track)=>(bool)Lift.Call("OwnElevator",guest,t);void Observe(bool away)=>Lift.Call("ObserveElevatorHost",guest,away);
            bool Doubt(long now=1100)=>(bool)Lift.Call("ElevatorHostInDoubt",guest,now);
            Check(!Doubt() && !Doubt(2500) && Doubt(2501),"LIFTA an answering host is not looked for on every frame");
            Lift.Set(guest,"RemoteEpoch",0L);Check(Doubt(),"LIFTA a host who has not answered yet is looked for");Lift.Set(guest,"RemoteEpoch",9L);
            Lift.Set(guest,"LastSubscribe",5000L);Observe(false);
            Check(!Mine() && (long)Lift.Get(guest,"LastSubscribe")==5000,"LIFTA nothing is the guest's own before the host was announced elsewhere");
            Lift.Set(guest,"Prediction",Lift.Predict(7));Check(Doubt(),"LIFTA an open press looks for the host on every frame, also right after an ACK");
            Lift.Map(guest,"Latest")[track]=Lift.State();Observe(true);
            Check(Mine() && !Mine(null) && Lift.Field(guest,"Prediction").GetValue(guest)==null,"LIFTA the announcement ends the wait for an answer");
            Check(Lift.Map(guest,"Latest").Count==0 && Doubt(),"LIFTA a STATE from before the door takes nothing over, and the pump waits for his return");
            Observe(false);Check(Mine() && (long)Lift.Get(guest,"LastSubscribe")==0,"LIFTA after his return the guest subscribes at once and still owns its lifts");
            Lift.Set(guest,"LastSubscribe",6000L);Observe(false);Check((long)Lift.Get(guest,"LastSubscribe")==6000,"LIFTA one extra SUB per return");
            Lift.Call("TakeOverElevator",guest,Lift.State(),false,Lift.MotionOf(72,72,0,1));Check(!Mine() && Mine("2:4:2:9:2"),"LIFTA the host takes the lifts over one by one");
            Observe(true);Check(Mine(),"LIFTA the next separation starts from the beginning");
            object back=Lift.Predict(7);Lift.Set(back,"Refused",true);object lift=Lift.MotionOf(520,1080,.1,1,.02);Lift.Tick(back,1010,true,ref lift,null,Lift.MotionOf(504,504,0,1));
            Lift.Set(guest,"Prediction",back);Observe(true);Check(Lift.Stage(back)=="Returning" && Lift.Field(guest,"Prediction").GetValue(guest)!=null,"LIFTA a lift that is already on its way back ends there");
            Lift.Call("RefreshElevatorFloor",BareNode(NetRole.Client),guest,new IntPtr(9),1,"next");Check(!Mine() && !(bool)Lift.Get(guest,"HostAway"),"LIFTA another map starts without own lifts");
        });
        Case("landing",()=>
        {
            // The tick before the exact tuple is the one that stands on the floor.
            var p=Lift.Predict(7);Lift.Set(p,"Refused",true);object rest=Lift.MotionOf(504,504,0,1);double foot=520;var landed=new List<bool>();
            for(int i=0;i<5;i++)
            {
                object lift=Lift.MotionOf(foot,i==0?1080:504,.1,i==0?1:0,.02);
                if(Lift.Tick(p,1010,true,ref lift,null,rest)!="Native")throw new InvalidOperationException("way back");
                landed.Add((bool)Lift.Get(p,"Landing"));foot+=(Lift.Number(lift,"Dy")-.02)*24;
            }
            Check(landed.SequenceEqual(new[]{false,false,false,false,true}) && Math.Abs(foot-504)<1e-9,"LIFTA only the last tick of a way back lands");
            object last=Lift.MotionOf(504,504,0,0);Check(Lift.Tick(p,1020,true,ref last,null,rest)=="Restore" && !(bool)Lift.Get(p,"Landing"),"LIFTA the exact tuple follows one tick later");
        });
        Case("own glue",()=>
        {
            var allow=Uses(Lift.Method("AllowElevatorActivation"));int away=allow.IndexOf("CoopSyncFixes.HostElsewhere"),own=allow.IndexOf("CoopSyncFixes.OwnElevator");
            Check(away>allow.IndexOf("CoopSyncFixes.LocalElevatorPlayerDowned") && away<own && own<allow.IndexOf("CoopSyncFixes.QueueElevatorIntent") && own<allow.IndexOf("CoopSyncFixes.SendElevatorAct"),"LIFTA a living player's press looks for the host first, then runs its own lift instead of asking");
            var before=Uses(Lift.Method("BeforeElevatorPhysics"));int take=before.IndexOf("CoopSyncFixes.TakeOverElevator"),call=before.IndexOf("CoopSyncFixes.CallHostElevator");
            Check(before.IndexOf("CoopSyncFixes.ValidElevatorState")<take && before.IndexOf("CoopSyncFixes.OwnElevator")<take && before.IndexOf("CoopSyncFixes.OccupiesElevator") is var shaft && shaft>=0 && shaft<take && take<before.IndexOf("CoopSyncFixes.GuideElevator"),"LIFTA only a valid STATE can take a lift over, before anything else reads it");
            var calls=Uses(Lift.Method("CallHostElevator"));int due=calls.IndexOf("CoopSyncFixes.ElevatorCallDue"),support=calls.IndexOf("NetNode.PeerSupports"),asks=calls.IndexOf("CoopSyncFixes.SendElevatorRequest");
            Check(take<call && call<before.IndexOf("CoopSyncFixes.GuideElevator") && calls.IndexOf("CoopSyncFixes.LocalHeroRides") is var rides && rides>=0 && rides<due && calls.Contains("CoopSyncFixes.ElevatorPredictReady") && due<support && support<calls.IndexOf("F:ElevatorSession.LastCall") && calls.IndexOf("F:ElevatorSession.LastCall")<asks,
                "LIFTA a STATE that does not fit calls the host's lift: rider, clock, +liftreq1, then the ACT");
            int follow=before.IndexOf("CoopSyncFixes.FollowHostElevator");Check(call<follow && follow<before.IndexOf("CoopSyncFixes.GuideElevator") && Uses(Lift.Method("FollowHostElevator")) is var watched && watched.Contains("CoopSyncFixes.ElevatorPredictReady") && watched.Contains("CoopSyncFixes.ShouldFollowElevator") && watched.Contains("CoopSyncFixes.LocalHeroRides"),
                "GAMEFIX D6 a ride of the host's start is watched too, for a rider only and not with the switch off");
            Check(Uses(Lift.Method("SendElevatorRequest")).Contains("CoopSyncFixes.ElevatorSendHost") && Uses(Lift.Method("SendElevatorAct")).Contains("CoopSyncFixes.SendElevatorRequest"),"LIFTA the call is the ACT of a press");
            var pump=Uses(Lift.Method("PumpElevators"));int look=pump.IndexOf("CoopSyncFixes.ObserveElevatorHost"),doubt=pump.IndexOf("CoopSyncFixes.ElevatorHostInDoubt");
            Check(doubt>pump.FindLastIndex(x=>x.EndsWith(".TryDequeue",StringComparison.Ordinal)) && pump.IndexOf("CoopSyncFixes.HostElsewhere") is var where && doubt<where && where<look && look<pump.IndexOf("CoopSyncFixes.TryPumpElevatorRide") && look<pump.IndexOf("CoopSyncFixes.ExpireElevatorPrediction"),"LIFTA the pump looks for the host after his messages and before a wait can end");
            var verdict=Uses(Lift.Method("HostElsewhere"));Check(verdict.IndexOf("CoopSyncFixes.HostInOtherRoom") is var told0 && told0>=0 && verdict.Contains("F:WorldJoin.LocalPointer") && told0<verdict.IndexOf("CoopSyncFixes.HostMarkedElsewhere"),"LIFTA the announced level, seed and generation decide for the map this player is in, and before that the room marker");
            Check(Uses(Lift.Method("RemoteCanActivateElevator")).Contains("CoopSyncFixes.OccupiesElevator"),"LIFTA the host's own place decides whether his lift may leave");
            Check(Uses(Lift.Method("PumpElevatorRide")).Contains("CoopSyncFixes.OwnElevator") && Uses(Lift.Method("PresentElevatorRiders")).Contains("CoopSyncFixes.OwnElevator"),"LIFTA nobody is drawn on the other player's copy of an own lift");
            var guide=Uses(Lift.Method("GuideElevator"));Check(guide.IndexOf("CoopSyncFixes.ElevatorStartTakenBack") is var told && told>guide.IndexOf("CoopSyncFixes.StepElevatorPrediction") && told<guide.IndexOf("F:InteractionSync.LocalLiftCancelled"),"LIFTA the pad hears of a landing before the native tick");
        });
        deadband.SetValue(null,had);
    }
    static void StartRequests()
    {
        static string Px(double value)=>value.ToString("0.0",System.Globalization.CultureInfo.InvariantCulture);
        var deadband=Lift.Static("ElevatorDeadbandEnabled");var had=deadband.GetValue(null);deadband.SetValue(null,true);   // the product reads it
        double[] phases={0,9,17,26};
        // The worst of both directions, a short and a long shaft and four host phases, two of them with a press between physics ticks.
        LiftRide[] Sweep(int rtt,Action<LiftRide> setup)
        {
            var rides=new List<LiftRide>();
            foreach(int cells in new[]{6,24})foreach(bool up in new[]{false,true})foreach(var phase in phases)
            {var ride=new LiftRide{Rtt=rtt,Cells=cells,Up=up,HostPhase=phase,PressAt=phase%2==0?1500:1516,Measured=rtt};setup(ride);rides.Add(ride.Run());}
            return rides.ToArray();
        }
        Case("wait",()=>
        {
            long Wait(double? rtt)=>(long)Lift.Get(Lift.Predict(1,rtt:rtt),"Deadline")-1000;
            Check(Wait(null)==400 && Wait(double.NaN)==400 && Wait(0)==400 && Wait(-3)==400 && Wait(30)==300 && Wait(150)==300 && Wait(150.5)==301 && Wait(480)==960,
                "B59 waits max(300 ms, 2 x RTT p95), 400 ms without a fresh sample");
            var guest=Lift.Guest();var open=Lift.Predict(7,rtt:30);Lift.Set(guest,"Prediction",open);
            bool Expired(long now){Lift.Call("ExpireElevatorPrediction",guest,now);return (bool)Lift.Get(open,"Expired");}
            bool Kept()=>Lift.Field(guest,"Prediction").GetValue(guest)!=null;
            Check(!Expired(1299) && Expired(1300) && Kept(),"B59 the pump ends the wait at the deadline, not before");
            Expired(4300);bool still=Kept();Expired(4301);Check(still && !Kept(),"B59 a prediction whose lift does not tick any more is dropped");
        });
        foreach(int rtt in new[]{30,80,200})
        {
            // The B08 lift is the control: same host, same link, no +liftreq1. It must not change, and it shows what a press costs.
            Case("control rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>r.Predict=false);
                var numbers=": start "+Px(rides.Min(r=>r.Start))+".."+Px(rides.Max(r=>r.Start))+" ms, pop "+Px(rides.Max(r=>r.Pop))+" px";
                Check(rides.All(r=>r.Start>=rtt && r.Final==r.HostFinal && r.Requests.All(q=>q[0]=='0')),"B59 control: without +liftreq1 the lift waits a round trip and no STATE carries a request, rtt="+rtt+numbers);
            });
            foreach(int lose in new[]{-1,0})Case("confirm rtt="+rtt+" lose="+lose,()=>
            {
                var rides=Sweep(rtt,r=>r.Lose=lose);string at="rtt="+rtt+(lose<0?"":", first moving STATE lost");
                var numbers=": start "+Px(rides.Max(r=>r.Start))+" ms, echo "+Px(rides.Min(r=>r.Decided))+".."+Px(rides.Max(r=>r.Decided))+" ms, lead "+Px(rides.Max(r=>r.Correction))+
                    " px, pop "+Px(rides.Max(r=>r.Pop))+" px, worst step back "+Px(Math.Abs(rides.Min(r=>r.Back)))+" px, blend "+Px(rides.Min(r=>r.Ease))+".."+Px(rides.Max(r=>r.Ease))+" ms, largest change between ticks "+Px(rides.Max(r=>r.Jolt))+" px, slowest tick "+Px(100*rides.Min(r=>r.Slowest))+" % of its pace";
                Check(rides.All(r=>r.Start>=0 && r.Start<=34),"B59 the pressed lift moves within one physics tick, "+at);
                Check(rides.All(r=>r.Outcome=="Confirmed" && r.Correction<48 && r.Pop==0 && r.HardSnaps==0 && r.Back>=0 && r.Slowest>=.499),
                    "B59 confirm blends: no written position, no step back, at least half pace, "+at+numbers);
                Check(rides.All(r=>r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==1),"B59 the rider stays on the platform and arrives once with the host, "+at);
            });
            Case("nack rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>r.Answer="refuse").Concat(Sweep(rtt,r=>{r.Answer="refuse";r.Lose=0;})).ToArray();   // also with the next STATE lost
                var numbers=": after "+Px(rides.Max(r=>r.Decided))+" ms, lead "+Px(rides.Max(r=>r.Correction))+" px, pop "+Px(rides.Max(r=>r.Pop))+" px, worst return step "+Px(rides.Max(r=>r.Return))+" px, largest change between ticks "+Px(rides.Max(r=>r.Jolt))+" px";
                Check(rides.All(r=>r.Outcome=="Refused" && r.Pop<.01 && r.Back>-.01 && r.Return<=r.Correction/5+.01 && r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==0),
                    "B59 NACK glides back to the host's exact rest tuple without a pop or an arrival, rtt="+rtt+numbers);
                Check(rides.All(r=>r.Unheard==0),"LIFTA the pad hears of a refused start before the tick that lands on the floor it left, rtt="+rtt+": "+rides.Count(r=>r.Unheard>0)+" of "+rides.Length+" landed unheard");
            });
            Case("timeout rtt="+rtt,()=>
            {
                var rides=Sweep(rtt,r=>r.Answer="silence").Concat(Sweep(rtt,r=>{r.Answer="silence";r.Lose=0;})).ToArray();
                var numbers=": after "+Px(rides.Max(r=>r.Decided))+" ms, lead "+Px(rides.Max(r=>r.Correction))+" px, pop "+Px(rides.Max(r=>r.Pop))+" px, worst return step "+Px(rides.Max(r=>r.Return))+" px, largest change between ticks "+Px(rides.Max(r=>r.Jolt))+" px";
                Check(rides.All(r=>r.Outcome=="TimedOut" && r.Decided>=Math.Max(300,2*rtt)-1 && r.Decided<=Math.Max(300,2*rtt)+51 && r.Pop<.01 && r.Back>-.01 && r.Return<=r.Correction/5+.01 && r.Gap==0 && r.Final==r.HostFinal),
                    "B59 silence takes the start back on time and without a pop, rtt="+rtt+numbers);
                Check(rides.All(r=>r.Unheard==0),"LIFTA the pad hears of a timeout before the tick that lands on the floor it left, rtt="+rtt+": "+rides.Count(r=>r.Unheard>0)+" of "+rides.Length+" landed unheard");
            });
        }
        Case("ride messages",()=>
        {
            var ride=new LiftRide{Cells=6}.Run();
            Check(ride.Requests.Count>3 && ride.Requests.All(q=>q[0]=='1') && ride.Requests.Count(q=>q=="1s")==1 && ride.Requests.Last()=="1s",
                "B59 the request is in every STATE from the first moving one through the first stop, and in none after it");
        });
        Case("host was first",()=>
        {
            // Both press. The host's own trip is the same one, so the NACK must not pull the rider back.
            var rides=Sweep(80,r=>r.HostPresses=0);
            Check(rides.All(r=>r.Outcome=="Refused" && r.Pop==0 && r.Back>=0 && r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==1),
                "B59 a NACK for a lift that already makes this trip joins it");
            // The host presses in the last tick before the ACT. Its NACK then overtakes the first moving STATE.
            rides=Sweep(80,r=>r.HostPresses=40-r.HostPhase%16);
            Check(rides.All(r=>(r.Outcome is "Refused" or "Confirmed") && r.Pop<5 && r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==1),"B59 a press in the same tick as the host's costs a few pixels: pop "+Px(rides.Max(r=>r.Pop))+" px");
        });
        Case("jump",()=>
        {
            var ride=new LiftRide{Rtt=200,LeaveAfter=60}.Run();
            Check(ride.Outcome=="Cancelled" && ride.Pop==0 && ride.Decided<110 && ride.Final==ride.HostFinal && ride.HostFinal!=504,"B59 a rider who leaves cancels the wait and is not moved, the lift follows the host");
        });
        Case("late echo",()=>
        {
            // The answer comes up to 300 ms after the deadline: during the way back, or once the lift rests again. Then it costs what a
            // B08 start costs, the first few pixels of the host's lead.
            foreach(int rtt in new[]{30,80,200})
            {
                var rides=new List<LiftRide>();double old=0;
                for(int after=Math.Max(300,2*rtt)-rtt/2-66;after<=Math.Max(300,2*rtt)+300;after+=11)foreach(bool up in new[]{false,true})
                {
                    LiftRide Late(bool predict)=>new LiftRide{Rtt=rtt,Up=up,Measured=rtt,PressAt=after%2==0?1500:1516,HostPhase=after%17,AnswerAfter=1500+after,Predict=predict}.Run();
                    rides.Add(Late(true));old=Math.Max(old,Late(false).Pop);
                }
                Check(rides.Count(r=>r.Outcome=="TimedOut")>20 && rides.All(r=>r.Pop<=old+.01 && r.BackSnaps==0 && r.Back>-.01 && r.Gap==0 && r.Final==r.HostFinal && r.HostFinal!=(r.Up?1080:504) && r.Arrivals==1),
                    "B59 a late echo turns the lift round without a pop, rtt="+rtt+": pop "+Px(rides.Max(r=>r.Pop))+" px (B08 "+Px(old)+" px), "+rides.Sum(r=>r.BackSnaps)+" backward snaps, worst return step "+Px(rides.Max(r=>r.Return))+" px, largest change between ticks "+Px(rides.Max(r=>r.Jolt))+" px");
            }
        });
        Case("guest stall",()=>
        {
            // The answer lies in the queue when the guest's game goes on, and the native update of that frame comes before the pump.
            foreach(int rtt in new[]{30,80,200})
            {
                // A stall of the guest leaves its lift behind the host's, more so without a start of its own.
                var rides=new List<LiftRide>();double old=0;
                foreach(int stall in new[]{250,350,450,600})foreach(int ticks in new[]{1,2,4})
                {
                    void Stall(LiftRide r){r.StallFrom=50;r.StallFor=stall;r.CatchUp=ticks;}
                    rides.AddRange(Sweep(rtt,Stall));old=Math.Max(old,Sweep(rtt,r=>{Stall(r);r.Predict=false;}).Max(r=>r.Pop));
                }
                Check(rides.All(r=>r.Outcome=="Confirmed" && r.Pop<=old && r.BackSnaps==0 && r.Back>-.01 && r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==1),
                    "B59 a stall of the guest is no timeout: the host answered in time, rtt="+rtt+": "+rides.Count(r=>r.Outcome=="TimedOut")+" of "+rides.Count+" timed out, pop "+Px(rides.Max(r=>r.Pop))+" px (B08 "+Px(old)+" px), "+rides.Sum(r=>r.BackSnaps)+" backward snaps");
            }
        });
        // GAMEFIX D6. The two rides of the in-game check: the host's next STATE is two ticks old, or more after a hitch of his game.
        foreach(int rtt in new[]{30,80,200})foreach(bool own in new[]{true,false})
            Case("rest of the ride rtt="+rtt+" own="+own,()=>
            {
                var rides=new List<LiftRide>();
                foreach(int at in new[]{250,500,900,1400})foreach(var (gap,ticks) in new[]{(0,0),(70,0),(70,2),(110,0),(110,3),(170,1)})foreach(int jitter in new[]{0,35,70})
                    rides.AddRange(Sweep(rtt,r=>{r.HitchAt=at;r.HitchFor=gap;r.HitchTicks=ticks;r.Jitter=jitter;r.GuestPresses=own;if(!own){r.HostPresses=0;r.Outcome="Host";}}));
                double worst=Math.Abs(rides.Min(r=>r.Back));
                Check(rides.All(r=>r.BackSnaps==0 && r.Back>-.01),"GAMEFIX D6 a rider never steps back, "+(own?"on his own start":"on the host's start")+", rtt="+rtt+": "+rides.Count(r=>r.BackSnaps>0)+" of "+rides.Count+" rides did, worst "+Px(worst)+" px");
                Check(rides.All(r=>r.Gap==0 && r.Final==r.HostFinal && r.Arrivals==1 && r.Slowest>=.499),"GAMEFIX D6 he stays on the platform, at half pace or more, and arrives with the host, rtt="+rtt+", own="+own+": slowest "+Px(100*rides.Min(r=>r.Slowest))+" %, off the platform "+rides.Count(r=>r.Gap!=0)+", other floor "+rides.Count(r=>r.Final!=r.HostFinal)+", arrivals not one "+rides.Count(r=>r.Arrivals!=1));
            });
        Case("tick",()=>
        {
            object Moving(double foot,int dir=1,double target=1080)=>Lift.MotionOf(foot,target,dir*.05,dir,.02);
            object rest=Lift.MotionOf(504,504,0,1);
            (string Verdict,object Lift,object Prediction) Next(string mark,object state,object truth,double foot=510)
            {
                var p=Lift.Predict(7);object lift=Moving(504.5);
                if(Lift.Tick(p,1010,true,ref lift,null,rest)!="Native" || Lift.Stage(p)!="Waiting" || Lift.Number(lift,"Dy")!=.05)throw new InvalidOperationException("the wait touched the lift");
                if(mark!=null)Lift.Set(p,mark,true);
                lift=Moving(foot);return (Lift.Tick(p,1020,true,ref lift,state,truth),lift,p);
            }
            var held=Next(null,rest,rest);
            Check(held.Verdict=="Native" && Lift.Stage(held.Prediction)=="Waiting" && Lift.Number(held.Lift,"Dy")==.05,"B59 a keepalive while waiting moves nothing");
            var turned=Next("Echoed",Moving(520,-1,504),rest);
            Check(turned.Verdict=="Ordinary" && Lift.Stage(turned.Prediction)=="Over","B59 an echo in the other direction is corrected at once");
            Check(Next("Echoed",Moving(504.6),rest,553).Verdict=="Ordinary","B59 an echo 48 px or more away is corrected at once");
            Check(Next("Echoed",Lift.MotionOf(1080,1080,0,1),rest).Verdict=="Ordinary","B59 an echo that arrives with the stop is corrected at once");
            var near=Next("Echoed",Moving(504.6),rest,552);
            Check(near.Verdict=="Native" && Lift.Stage(near.Prediction)=="Blending" && (bool)Lift.Get(near.Prediction,"Steered") && Lift.Number(near.Lift,"Dy")<.05 && Lift.Number(near.Lift,"Dy")>0,"B59 an echo within 48 px blends");
            object late=Moving(560);
            Check(Lift.Tick(near.Prediction,2600,true,ref late,null,rest)=="Ordinary","B59 a blend ends when the host falls silent");
            var behind=Next("Echoed",Moving(540),rest);
            Check(behind.Verdict=="Native" && Lift.Number(behind.Lift,"Dy")>.05,"B59 a lift behind the host catches up forwards");
            Check(Next("Refused",null,Moving(520,-1,480)).Verdict=="Restore","B59 a NACK during another trip restores that trip at once");
            var back=Next("Refused",null,rest,594);
            Check(back.Verdict=="Native" && Lift.Stage(back.Prediction)=="Returning" && Lift.Number(back.Lift,"Target")==504 && (int)Lift.Get(back.Lift,"Dir")==0 && Math.Abs((Lift.Number(back.Lift,"Dy")-.02)*24+18)<1e-9,
                "B59 the way back takes five ticks, without a direction for the game's arrival");
            object Returned(double foot){var m=Moving(foot);Lift.Set(m,"Target",504.0);Lift.Set(m,"Dir",0);return m;}
            late=Returned(576);
            Check(Lift.Tick(back.Prediction,1050,true,ref late,Moving(505),Moving(505))=="Ordinary","B59 a host that moves after all ends a way back that is 48 px or more away");
            back=Next("Refused",null,rest,530);late=Returned(525);
            Check(Lift.Tick(back.Prediction,1050,true,ref late,Moving(505),Moving(505))=="Native" && Lift.Stage(back.Prediction)=="Blending" && Lift.Number(late,"Target")==1080 && (int)Lift.Get(late,"Dir")==1 && Lift.Number(late,"Dy")>0,
                "B59 a host that makes this very trip after all turns the way back round");
            back=Next("Refused",null,rest,530);late=Returned(525);
            Check(Lift.Tick(back.Prediction,1050,true,ref late,Moving(520,-1,480),Moving(520,-1,480))=="Ordinary","B59 another trip of the host ends the way back");
            var waits=Lift.Predict(7);object own=Moving(504.5);string Late(object state){own=Moving(505);return Lift.Tick(waits,5000,true,ref own,state,rest);}
            Check(Late(null)=="Native" && Lift.Stage(waits)=="Waiting","B59 the clock of a physics tick ends no wait");
            Lift.Set(waits,"Expired",true);Lift.Set(waits,"Echoed",true);
            Check(Late(Moving(504.6))=="Native" && Lift.Outcome(waits)=="Confirmed","B59 an echo among the messages at the deadline still counts");
            var dead=Lift.Predict(7);object still=Lift.MotionOf(504,504,0,1,.02);
            Check(Lift.Tick(dead,1010,true,ref still,null,rest)=="Ordinary" && Lift.Outcome(dead)=="None","B59 no wait when the native start never ran");
        });
        Case("step",()=>
        {
            // What the physics hook gets back for each verdict. The lift left 504 for 1080.
            const string track="10:13:20:44:4";
            object Tuple(double foot,double target,double dy,int dir=1)
            {
                int row=(int)Math.Ceiling(foot/24)-1;
                return Lift.State(0,21,("Track",track),("Left",10),("Right",13),("Top",20),("Bottom",44),("Width",4),("Cx",12),("Cy",row),("Yr",foot/24-row),("Ty",target),("MoveDir",dir),("Dy",dy),("Speed",2.0));
            }
            (string Verdict,object State,bool Open) Step(string mark,object state,object truth,double foot)
            {
                var guest=Lift.Guest();var open=Lift.Predict(7,track);Lift.Set(guest,"Prediction",open);Lift.Map(guest,"Truth")[track]=truth;Lift.Set(open,mark,true);
                object[] args={guest,true,1020L,Lift.MotionOf(foot,1080,.05,1,.02),state};var verdict=Lift.Method("StepElevatorPrediction").Invoke(null,args).ToString();
                Lift.Static("ElevatorSteered").SetValue(null,null);return (verdict,args[4],Lift.Field(guest,"Prediction").GetValue(guest)!=null);
            }
            object moving=Tuple(505,1080,.1),other=Tuple(700,504,-.1,-1);
            var far=Step("Echoed",moving,moving,553);Check(far.Verdict=="Ordinary" && ReferenceEquals(far.State,moving) && !far.Open,"B59 a STATE that ends the prediction is left for the ordinary rules");
            var near=Step("Echoed",moving,moving,510);Check(near.Verdict=="Native" && near.State==null && near.Open,"B59 a STATE that the blend has used is not applied as well");
            var back=Step("Refused",null,other,510);Check(back.Verdict=="Restore" && ReferenceEquals(back.State,other) && !back.Open,"B59 a restore hands back the newest host tuple");
        });
        Case("counters",()=>
        {
            var log=Lift.Fixes.GetNestedType("CsfLiftLog",BindingFlags.NonPublic);
            long[] Read()=>new[]{"Refused","TimedOut","Cancelled"}.Select(n=>(long)Lift.Get(log.GetField(n,S).GetValue(null),"_value")).ToArray();
            string Counts(Action<LiftRide> setup){var before=Read();var ride=new LiftRide{Rtt=200};setup(ride);ride.Run();return string.Join("/",Read().Zip(before,(a,b)=>a-b));}
            Check(Counts(r=>{})=="0/0/0" && Counts(r=>r.Answer="refuse")=="1/0/0" && Counts(r=>r.Answer="silence")=="0/1/0" && Counts(r=>r.LeaveAfter=60)=="0/0/1","B59 a NACK, a timeout and a rider who leaves are each counted once");
            bool Snap(double error,int lift,int state)=>CoopSyncFixesElevatorRide.BackSnap(error,lift,state);
            Check(Snap(-3,1,1) && Snap(3,-1,-1) && !Snap(-2,1,1) && !Snap(3,1,1),"B59 a backward snap is more than 2 px against the running trip");
            Check(Snap(-16,0,1) && Snap(16,0,-1) && !Snap(16,0,1),"B59 a lift on its way back has no direction, a jump there still counts as a backward snap");
        });
        Case("allocations",()=>
        {
            // The per-tick and per-STATE methods hold only structs. A press may allocate, a frame may not.
            bool Allocates(MethodBase m)
            {
                var il=m.GetMethodBody().GetILAsByteArray();
                for(int i=0;i<il.Length;)
                {
                    short v=il[i]==0xFE?(short)(0xFE00|il[i+1]):il[i];i+=il[i]==0xFE?2:1;var op=Ops[v];
                    if(op==OpCodes.Box || op==OpCodes.Newarr || op==OpCodes.Newobj && !m.Module.ResolveMethod(BitConverter.ToInt32(il,i)).DeclaringType.IsValueType)return true;
                    i+=op.OperandType switch{OperandType.InlineNone=>0,OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar=>1,
                        OperandType.InlineVar=>2,OperandType.InlineI8 or OperandType.InlineR=>8,OperandType.InlineSwitch=>4+4*BitConverter.ToInt32(il,i),_=>4};
                }
                return false;
            }
            var each=Lift.Prediction.GetMethods(I|BindingFlags.DeclaredOnly).Concat(new[]{"GuideElevator","SettleElevator","LocalHeroRides","ReadLiftMotion","HostLiftMotion",
                "BeforeElevatorPhysics","AfterElevatorPhysics","AdvanceElevatorStart","StampElevatorRequest","CompleteElevatorRequest","ObserveElevatorEcho","HostUrgentStates",
                "StepElevatorPrediction","ExpireElevatorPrediction","UniqueSimpleElevator","UniqueElevatorTrack","HostElsewhere","OwnElevator","ObserveElevatorHost",
                "TakeOverElevator","OccupiesElevator","ElevatorStartTakenBack","HostMarkedElsewhere","ElevatorHostInDoubt","ElevatorCallDue","CallHostElevator"}.Select(Lift.Method));
            var bad=each.Where(Allocates).Select(m=>m.Name).ToArray();
            Check(bad.Length==0,"B59 no allocation per tick or per STATE"+(bad.Length==0?"":": "+string.Join(",",bad)));
        });
        Case("host",RequestHost);
        Case("guest",RequestGuest);
        Case("glue",RequestGlue);
        Case("switch and trip",RequestSwitch);
        Case("wire",RequestWire);
        deadband.SetValue(null,had);
    }
    static NetNode BareNode(NetRole role)
    {var node=(NetNode)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NetNode));Lift.Set(node,"_role",role);return node;}

    static void RequestHost()
    {
        const string track="10:13:20:30:4";var host=Lift.Host();var one=Lift.Peer();var two=Lift.Peer();var old=Lift.Peer(false);
        long sequence=0;object state=null;
        void Capture(double speed,double foot=504,double target=744)
        {
            int row=(int)Math.Ceiling(foot/24)-1;
            state=Lift.Call("RecordHostElevatorState",host,track,++sequence,(10,13,20,30,4),(12,row,0d,foot/24-row,target,1,speed,0d,2d));
        }
        long Stamp(object peer){Lift.Call("StampElevatorRequest",host,peer,state);return (long)Lift.Get(state,"Request");}
        string Line(object peer){Stamp(peer);return (string)Lift.Call("EncodeElevatorPeerMessage",peer,state,Lift.Nonce);}
        object Act(long request)=>Lift.Message("ACT",("Track",track),("Request",request));
        bool Take(object act,object peer,object connection=null,long now=1200)=>(bool)Lift.Call("TakeElevatorRequest",host,peer,act,connection??Lift.Get(peer,"Connection"),now);
        Capture(0,504,504);Lift.Set(host,"UrgentSend",false);
        Check(Take(Act(5),one) && !Take(Act(5),one) && !Take(Act(4),one) && Take(Act(5),two),"B59 the host consumes a request once per subscription");
        foreach(var bad in new (string Name,object Value)[]{("Token","other"),("BuildSerial",2L),("Boot","other"),("Epoch",8L)})
        {var act=Act(9);Lift.Set(act,bad.Name,bad.Value);Check(!Take(act,one),"B59 ACT with a foreign "+bad.Name+" is dropped");}
        Check(!Take(Act(9),one,new object()) && !Take(Act(9),one,null,4001) && Take(Act(9),one,null,4000),"B59 ACT needs its own connection and a live subscription");
        Check(Lift.Call("AnswerElevatorRequest",host,one,Act(5),true)==null && Stamp(one)==0 && !(bool)Lift.Get(host,"UrgentSend"),"B59 an accepted request sends nothing before physics moved the lift");
        Capture(0,504,744);
        Check((bool)Lift.Get(host,"UrgentSend") && Stamp(one)==5,"B59 the first moving tuple after physics is urgent and carries the request");
        Check(Line(one)!=Line(two) && Stamp(two)==0 && Stamp(old)==0 && Stamp(one)==5 && Stamp(two)==0,"B59 the stamp in the shared tuple is only for the player who pressed");
        foreach(var (peer,request) in new[]{(one,5),(two,0),(old,0)})
        {
            var json=JsonConvert.DeserializeObject<Alpha1Message>(Encoding.UTF8.GetString(Convert.FromBase64String(Line(peer).Substring(7).TrimEnd('\n'))));
            Check(json.Request==request && json.Kind=="STATE" && json.Sequence==2,"B59 wire copy with request "+request);
        }
        Capture(.3,600);Capture(.3,700);Check(Stamp(one)==5 && Stamp(two)==0,"B59 the request stays for the ride");
        Capture(0,744,744);Check(Stamp(one)==5,"B59 the first stop still carries the request");
        Lift.Call("CompleteElevatorRequest",host,state);Capture(0,744,744);Check(Stamp(one)==0,"B59 the keepalive after the stop does not");
        Lift.Call("AnswerElevatorRequest",host,two,Act(5),true);Capture(0,744,504);Capture(0,504,504);Capture(0,504,744);
        Check(Stamp(two)==0 && Stamp(one)==0,"B59 the next ride is nobody's when the stop was never sent");
        Lift.Call("AnswerElevatorRequest",host,one,Act(10),true);Capture(.2,600);var again=Lift.Peer();
        Check(Stamp(one)==10 && Stamp(again)==0,"B59 a new subscription on the same seat does not inherit the request");
        var nack=Lift.Call("AnswerElevatorRequest",host,two,Act(6),false);
        Check((string)Lift.Get(nack,"Kind")=="NACK" && (long)Lift.Get(nack,"Request")==6 && (string)Lift.Get(nack,"Track")==track && (long)Lift.Get(nack,"Sequence")==0 && (string)Lift.Get(nack,"Token")==Lift.Token &&
            (long)Lift.Get(nack,"Epoch")==9 && (bool)Lift.Call("StrictElevatorMessage",nack),"B59 the NACK names the request and carries no motion");
        Lift.Call("RefreshElevatorFloor",BareNode(NetRole.Host),host,new IntPtr(9),1,"next");Check(Lift.Map(host,"Starts").Count==0,"B59 a new floor drops open requests");
        var pump=Uses(Lift.Method("PumpElevators"));int activate=pump.FindIndex(x=>x.EndsWith(".onActivate",StringComparison.Ordinal)),pose=pump.IndexOf("CoopSyncFixes.RemoteCanActivateElevator"),
            unique=pump.IndexOf("CoopSyncFixes.UniqueSimpleElevator"),take=pump.IndexOf("CoopSyncFixes.TakeElevatorRequest"),started=pump.FindLastIndex(x=>x.EndsWith(".isReady",StringComparison.Ordinal));
        Check(take>=0 && take<unique && unique<pose && pose<activate && activate<started && started<pump.IndexOf("CoopSyncFixes.AnswerElevatorRequest") && pump.Count(x=>x.EndsWith(".onActivate",StringComparison.Ordinal))==1,
            "B59 the pump takes the request, finds the one lift, checks the pose, starts it once, sees that it started and answers");
        int stamp=pump.IndexOf("CoopSyncFixes.StampElevatorRequest"),send=pump.LastIndexOf("CoopSyncFixes.ElevatorSendPeer");
        Check(stamp>=0 && stamp<send && send<pump.IndexOf("CoopSyncFixes.CompleteElevatorRequest") && pump.LastIndexOf("F:ElevatorMessage.Request")>send,"B59 every copy is stamped for its reader and the shared tuple is clean after it");
        Check((bool)Lift.Call("HostUrgentStates",one) && !(bool)Lift.Call("HostUrgentStates",old),"B59 +liftreq1 gets the urgent edge on its own");
        int subscribe=pump.IndexOf("CoopSyncFixes.ElevatorSubscriber"),support=pump.IndexOf("NetNode.PeerSupports");
        Check(subscribe>=0 && subscribe<support && support<take && pump[support+1]=="F:ElevatorPeer.Requests","B59 a new subscription learns from its connection whether the peer has +liftreq1");
        // Two lifts can share one track. Then the host has nothing to start, and the guest has nothing to predict.
        int Place(params string[] tracks)=>(int)Lift.Call("UniqueElevatorTrack",new List<string>(tracks),track);
        string Answer(params string[] tracks)=>Lift.Call("AnswerElevatorRequest",Lift.Host(),two,Act(7),Place(tracks)>=0) is {} no?(string)Lift.Get(no,"Kind"):"start";
        Check(Place("1:2:3:4:5",track,"2:4:2:8:2")==1 && Place()==-1 && Place(track,"1:2:3:4:5",track)==-1 && Place(track,track,track)==-1 &&
            Answer()=="NACK" && Answer(track)=="start" && Answer(track,track)=="NACK","B59 a track that two lifts share is refused like one that no lift has");
        var find=Uses(Lift.Method("UniqueSimpleElevator"));Check(find.Contains("CoopSyncFixes.CurrentSimpleElevators") && find.Contains("CoopSyncFixes.UniqueElevatorTrack"),"B59 every lookup by track goes through the one-match rule");
        // The platform rests at 504, the other end is 744. A guest who started its own lift is on its way when the host reads the ACT.
        bool At(bool requests,double y,double foot=504,double x=300)=>CoopSyncFixesElevatorRide.RemoteAtLift(requests,x,y,12,4,foot,20,30);
        Check(At(false,456) && At(false,552) && !At(false,455) && !At(false,553) && !At(false,504,504,x:200) && !At(false,double.NaN),"B59 without +liftreq1 the host wants the guest within 48 px of the platform, as in B08");
        Check(At(true,456) && At(true,553) && At(true,623) && !At(true,455) && At(true,691,744) && At(true,625,744),"B59 a guest whose own lift carried it on is still at this lift");
        Check(!At(true,624) && !At(true,744) && !At(true,623,744) && !At(true,504,744) && !At(true,570,504,x:200) && !At(true,570,504,x:double.NaN),"B59 a guest at the other end or beside the shaft is not");
        var near=Uses(Lift.Method("RemoteCanActivateElevator"));Check(near.IndexOf("F:ElevatorPeer.Requests")>=0 && near.IndexOf("F:ElevatorPeer.Requests")<near.IndexOf("CoopSyncFixesElevatorRide.RemoteMayStart") && near.Contains("CoopSyncFixes.RemoteElevatorPlayerDowned"),"B59 the pose check knows which kind of guest it reads");
    }

    static void RequestGuest()
    {
        const string track="2:4:2:8:2";var guest=Lift.Guest();var truth=Lift.Map(guest,"Truth");
        bool Accept(object m)=>(bool)Lift.Call("AcceptElevatorClientMessage",guest,m);
        bool Nack(object m,long now=1010)=>(bool)Lift.Call("AcceptElevatorNack",guest,m,now);
        object Refusal(string name="Request",object value=null){var m=Lift.Message("NACK",("Request",7L));if(value!=null)Lift.Set(m,name,value);return m;}
        object Open(){var p=Lift.Predict(7);Lift.Set(guest,"Prediction",p);return p;}
        bool Dropped()=>Lift.Field(guest,"Prediction").GetValue(guest)==null && truth.Count==0;
        var before=Lift.State(0,20);Check(Accept(before) && ReferenceEquals(truth[track],before),"B59 the newest valid STATE is the rollback truth");
        var open=Open();
        Check(Accept(Lift.State(0,21)) && Accept(Lift.State(6,22)) && !(bool)Lift.Get(open,"Echoed"),"B59 a keepalive or another request is no confirmation");
        Check(!Accept(Lift.State(7,22)) && !(bool)Lift.Get(open,"Echoed"),"B59 a stale sequence is no confirmation");
        Check(Accept(Lift.State(7,23)) && Accept(Lift.State(0,24)) && (bool)Lift.Get(open,"Echoed") && (long)Lift.Get(truth[track],"Sequence")==24,"B59 the echo is seen even when a later keepalive replaces its STATE");
        Check(!Nack(Refusal()),"B59 a NACK after the echo changes nothing");
        open=Open();
        foreach(var bad in new (string Name,object Value)[]{("Request",8L),("Track","2:4:2:9:2"),("Token","other"),("Floor","other"),("Boot","other"),("Epoch",8L),("BuildSerial",2L)})
            Check(!Nack(Refusal(bad.Name,bad.Value)) && !(bool)Lift.Get(open,"Refused"),"B59 a NACK with another "+bad.Name+" is ignored");
        Check(!Nack(Refusal(),2501),"B59 an old NACK is ignored");
        long accepted=(long)Lift.Map(guest,"AcceptedSequences")[track];
        Check(Nack(Refusal()) && (bool)Lift.Get(open,"Refused") && accepted==(long)Lift.Map(guest,"AcceptedSequences")[track] && Accept(Lift.State(0,accepted+1)),"B59 a matching NACK refuses the start and keeps the STATE order");
        Check((bool)Lift.Call("ElevatorPredictionWaits",guest,track) && !(bool)Lift.Call("ElevatorPredictionWaits",guest,"2:4:2:9:2"),"B59 a second press on the same lift cannot replace the open one");
        var rest=Lift.State(0,30,("Cy",8),("Yr",1.0),("Ty",216.0),("Dy",0.0));
        bool Rests(int cy=8,double yr=1,double ty=216)=>(bool)Lift.Call("RestsLikeHost",rest,cy,yr,ty);
        Check(Rests() && !Rests(9,0) && !Rests(8,.99) && !Rests(8,1,72) && !(bool)Lift.Call("RestsLikeHost",Lift.State(),6,.5,72.0),"B59 a start needs the host's exact rest tuple");
        Check(Accept(Lift.Message("ACK",("Epoch",10L))) && Dropped(),"B59 a new host epoch drops the prediction and its truth");
        Open();Lift.Call("RefreshElevatorFloor",BareNode(NetRole.Client),guest,new IntPtr(9),1,"next");Check(Dropped(),"B59 a cut to another floor drops the prediction");
    }

    static void RequestGlue()
    {
        var allow=Uses(Lift.Method("AllowElevatorActivation"));var act=Uses(Lift.Method("SendElevatorAct"));var can=Uses(Lift.Method("CanPredictElevator"));var guide=Uses(Lift.Method("GuideElevator"));
        bool Moves(IEnumerable<string> uses)=>uses.Any(x=>x.EndsWith(".set_cy",StringComparison.Ordinal) || x.EndsWith(".set_yr",StringComparison.Ordinal) || x.EndsWith(".setPosPixel",StringComparison.Ordinal));
        int send=act.IndexOf("CoopSyncFixes.SendElevatorRequest"),pad=act.IndexOf("F:InteractionSync.LocalLiftRequested"),made=act.IndexOf("LiftPrediction..ctor");
        Check(!allow.Concat(act).Concat(guide).Concat(Uses(Lift.Method("BeforeElevatorPhysics"))).Any(x=>x.EndsWith(".onActivate",StringComparison.Ordinal)),"B59 the guest never calls onActivate, so its own start cannot send a second ACT");
        Check(act.IndexOf("CoopSyncFixes.ElevatorPredictionWaits")>=0 && act.IndexOf("CoopSyncFixes.ElevatorPredictionWaits")<act.IndexOf("CoopSyncFixes.CanPredictElevator") && act.IndexOf("CoopSyncFixes.CanPredictElevator")<send && send<pad && pad<made &&
            act.Contains("NetNode.GuestRttMilliseconds"),"B59 the ACT goes out first, then either the pad cue of a waiting press or the native start with its own");
        Check(new[]{"CoopSyncFixes.ElevatorPredictReady","NetNode.PeerSupports","CoopSyncFixes.FreshElevatorMessage","CoopSyncFixes.RestsLikeHost","CoopSyncFixes.UniqueSimpleElevator","CoopSyncFixes.LocalHeroRides","F:ElevatorSession.LastAck","F:ElevatorSession.Truth"}.All(can.Contains),
            "B59 a start needs the token, a live subscription, a fresh rest tuple, one such lift and a rider");
        var step=Uses(Lift.Method("StepElevatorPrediction"));int stepped=guide.IndexOf("CoopSyncFixes.StepElevatorPrediction");
        Check(stepped>=0 && new[]{"CoopSyncFixes.LocalHeroRides","CoopSyncFixes.UniqueSimpleElevator","CoopSyncFixes.ReadLiftMotion"}.All(x=>guide.IndexOf(x)>=0 && guide.IndexOf(x)<stepped) &&
            new[]{"Elevator.set_ty","Elevator.set_moveDir"}.All(x=>guide.IndexOf(x)>stepped) && guide.FindIndex(x=>x.EndsWith(".set_dy",StringComparison.Ordinal))>stepped && !Moves(guide) && step.Contains("LiftPrediction.Tick") && !step.Any(x=>x.Contains(".set_")),
            "B59 the prediction steers velocity and target, never a position");
        Check(guide.IndexOf("F:InteractionSync.LocalLiftCancelled")>stepped,"B59 the pad learns that the lift is back, so its last tick is no arrival");
        // A restored tuple skips the deadband: one conditional branch between the measurement and the switch.
        var before=Uses(Lift.Method("BeforeElevatorPhysics"),true);int measured=before.IndexOf("CoopSyncFixes.RecordElevatorStateError"),band=before.IndexOf("F:CoopSyncFixes.ElevatorDeadbandEnabled");
        Check(before.IndexOf("CoopSyncFixes.GuideElevator")>=0 && before.IndexOf("CoopSyncFixes.GuideElevator")<measured && measured<band && before.GetRange(measured,band-measured).Count(x=>x=="branch")==1 && before.Contains("CoopSyncFixesElevatorRide.BackSnap"),
            "B59 an exact tuple is written without the deadband");
        // The pump: a NACK has its own reader, before the one for STATE and ACK. The deadline is read after the last message.
        var pump=Uses(Lift.Method("PumpElevators"));int nack=pump.IndexOf("CoopSyncFixes.AcceptElevatorNack");
        Check(nack>0 && pump.LastIndexOf("\"NACK",nack)>pump.IndexOf("CoopSyncFixes.TryAcceptHostElevatorRide") && nack<pump.IndexOf("CoopSyncFixes.AcceptElevatorClientMessage"),"B59 the guest's pump hands a NACK to its own reader");
        int last=pump.FindLastIndex(x=>x.EndsWith(".TryDequeue",StringComparison.Ordinal));
        Check(last>=0 && pump.IndexOf("CoopSyncFixes.ExpireElevatorPrediction")>last,"B59 the deadline is read after the messages of the frame");
        var rider=Uses(Lift.Method("LocalHeroRides"));
        Check(rider.Contains("CoopSyncFixes.LocalElevatorPlayerDowned") && rider.Contains("CoopSyncFixesElevatorRide.RiderOn") && rider.Any(x=>x.EndsWith(".get_life",StringComparison.Ordinal)),"B59 a downed, dead or replaced rider ends the wait");
        var settle=Uses(Lift.Method("SettleElevator"));
        Check(Uses(Lift.Method("AfterElevatorPhysics")).Contains("CoopSyncFixes.SettleElevator") && settle.Contains("LiftPrediction.Settle") && settle.Any(x=>x.EndsWith(".get_frict",StringComparison.Ordinal)) && !Moves(settle),"B59 the host's velocity is back after the steered tick");
        // INTERELEV, the 0.5.1 path: both receivers skip a SimpleElevator while this module runs, so a predicted ride cannot start one twice.
        Check(Uses(Lift.Method("InitializeElevatorSynchronization")).Contains("\"SkipLegacySimpleElevator") && !act.Concat(guide).Any(x=>x.Contains("SendInterElevator")),"B59 the 0.5.1 lift messages stay out of a predicted ride");
    }

    static void RequestSwitch()
    {
        var ready=Lift.Table.GetField("s_ready",S);int lift=(int)Enum.Parse(Lift.Flag,"LiftReq1");
        var known=(System.Collections.IDictionary)Lift.Fixes.GetNestedType("CsfSwitches",BindingFlags.NonPublic).GetField("Known",S).GetValue(null);
        var fields=new[]{"ElevatorModuleInitialized","ElevatorRequestInitialized","ElevatorPredictTripped","ElevatorPredictFaults"}.Select(Lift.Static).ToDictionary(x=>x,x=>x.GetValue(null));int saved=(int)ready.GetValue(null);
        try
        {
            bool Offered()=>((int)ready.GetValue(null)&lift)!=0;bool Predicts()=>(bool)Lift.Call("ElevatorPredictReady");
            void Install(bool module,bool off)
            {
                ready.SetValue(null,0);Lift.Static("ElevatorRequestInitialized").SetValue(null,false);Lift.Static("ElevatorModuleInitialized").SetValue(null,module);
                known["ELEVATOR_REQUEST"]=off;Lift.Call("InitializeElevatorRequests");
            }
            Install(false,false);Check(!Offered() && !Predicts(),"B59 no token without the elevator module");
            Install(true,true);Check(!Offered() && !Predicts(),"B59 COOP_SYNC_DISABLE_ELEVATOR_REQUEST=1 offers no token");
            Install(true,false);Check(Offered() && Predicts(),"B59 the token is offered by default once the module is installed");
            Lift.Static("ElevatorPredictFaults").SetValue(null,0);
            for(int i=0;i<2;i++)Lift.Call("ElevatorPredictFault",new InvalidOperationException("fixture"));
            Check(Offered() && Predicts(),"B59 two faults keep the prediction");
            Lift.Call("ElevatorPredictFault",new InvalidOperationException("fixture"));
            Check(!Offered() && !Predicts(),"B59 the third fault ends the prediction and withdraws the token");
            Check(Uses(Lift.Method("InitializeExperimentalElevators")).Last(x=>x.StartsWith("CoopSyncFixes.Initialize",StringComparison.Ordinal))=="CoopSyncFixes.InitializeElevatorRequests","B59 the token is offered after the last handler");
        }
        finally{known.Remove("ELEVATOR_REQUEST");foreach(var pair in fields)pair.Key.SetValue(null,pair.Value);ready.SetValue(null,saved);}
    }

    // The specification's fixture through the real reader on both seats, then everything that must not get through.
    static void RequestWire()
    {
        const string head="{\"V\":1,\"Sender\":0,",ids="\"BuildSerial\":1,\"Kind\":\"KIND\",\"Token\":\""+Lift.Token+"\",\"Floor\":\""+Lift.Floor+"\",\"Boot\":\""+Lift.Boot+"\",\"Track\":\"2:4:2:8:2\",\"ConnectionNonce\":\""+Lift.Nonce+"\",";
        const string moving=head+"\"Cx\":3,\"Cy\":6,\"Left\":2,\"Right\":4,\"Top\":2,\"Bottom\":8,\"Width\":2,\"MoveDir\":-1,\"Epoch\":9,\"Sequence\":21,\"Request\":7,"+ids+"\"Xr\":0.5,\"Yr\":0.5,\"Ty\":72.0,\"Dy\":-0.1,\"Bdy\":0.0,\"Speed\":1.0}";
        const string empty=head+"\"Cx\":0,\"Cy\":0,\"Left\":0,\"Right\":0,\"Top\":0,\"Bottom\":0,\"Width\":0,\"MoveDir\":0,\"Epoch\":9,\"Sequence\":0,\"Request\":7,"+ids+"\"Xr\":0.0,\"Yr\":0.0,\"Ty\":0.0,\"Dy\":0.0,\"Bdy\":0.0,\"Speed\":0.0}";
        static string Line(string json)=>"CSFEL1|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(json))+"\n";
        string state=moving.Replace("KIND","STATE"),act=empty.Replace("KIND","ACT"),nack=empty.Replace("KIND","NACK");
        string Written(object message)=>(string)Lift.Call("EncodeElevatorPeerMessage",Lift.Peer(),message,Lift.Nonce);
        Check(Written(Lift.State(7))==Line(state),"B59 fixture: the first moving STATE, byte for byte");
        Check(Written(Lift.Message("NACK",("Request",7L)))==Line(nack) && Written(Lift.Message("ACT",("Request",7L)))==Line(act),"B59 fixture: ACT and NACK, byte for byte");

        object Bare(Type type)=>System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var old=DeadCellsMultiplayerMod.ModEntry._net;var enabled=Lift.Static("ElevatorModuleInitialized");var was=enabled.GetValue(null);
        using var lifetime=new System.Threading.CancellationTokenSource();
        void Add(string table,object key,object value){var joins=Lift.Static(table).GetValue(null);joins.GetType().GetMethod("Add",I).Invoke(joins,new[]{key,value});}
        void Join(string table,object key){var context=Lift.New("JoinContext");Lift.Set(context,"Nonce",Lift.Nonce);Add(table,key,context);}
        (Func<string,int> Read,object Session) Seat(bool host,bool agreed,bool steam=false)
        {
            var node=BareNode(host?NetRole.Host:NetRole.Client);Lift.Set(node,"_cts",lifetime);Lift.Set(node,"_clientsLock",new object());Lift.Set(node,"_useSteamTransport",steam);
            var flag=Enum.Parse(Lift.Flag,agreed?"LiftReq1":"None");var session=host?Lift.Host():Lift.Guest();
            if(host)
            {
                Lift.Set(node,"_listener",Bare(typeof(System.Net.Sockets.TcpListener)));var table=typeof(NetNode).GetField(steam?"_steamClients":"_clients",I);
                var clients=(System.Collections.IDictionary)Activator.CreateInstance(table.FieldType);table.SetValue(node,clients);
                var client=Bare(table.FieldType.GetGenericArguments()[1]);Lift.Set(client,"_handshakeComplete",1);Lift.Set(client,"Extensions",flag);clients[2]=client;Join("HostConnections",client);
            }
            else
            {
                Lift.Set(node,"ID",2);Lift.Set(node,"_client",Bare(typeof(System.Net.Sockets.TcpClient)));
                Lift.Set(node,"_hostExtensions",flag);Join("ClientConnections",node);
            }
            Add("ElevatorSessions",node,session);
            return (line=>
            {
                DeadCellsMultiplayerMod.ModEntry._net=node;int queued=(int)Lift.Get(session,"Queued");int? sender=host?2:null;
                line=new string(line.AsSpan());   // the receive age is bound to the string object
                Lift.Call("RecordReceivedLineAge",node,line,sender,Environment.TickCount64);
                object[] args={node,line,sender,"must-clear",false};
                if((bool)Lift.Method("ReadElevatorWire").Invoke(null,args) || args[3]!=null)throw new InvalidOperationException("forwarded");
                return (int)Lift.Get(session,"Queued")-queued;
            },session);
        }
        try
        {
            enabled.SetValue(null,true);
            var guest=Seat(false,true);var host=Seat(true,true);var steamHost=Seat(true,true,true);var plain=Seat(false,false);var plainHost=Seat(true,false);
            Check(guest.Read(Line(state))==1 && guest.Read(Line(nack))==1 && guest.Read(Line(act))==0,"B59 wire, guest: STATE and NACK are read, an ACT is not");
            foreach(var (seat,name) in new[]{(host,"TCP"),(steamHost,"Steam")})
                Check(seat.Read(Line(act))==1 && seat.Read(Line(nack))==0 && seat.Read(Line(state))==0,"B59 wire, "+name+" host: only the guest's ACT is read");
            Check(plain.Read(Line(nack))==0 && plain.Read(Line(state))==1 && plainHost.Read(Line(act))==1,"B59 wire without +liftreq1: no NACK, STATE and ACT as in B08");
            var broken=new Dictionary<string,Func<string,string>>
            {
                ["cut before Speed"]=j=>j.Substring(0,j.IndexOf(",\"Speed\""))+"}",["repeated Request"]=j=>j.Replace("\"Request\":7","\"Request\":7,\"Request\":7"),["unknown key"]=j=>j.Replace("}",",\"More\":1}"),
                ["missing Sender"]=j=>j.Replace("\"Sender\":0,",""),["other order"]=j=>j.Replace("\"V\":1,\"Sender\":0","\"Sender\":0,\"V\":1"),["other case"]=j=>j.Replace("\"Request\"","\"request\""),
                ["white space"]=j=>j.Replace("{\"V\"","{ \"V\""),["Ride on another kind"]=j=>j.Replace("}",",\"Ride\":1}"),["Offset on another kind"]=j=>j.Replace("}",",\"Offset\":0.5}"),
                ["negative Request"]=j=>j.Replace("\"Request\":7","\"Request\":-7"),["Request overflow"]=j=>j.Replace("\"Request\":7","\"Request\":9223372036854775808"),["leading zero"]=j=>j.Replace("\"Request\":7","\"Request\":07"),
                ["other version"]=j=>j.Replace("\"V\":1","\"V\":2"),["other nonce"]=j=>j.Replace("bbbbb","bbbbd"),["short token"]=j=>j.Replace("aaaaa","aaaa"),["trailing bytes"]=j=>j+" "
            };
            foreach(var item in broken)Check(guest.Read(Line(item.Value(state)))==0 && guest.Read(Line(item.Value(nack)))==0 && host.Read(Line(item.Value(act)))==0,"B59 wire refuses "+item.Key);
            Check(guest.Read(Line(state).Substring(0,120))==0 && guest.Read(Line(state).Substring(0,121))==0 && guest.Read("CSFEL1|not-base64")==0,"B59 wire refuses cut Base64");
            foreach(var (from,to) in new[]{("\"Request\":7","\"Request\":0"),("\"Sequence\":0","\"Sequence\":3"),("\"MoveDir\":0","\"MoveDir\":1"),("\"Cx\":0","\"Cx\":4"),("\"Dy\":0.0","\"Dy\":0.5"),("\"Epoch\":9","\"Epoch\":0"),
                ("\"Dy\":0.0","\"Dy\":\"NaN\""),("2:4:2:8:2","02:4:2:8:2"),("cccccccc","cccc")})
                Check(nack.Contains(from) && guest.Read(Line(nack.Replace(from,to)))==0 && host.Read(Line(act.Replace(from,to)))==0,"B59 wire refuses ACT and NACK with "+to);
            // B08 falls back to Newtonsoft for a text that is not canonical, and still does for a peer without the extension.
            Check(plain.Read(Line(state.Replace("{\"V\"","{ \"V\"")))==1 && plain.Read(Line(state.Replace("\"Request\":7","\"Request\":7,\"Request\":7")))==1,"B59 wire without +liftreq1 keeps the B08 reader");
            // What the reader lets through is matched again on the game thread.
            bool Accept(params (string Name,object Value)[] fields)=>(bool)Lift.Call("AcceptElevatorClientMessage",guest.Session,Lift.State(7,21,fields));
            Check(Accept() && !Accept() && !Accept(("Sequence",20L)) && !Accept(("Sequence",30L),("Boot",Lift.Nonce)) && !Accept(("Sequence",30L),("Track","2:4:2:9:2")) && !Accept(("Sequence",30L),("Dy",double.NaN)) && Accept(("Sequence",30L)),
                "B59 apply refuses a repeated or stale Sequence, another Boot, a track that does not match its bounds and NaN");
        }
        finally{DeadCellsMultiplayerMod.ModEntry._net=old;enabled.SetValue(null,was);}
    }

    static void HostStateSends()
    {
        var csf=typeof(CoopSyncFixes);
        Type Nested(string name)=>csf.GetNestedType(name,BindingFlags.NonPublic);
        MethodInfo Method(string name)=>csf.GetMethod(name,S);
        object Get(object owner,string name)=>owner.GetType().GetField(name,I).GetValue(owner);
        void Set(object owner,string name,object value)=>owner.GetType().GetField(name,I).SetValue(owner,value);

        var session=Activator.CreateInstance(Nested("ElevatorSession"),true);
        const string floor="test-floor|512",boot="00000000000000000000000000000001";
        const string token1="00000000000000000000000000000002",token2="00000000000000000000000000000003";
        const string nonce1="00000000000000000000000000000004",nonce2="00000000000000000000000000000005";
        Set(session,"Floor",floor);Set(session,"Boot",boot);Set(session,"Epoch",9L);
        var connection1=new object();var connection2=new object();
        var subscriber=Method("ElevatorSubscriber");var record=Method("RecordHostElevatorState");
        var due=Method("ElevatorStateDue");var encode=Method("EncodeElevatorPeerMessage");
        var motionType=Nested("ElevatorMotion");var messageType=Nested("ElevatorMessage");
        object Motion(object state)=>Activator.CreateInstance(motionType,new[]{state});
        object Subscribe(int id,object connection,string token,long serial,out bool added)
        {
            var sub=Activator.CreateInstance(messageType,true);
            Set(sub,"Sender",id);Set(sub,"Floor",floor);Set(sub,"Token",token);Set(sub,"BuildSerial",serial);
            object[] args={session,sub,connection,id==3,false};
            var peer=subscriber.Invoke(null,args);added=(bool)args[4];return peer;
        }

        // Independent construction of the m2-int STATE layout and encode expression, including the final LF.
        var expected=new Alpha1Message{Kind="STATE",Floor=floor,Boot=boot,Epoch=9,Track="10:13:20:30:4",
            Left=10,Right=13,Top=20,Bottom=30,Width=4,Cx=12,Cy=20,Xr=0,Yr=1,Ty=504,MoveDir=1,Speed=2};
        object Capture(long sequence)
        {
            expected.Sequence=sequence;
            return record.Invoke(null,new object[]{session,expected.Track,sequence,
                (expected.Left,expected.Right,expected.Top,expected.Bottom,expected.Width),
                (expected.Cx,expected.Cy,expected.Xr,expected.Yr,expected.Ty,expected.MoveDir,expected.Dy,expected.Bdy,expected.Speed)});
        }
        bool Due(object peer,object state,long now)=>(bool)due.Invoke(null,new[]{peer,state,Motion(state),now});
        int compared=0;
        void Send(object peer,object state,long now,string nonce,string token,long serial,bool want,string name)
        {
            bool send=Due(peer,state,now);
            Check(send==want,"host STATE: "+name);
            if(!send)return;
            expected.Token=token;expected.BuildSerial=serial;expected.ConnectionNonce=nonce;
            Set(state,"Token",Get(peer,"Token"));
            string line=(string)encode.Invoke(null,new[]{peer,state,nonce});
            var json=JsonConvert.SerializeObject(expected,Formatting.None);
            var baseline=Encoding.UTF8.GetBytes("CSFEL1|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(json))+"\n");
            Check(Encoding.UTF8.GetBytes(line).SequenceEqual(baseline),"m2-int STATE bytes: "+name);
            compared++;

            // Simulate the successful transport call. The pump saves this tuple only after ElevatorSendPeer returns true.
            var sent=(System.Collections.IDictionary)Get(peer,"SentStates");
            Type entry=sent.GetType().GetGenericArguments()[1];
            sent[expected.Track]=Activator.CreateInstance(entry,Motion(state),now);
        }

        var peer1=Subscribe(2,connection1,token1,1,out bool added);
        Check(added,"host STATE: first SUB creates a peer");
        var idle=Capture(1);
        Check(Due(peer1,idle,1000) && Due(peer1,idle,1100),"host STATE: failed attempt can retry on the next tick");
        Send(peer1,idle,1000,nonce1,token1,1,true,"first idle STATE");
        Check(ReferenceEquals(idle,Capture(7)),"host STATE: fixedUpdate reuses the track record");
        Check(ReferenceEquals(peer1,Subscribe(2,connection1,token1,1,out added)) && !added,"host STATE: periodic SUB keeps send history");
        Send(peer1,idle,1100,nonce1,token1,1,false,"sequence alone leaves the lift idle");
        Send(peer1,idle,1999,nonce1,token1,1,false,"idle immediately before keepalive");
        Send(peer1,Capture(63),2000,nonce1,token1,1,true,"idle keepalive at 1000 ms");
        Set(idle,"ReceivedAt",1000L);
        Check((bool)Method("FreshElevatorMessage").Invoke(null,new object[]{idle,2000L}) &&
            !(bool)Method("FreshElevatorMessage").Invoke(null,new object[]{idle,2501L}),"host STATE: keepalive is inside the protocol freshness window");

        // Isolate each motion field from the moving-lift override, including the wire's two representations of zero.
        var motion=Motion(idle);var matches=motionType.GetMethod("Matches",I);
        foreach(var field in new (string Name,object Value)[]{("Cx",13),("Cy",21),("Xr",0.1),("Yr",0.99),("Ty",504.1),
            ("MoveDir",-1),("Dy",0.01),("Bdy",0.01),("Speed",2.1),("Xr",-0.0)})
        {
            var original=Get(idle,field.Name);Set(idle,field.Name,field.Value);
            Check(!(bool)matches.Invoke(motion,new[]{Motion(idle)}) && Due(peer1,idle,2100),"host STATE: detects "+field.Name+" change to "+field.Value);
            Set(idle,field.Name,original);
        }
        expected.Xr=-0.0;
        Send(peer1,Capture(68),2050,nonce1,token1,1,true,"signed zero survives change detection and encoding");

        var peer2=Subscribe(3,connection2,token2,5,out added);
        Check(added && !ReferenceEquals(peer1,peer2),"host STATE: another peer gets independent history");
        Send(peer2,Capture(70),2100,nonce2,token2,5,true,"new peer receives the idle track immediately");
        Send(peer1,idle,2100,nonce1,token1,1,false,"first peer stays idle when the other peer subscribes");
        Check(Subscribe(2,connection1,token2,1,out _)==null,"host STATE: same-build token change rejected");
        var replacement=Subscribe(2,connection1,token2,2,out added);
        Check(added && !ReferenceEquals(peer1,replacement),"host STATE: new build token replaces history");
        Send(replacement,Capture(77),2200,nonce1,token2,2,true,"new token receives current idle state");
        peer1=Subscribe(2,new object(),token2,2,out added);
        Check(added && !ReferenceEquals(replacement,peer1),"host STATE: new connection replaces history even with the same token");
        Send(peer1,Capture(83),2300,nonce1,token2,2,true,"reconnected peer receives current idle state");

        var track=expected.Track;
        expected.Track="11:13:20:30:4";expected.Left=11;
        var other=Capture(89);
        Check(!ReferenceEquals(idle,other),"host STATE: different track uses a different capture record");
        Send(peer1,other,2400,nonce1,token2,2,true,"new track has independent history on the same peer");
        expected.Track=track;expected.Left=10;

        expected.Ty=744;expected.Dy=1;
        Send(peer1,Capture(90),2400,nonce1,token2,2,true,"start at the next 100 ms tick");
        Send(peer1,Capture(96),2500,nonce1,token2,2,true,"moving lift retains its cadence even with repeated motion tuple");
        expected.Cy=21;expected.Yr=0.5;
        Send(peer1,Capture(102),2600,nonce1,token2,2,true,"moving lift sends updated native position");
        expected.Cy=30;expected.Yr=1;expected.Dy=0;expected.MoveDir=0;
        Send(peer1,Capture(108),2700,nonce1,token2,2,true,"stop at the next tick with endpoint yr=1");
        Send(peer1,Capture(114),2800,nonce1,token2,2,false,"settled lift returns to idle cadence");
        Send(peer1,Capture(168),3700,nonce1,token2,2,true,"next keepalive is relative to the stop");
        Check(compared==12,"host STATE: all 12 retained fixture messages compared to m2-int bytes");
    }

    static void Csf(List<string> log)
    {
        var csf=typeof(CoopSyncFixes);
        object Get(string name)=>csf.GetField(name,S).GetValue(null);
        void Set(string name,object value)=>csf.GetField(name,S).SetValue(null,value);
        MethodInfo M(string name)=>csf.GetMethod(name,S)??throw new MissingMethodException("CoopSyncFixes",name);

        // JSON: Alpha1 text kept for every Alpha1 kind; RIDE round trip.
        var messageType=csf.GetNestedType("ElevatorMessage",BindingFlags.NonPublic);
        object Msg(string kind)
        {
            var m=Activator.CreateInstance(messageType,true);
            foreach(var kv in new Dictionary<string,object>{{"Kind",kind},{"Floor","f"},{"Token",Guid.Empty.ToString("N")},{"BuildSerial",3L},{"Boot",Guid.Empty.ToString("N")},{"Epoch",2L},
                {"Sequence",9L},{"Request",4L},{"Track","154:157:95:118:4"},{"Left",154},{"Right",157},{"Top",95},{"Bottom",118},{"Width",4},{"Cx",156},{"Cy",100},{"Xr",0.0},{"Yr",0.25},
                {"Ty",2304.0},{"Dy",-0.36},{"Bdy",0.0},{"Speed",2.0},{"MoveDir",-1},{"ConnectionNonce","n"},{"Sender",2}})messageType.GetField(kv.Key,I).SetValue(m,kv.Value);
            return m;
        }
        foreach(var kind in new[]{"SUB","ACT","ACK","STATE"})
        {
            var now=Msg(kind);var old=new Alpha1Message();
            foreach(var f in typeof(Alpha1Message).GetFields(I))f.SetValue(old,messageType.GetField(f.Name,I).GetValue(now));
            string oldJson=JsonConvert.SerializeObject(old,Formatting.None);
            Check(JsonConvert.SerializeObject(now,Formatting.None)==oldJson,"json: "+kind+" text identical to Alpha1");
            string line=(string)M("ElevatorEncode").Invoke(null,new[]{now});
            Check(line=="CSFEL1|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(oldJson))+"\n","wire: "+kind+" uses the m2-int envelope and bytes");
        }
        var ride=Msg("RIDE");messageType.GetField("Ride",I).SetValue(ride,1);messageType.GetField("Offset",I).SetValue(ride,-12.5);
        var text=JsonConvert.SerializeObject(ride,Formatting.None);var back=JsonConvert.DeserializeObject(text,messageType);
        Check((string)M("ElevatorEncode").Invoke(null,new[]{ride})=="CSFEL1|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(text))+"\n",
            "wire: RIDE uses the m2-int encoder including optional fields");
        Check(text.Contains("\"Ride\":1") && text.Contains("\"Offset\":-12.5") && (int)messageType.GetField("Ride",I).GetValue(back)==1 && (double)messageType.GetField("Offset",I).GetValue(back)==-12.5,"json: RIDE round trip");
        var alpha1Reads=JsonConvert.DeserializeObject<Alpha1Message>(text);
        Check(alpha1Reads!=null && alpha1Reads.Kind=="RIDE","json: an Alpha1 reader ignores the RIDE fields (no exception)");
        var off=Msg("RIDE");text=JsonConvert.SerializeObject(off,Formatting.None);
        Check(!text.Contains("\"Ride\"") && (int)messageType.GetField("Ride",I).GetValue(JsonConvert.DeserializeObject(text,messageType))==0,"json: RIDE off omits the flag and reads back as off");
        // The RIDE window is exactly the protocol's own queue freshness bound for a RIDE message (FreshElevatorMessage).
        var freshMessage=M("FreshElevatorMessage");var stamped=Msg("RIDE");messageType.GetField("ReceivedAt",I).SetValue(stamped,1000L);
        bool QueueFresh(long now)=>(bool)freshMessage.Invoke(null,new object[]{stamped,now});
        Check(QueueFresh(1000+CoopSyncFixesElevatorRide.FreshMs) && !QueueFresh(1001+CoopSyncFixesElevatorRide.FreshMs) &&
            CoopSyncFixesElevatorRide.RideFresh(1000+CoopSyncFixesElevatorRide.FreshMs,1000) && !CoopSyncFixesElevatorRide.RideFresh(1001+CoopSyncFixesElevatorRide.FreshMs,1000),
            "fresh: the RIDE window equals FreshElevatorMessage's bound for a RIDE (an older report could not even be dequeued)");

        // Alpha1 ElevatorProbe.ManagedChecks regression set (STATE validation and client acceptance unchanged).
        var sessionType=csf.GetNestedType("ElevatorSession",BindingFlags.NonPublic);
        var valid=M("ValidElevatorState");var accept=M("AcceptElevatorClientMessage");
        var token=Guid.NewGuid().ToString("N");var boot=Guid.NewGuid().ToString("N");
        void SetF(object o,string k,object v)=>o.GetType().GetField(k,I).SetValue(o,v);
        object State(string kind="STATE",long sequence=1,long epoch=1)
        {
            var m=Activator.CreateInstance(messageType,true);
            foreach(var kv in new Dictionary<string,object>{{"Kind",kind},{"Floor","isolated-floor"},{"Token",token},{"BuildSerial",1L},{"Boot",boot},{"Epoch",epoch},{"Sequence",sequence},
                {"Track","10:13:20:30:4"},{"Left",10},{"Right",13},{"Top",20},{"Bottom",30},{"Width",4},{"Cx",12},{"Cy",20},{"Xr",0.0},{"Yr",1.0},{"Ty",744.0},{"Dy",-0.5},{"Bdy",0.0},{"Speed",2.0},{"MoveDir",1}})SetF(m,kv.Key,kv.Value);
            return m;
        }
        object Session(){var s=Activator.CreateInstance(sessionType,true);SetF(s,"Floor","isolated-floor");SetF(s,"Token",token);SetF(s,"LocalBuildSerial",1L);return s;}
        bool Valid(object m)=>(bool)valid.Invoke(null,new[]{m});bool Accept(object s,object m)=>(bool)accept.Invoke(null,new[]{s,m});
        Check(Valid(State()),"regression: native endpoint yr=1 valid");
        foreach(var f in new[]{"Xr","Yr","Ty","Dy","Bdy","Speed"}){var bad=State();SetF(bad,f,double.NaN);Check(!Valid(bad),"regression: NaN "+f+" refused");}
        var stopped=State();SetF(stopped,"Ty",504.0);SetF(stopped,"MoveDir",0);Check(Valid(stopped),"regression: stopped moveDir 0");
        var badTrack=State();SetF(badTrack,"Track","10:14:20:30:4");Check(!Valid(badTrack),"regression: mismatched track refused");
        var rideAsState=State("RIDE");Check(!Valid(rideAsState),"regression: a RIDE is never a STATE");
        var s1=Session();Check(!Accept(s1,State()),"regression: STATE needs the epoch ACK");Check(Accept(s1,State("ACK")),"regression: ACK accepted");
        Check(Accept(s1,State()) && !Accept(s1,State()),"regression: fresh STATE once, duplicate refused");
        Check(!Accept(s1,State(sequence:0)) && Accept(s1,State(sequence:2)),"regression: sequence order");
        Check(!Accept(s1,State(sequence:3,epoch:2)) && Accept(s1,State("ACK",epoch:2)) && !Accept(s1,State(sequence:100,epoch:1)),"regression: host rebuild needs a new ACK");

        // Handshake: the module and RIDE flags are set here by reflection (this process never runs Initialize).
        var strip=M("StripElevatorRideToken");var require=M("RequireElevators");var adv1=M("AdvertiseElevators");var adv2=M("AdvertiseElevatorRide");
        var requireCine=M("RequireCinematicPresentation");var requireJoin=M("RequireCapability");
        Set("ElevatorModuleInitialized",true);Set("CineModuleInitialized",true);
        string Strip(string line){var a=new object[]{line};strip.Invoke(null,a);return (string)a[0];}
        bool Pass(MethodInfo prefix,ref string line){var a=new object[]{line,0,null,null,true};var go=(bool)prefix.Invoke(null,a);line=(string)a[0];return go && (bool)a[4];}
        // The real Priority.First validators in every order, then Join's EndsWith("+csf1.3a"): the base build must remain.
        string Chain(string line,string[] order)
        {
            foreach(var step in order)
            {
                if(step=="ride")line=Strip(line);
                else if(!Pass(step=="elev"?require:requireCine,ref line))return "refused by "+step;
            }
            return Pass(requireJoin,ref line)?line.Split('|')[2]:"refused by join";
        }
        var orders=new[]{new[]{"ride","elev","cine"},new[]{"elev","ride","cine"},new[]{"cine","elev","ride"},new[]{"elev","cine","ride"}};
        Set("ElevatorRideInitialized",true);Set("ElevatorRideTripped",false);
        foreach(var o in orders)
        {
            var key=string.Join(">",o);
            Check(Chain("WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n",o)=="0.8.91","handshake: Alpha2 line with +csfelev2 passes ("+key+")");
            Check(Chain("WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1\n",o)=="0.8.91","handshake: partner without +csfelev2 still passes, RIDE off ("+key+")");
            Check(Chain("WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev2\n",o)=="refused by elev","handshake: +csfelev2 never replaces the mandatory +csfelev1 ("+key+")");
        }
        Set("ElevatorRideTripped",true);
        Check(Chain("HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n",new[]{"elev","cine","ride"})=="0.8.91","handshake: strip still runs after a RIDE fault trip");
        Set("ElevatorRideInitialized",false);Set("ElevatorRideTripped",false);
        Check(Chain("HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n",new[]{"elev","ride","cine"})=="0.8.91","handshake: strip still runs with RIDE switched off");
        // Documented consequence for a mixed pair: an Alpha1 peer (no ride strip) refuses an Alpha2 line at Join.
        Check(Chain("HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n",new[]{"elev","cine"})=="refused by join","handshake: an Alpha1 peer refuses +csfelev2 (mixed Alpha1/Alpha2 is refused anyway)");
        // M1 B10a-cont: the arguments for the advertiser's parameter count (the build adds MethodBase __originalMethod, null here)
        object[] Args(MethodInfo m,string line){var a=new object[m.GetParameters().Length];a[0]=line;return a;}
        object[] a1=Args(adv1,"HELLO|19|0.8.91+csf1.3a+csfcine1\n");adv1.Invoke(null,a1);
        Check((string)a1[0]=="HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n","advertise: the Alpha1 postfix still adds exactly +csfelev1");
        object[] a2=Args(adv2,"HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n");adv2.Invoke(null,a2);
        Check((string)a2[0]=="HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n","advertise: no +csfelev2 while RIDE is not installed");
        Set("ElevatorRideInitialized",true);a2=Args(adv2,"HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n");adv2.Invoke(null,a2);
        Check((string)a2[0]=="HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1+csfelev2\n","advertise: +csfelev2 while RIDE runs");
        Set("ElevatorRideTripped",true);a2=Args(adv2,"HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n");adv2.Invoke(null,a2);
        Check((string)a2[0]=="HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n","advertise: no +csfelev2 after a fault trip");
        Set("ElevatorRideTripped",false);Set("ElevatorRideInitialized",false);
        // Fault gate: three faults trip RIDE (logging goes to Serilog's silent default logger here).
        Set("ElevatorRideFaults",0);Set("ElevatorRideInitialized",true);var fault=M("ElevatorRideFault");
        fault.Invoke(null,new object[]{new Exception("t1")});fault.Invoke(null,new object[]{new Exception("t2")});
        bool readyAfter2=(bool)M("ElevatorRideReady").Invoke(null,null);fault.Invoke(null,new object[]{new Exception("t3")});
        Check(readyAfter2 && !(bool)M("ElevatorRideReady").Invoke(null,null) && (bool)Get("ElevatorRideTripped"),"fault gate: RIDE off after the third fault");
        Set("ElevatorRideTripped",false);Set("ElevatorRideInitialized",false);Set("ElevatorRideFaults",0);
        Set("ElevatorModuleInitialized",false);Set("CineModuleInitialized",false);
        // ReadElevatorWire on an isolated node (Alpha1 checks): consumed without forwarding; foreign lines untouched.
        var receive=M("ReadElevatorWire");var node=(NetNode)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        object[] mal={node,"CSFEL1|not-base64",null,"must-clear",false};
        Check(!(bool)receive.Invoke(null,mal) && mal[3]==null && (bool)mal[4],"wire: malformed CSFEL1 consumed without forward");
        object[] other={node,"PING",null,"untouched",false};
        Check((bool)receive.Invoke(null,other) && (string)other[3]=="untouched" && !(bool)other[4],"wire: other lines keep the base handler");

        // Runtime IL of the loaded base assembly matches the pins (the same API InitializeElevatorRide uses).
        const BindingFlags any=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
//M1     foreach(var p in CoopSyncFixesElevatorRide.Pins)   // M1 B10a-cont: the pins are deleted (header); 7 checks not run
//M1     {
//M1         var owner=p.Owner=="ModEntry"?typeof(DeadCellsMultiplayerMod.ModEntry):typeof(NetNode);
//M1         var ms=owner.GetMethods(any).Where(x=>x.Name==p.Name).ToArray();
//M1         Check(ms.Length==1 && CoopSyncFixesElevatorRide.PinMatches(p.Owner,p.Name,ms[0].GetMethodBody()?.GetILAsByteArray()),"pin matches the loaded base assembly: "+p.Owner+"."+p.Name);
//M1     }
        // Members InitializeElevatorRide resolves exist with the expected shapes.
        Check(typeof(DeadCellsMultiplayerMod.ModEntry).GetProperty("IsRemoteKingTransitionActive",any)?.GetMethod?.IsStatic==true &&
            typeof(DeadCellsMultiplayerMod.ModEntry).GetProperty("IsRemoteKingCreationBlocked",any)?.GetMethod?.IsStatic==true,"members: the two ghost-creation guards are static bool properties");
        Check(typeof(DeadCellsMultiplayerMod.ModEntry).GetField("clients",S)?.FieldType.IsArray==true,"members: ModEntry.clients is the ghost array");

        // Glue: which production method calls which rule (catches a dropped call that the rules alone cannot see).
        bool Has(string method,params string[] uses){var u=Uses(M(method));var miss=uses.Where(x=>!u.Contains(x)).ToArray();if(miss.Length>0)log.Add("glue "+method+" misses "+string.Join(",",miss));return miss.Length==0;}
        Check(Has("BeforeElevatorPhysics","CoopSyncFixes.RecordElevatorStateError","CoopSyncFixesElevatorRide.SkipState","CoopSyncFixesElevatorRide.RiderOn","F:CoopSyncFixes.ElevatorDeadbandEnabled","F:CoopSyncFixes.ElevatorDeadbandSkips"),"glue: STATE apply measures, deadbands and uses the shared rider test");
        Check(Has("PumpElevators","CoopSyncFixesElevatorRide.HostKind","CoopSyncFixes.TryAcceptElevatorRide","CoopSyncFixes.TryPumpElevatorRide","CoopSyncFixes.TryObserveHostElevatorRide","CoopSyncFixes.ElevatorRideReady"),"glue: host dispatch by kind, client RIDE pump, host ride log");
        Check(Has("PumpElevators","CoopSyncFixes.ElevatorSubscriber","CoopSyncFixes.ElevatorStateDue","CoopSyncFixes.ElevatorSendPeer","F:ElevatorPeer.SentStates"),"glue: host pump uses per-subscription STATE scheduling and records sends");
        Check(Has("CaptureElevator","F:ElevatorSession.Sequence","CoopSyncFixes.RecordHostElevatorState") &&
            Has("AfterElevatorPhysics","CoopSyncFixes.CaptureElevator") && Has("ElevatorSendPeer","CoopSyncFixes.EncodeElevatorPeerMessage"),"glue: fixedUpdate captures sequenced motion and the peer sends the tested encoding");
        Check(Has("ReadElevatorWire","CoopSyncFixesElevatorRide.HostKind","CoopSyncFixes.ElevatorRideReady"),"glue: host wire admits RIDE only while RIDE runs");
        Check(Has("FindRiddenElevator","CoopSyncFixesElevatorRide.RiderOn","CoopSyncFixes.ElevatorRideCandidates","CoopSyncFixes.LocalElevatorPlayerDowned"),"glue: one rider test for every lift, never while downed");
        Check(Has("PumpElevatorRide","CoopSyncFixes.FindRiddenElevator","CoopSyncFixesElevatorRide.SendAction","CoopSyncFixes.ElevatorSendHost","CoopSyncFixes.ObserveElevatorRideEpisode","\"RIDE"),"glue: client RIDE sender");
        Check(Has("TryObserveHostElevatorRide","CoopSyncFixes.ElevatorRideReady","CoopSyncFixes.FindRiddenElevator","CoopSyncFixes.ObserveElevatorRideEpisode","CoopSyncFixes.ElevatorRideFault"),"glue: host ride log is gated and fault-contained");
        Check(Has("ObserveElevatorRideEpisode","CoopSyncFixes.StartElevatorRideEpisode","CoopSyncFixes.StopElevatorRideEpisode") &&
            Has("StartElevatorRideEpisode","CoopSyncFixes.LogElevatorRide","\"[CoopSyncFixes] Elevator ride start type={Type} level={Level} track={Track} sync={Sync}"),"glue: ride start/stop lines name type and level");
        Check(Has("LogElevatorRide","CoopSyncFixesElevatorRide.LogAllowed"),"glue: ride lines are rate-limited");
        Check(Has("StopElevatorRideEpisode","CoopSyncFixes.LogElevatorRide","\"[CoopSyncFixes] Elevator ride stop type={Type} level={Level} track={Track} seconds={Seconds} moved={Moved} rideMessages={Sent} states={States} skipped={Skipped} maxErrorPx={MaxError} errors={Buckets}",
            "F:CoopSyncFixes.ElevatorDeadbandSkips","F:CoopSyncFixes.ElevatorAppliedStates","F:CoopSyncFixes.ElevatorStateErrorRideMax","F:CoopSyncFixes.ElevatorStateErrorBuckets"),"glue: the ride stop line carries the per-ride STATE statistics (B evidence without a probe)");
        Check(Has("RecordElevatorStateError","F:CoopSyncFixes.ElevatorStateErrorRideMax","CoopSyncFixesElevatorRide.ErrorBucket"),"glue: every measured STATE feeds the ride maximum and the histogram");
        Check(Has("PresentElevatorRiders","CoopSyncFixesElevatorRide.RideFresh","CoopSyncFixes.PinElevatorRider","CoopSyncFixes.EndElevatorRidePresentation"),"glue: host presentation loop");
        Check(Has("PinElevatorRider","CoopSyncFixesElevatorRide.LiftMoving","CoopSyncFixesElevatorRide.PinWindow","CoopSyncFixesElevatorRide.RemoteOnLift","CoopSyncFixesElevatorRide.PinnedY",
            "CoopSyncFixes.ReadElevatorRemotePosition","CoopSyncFixes.RemoteElevatorPlayerDowned","Entity.setPosPixel","CoopSyncFixesElevatorRide.Settled"),"glue: pin uses every presentation rule, the settled stop hold and the downed gate");
        // The settled hold is decided after the POS read: the second PinWindow call follows ReadElevatorRemotePosition.
        {var u=Uses(M("PinElevatorRider"));int read=u.IndexOf("CoopSyncFixes.ReadElevatorRemotePosition"),settle=u.IndexOf("CoopSyncFixesElevatorRide.Settled"),last=u.LastIndexOf("CoopSyncFixesElevatorRide.PinWindow");
            Check(u.Count(x=>x=="CoopSyncFixesElevatorRide.PinWindow")==2 && read>=0 && settle>read && last>settle && u.IndexOf("Entity.setPosPixel")>last,"glue: outer hold bound before the POS read, the settled hold after it, then the pin");}
        {var u=Uses(M("PinElevatorRider"));int body=u.IndexOf("Entity.setPosPixel"),sprite=u.IndexOf("ModEntry.PlaceMotionSprite");
            Check(u.IndexOf("CoopSyncFixesElevatorRide.PinnedY")<u.IndexOf("DrawHeight.Sample") && u.IndexOf("DrawHeight.Sample")<body &&
                body<u.LastIndexOf("CoopSyncFixesElevatorRide.PinnedY") && u.LastIndexOf("CoopSyncFixesElevatorRide.PinnedY")<sprite &&
                u.Contains("ModEntry.get_BootFrame") && u.Contains("NetNode.MotionNow"),"glue: pinned physical foot and smoothed draw foot use separate inputs");}
        Check(Has("PresentElevatorRiders","F:ElevatorPeer.RideDrawHeight","NetNode.ReleasePositionPin") &&
            Has("EndElevatorRidePresentation","F:ElevatorPeer.RideDrawHeight","NetNode.SetPositionLift"),"glue: failed pins and ride teardown clear the draw segment");
        Check(Has("PresentElevatorRiders","F:CoopSyncFixes.ElevatorRideReportAgeMs","F:CoopSyncFixes.ElevatorRideMaxReportAgeMs","F:ElevatorPeer.RideMaxAge"),"glue: host records the RIDE report age per pinned frame");
        Check(Has("EndElevatorRidePresentation","\"[CoopSyncFixes] Elevator ride presentation stop peer={Peer} level={Level} track={Track} reason={Reason} seconds={Seconds} pinnedFrames={Pinned} maxCorrectionPx={Max} maxReportAgeMs={Age} maxHoldMs={Hold}",
            "F:ElevatorPeer.RideMaxAge","F:ElevatorPeer.RideMaxHold"),"glue: the presentation stop line carries the report age and the stop hold (playtest evidence)");
        Check(Has("TryAcceptElevatorRide","CoopSyncFixesElevatorRide.ValidRide","CoopSyncFixes.ElevatorRideFault"),"glue: RIDE acceptance validates and is fault-gated");
        Check(Has("AfterReceiveGhostCoords","CoopSyncFixes.ElevatorRideReady","CoopSyncFixes.PresentElevatorRiders","CoopSyncFixes.ElevatorRideFault"),"glue: ReceiveGhostCoords postfix is gated and fault-contained");
        Check(Has("TryPumpElevatorRide","CoopSyncFixes.ElevatorRideReady","CoopSyncFixes.PumpElevatorRide","CoopSyncFixes.ElevatorRideFault"),"glue: client pump is gated and fault-contained");
        Check(Has("InitializeElevatorRide","\"ELEVATOR_RIDE","\"ReceiveGhostCoords","\"AfterReceiveGhostCoords","\"AdvertiseElevatorRide","\"ObserveElevatorRideHandshake"),"glue: RIDE install pins, then patches");
        Check(Has("InitializeExperimentalElevators","\"ELEVATOR_DEADBAND","CoopSyncFixes.InitializeElevatorRide"),"glue: deadband switch and RIDE install");
        Check(Has("InitializeElevatorProtocol","\"StripElevatorRideToken"),"glue: the optional token strip is always installed with the module");
        Check(Has("AdvertiseElevatorRide","CoopSyncFixes.ElevatorRideReady","CoopSyncFixesElevatorRide.AppendToken"),"glue: advertisement gated");
        Check(Has("StripElevatorRideToken","CoopSyncFixesElevatorRide.TryStripToken"),"glue: strip uses the rule");
        Check(Has("ObserveElevatorRideHandshake","CoopSyncFixesElevatorRide.HasToken","F:ElevatorSession.RemoteRide"),"glue: client records the host's token");
        log.Add("csf type "+csf.Assembly.GetName().Name);
    }
}
