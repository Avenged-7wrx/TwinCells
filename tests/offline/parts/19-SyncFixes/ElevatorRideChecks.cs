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
    static List<string> Uses(MethodBase m)
    {
        var il=m.GetMethodBody().GetILAsByteArray();var module=m.Module;var list=new List<string>();
        for(int i=0;i<il.Length;)
        {
            short v=il[i]==0xFE?(short)(0xFE00|il[i+1]):il[i];i+=il[i]==0xFE?2:1;
            if(!Ops.TryGetValue(v,out var op))throw new InvalidOperationException("unknown opcode in "+m.Name);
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
        Check(Has("ObserveElevatorRideEpisode","CoopSyncFixes.LogElevatorRide","\"[CoopSyncFixes] Elevator ride start type={Type} level={Level} track={Track} sync={Sync}"),"glue: ride start/stop lines name type and level");
        Check(Has("LogElevatorRide","CoopSyncFixesElevatorRide.LogAllowed"),"glue: ride lines are rate-limited");
        Check(Has("ObserveElevatorRideEpisode","\"[CoopSyncFixes] Elevator ride stop type={Type} level={Level} track={Track} seconds={Seconds} moved={Moved} rideMessages={Sent} states={States} skipped={Skipped} maxErrorPx={MaxError} errors={Buckets}",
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
