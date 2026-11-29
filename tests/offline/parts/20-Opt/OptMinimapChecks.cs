using System;
using System.Collections.Generic;
using System.Linq;
using R=OptMinimapRules;

// Managed checks of OptMinimapRules (Test-Managed.ps1 -Only OptMinimap). The fast path (Decide + PlanBuffer), the
// shadow comparison (ShadowFrame) and the shipped loop frame (MinimapState: plain path, shadow frame, fallback, bypass
// flag, sampler) are run against a literal transcription of the release body after orig,
// Minimapreveal.Hook_MiniMap_postUpdate IL_0007-IL_01A3 (release 0.5.1, REL 88211-88352), on a model of the minimap:
// trackers (null / king tracker / other tracker / element the DLR cast rejects), clients, markers.
public static class OptMinimapChecks
{
    static int _fail,_count;
    static void Check(bool ok,string what){_count++;if(!ok){_fail++;Console.WriteLine("OptMinimapChecks FAIL: "+what);}}

    public static int Run()
    {
        _fail=0;_count=0;
        Sampling();SamplerRoutes();DecideUnits();DecideExhaustive();Sequences();StaleMemoDetected();Throwing();
        Plans();Comparison();ShadowFrames();Releases();Observing();LoopFrames();LoopFaults();StaleAfterWarmup();
        Faults();Guards();Shapes();Stubs();Patches();Pins();Counters();
        Console.WriteLine("OptMinimapChecks: "+_count+" checks, "+_fail+" failed");
        return _fail;
    }

    // ---------------------------------------------------------------- model
    enum K{Null,King,Other,Bad}
    struct Trackers:R.IKingTrackers
    {
        public K[] A;public int Calls;public bool Lie;                    // Lie: every tracker counts as a king tracker
        public bool IsKingAt(int i)
        {
            Calls++;
            var k=A[i];
            if(k==K.Null)return false;                                    // IsTrue(Equal(e, null)) -> continue
            if(k==K.Bad)throw new InvalidCastException("model: not an MMTracker");
            return Lie||k==K.King;                                        // Std.is(mm.e, KingSkin.Class)
        }
    }
    sealed class Mk{public double X,Y;public Mk(double x,double y){X=x;Y=y;}}
    sealed class AccessFault:Exception{public AccessFault():base("model: marker read failed"){}}
    struct Acc:R.IMarkerAccess<Mk>
    {
        public int Writes;public int SentinelThrows;                      // SentinelThrows: reads of a sentinel that throw
        public double X(Mk m)=>Read(m.X);public double Y(Mk m)=>Read(m.Y);
        double Read(double v){if(SentinelThrows>0&&R.IsSentinel(v)){SentinelThrows--;throw new AccessFault();}return v;}
        public void SetX(Mk m,double v){Writes++;m.X=v;}public void SetY(Mk m,double v){Writes++;m.Y=v;}
    }
    sealed class World
    {
        public bool[] Present;public int[] Cx,Cy;public Dictionary<int,Mk> Markers=new();
        public World Clone()
        {
            var w=new World{Present=(bool[])Present.Clone(),Cx=(int[])Cx.Clone(),Cy=(int[])Cy.Clone()};
            var copies=new Dictionary<Mk,Mk>(ReferenceEqualityComparer.Instance);
            foreach(var kv in Markers){if(!copies.TryGetValue(kv.Value,out var c))copies[kv.Value]=c=new Mk(kv.Value.X,kv.Value.Y);w.Markers[kv.Key]=c;}
            return w;
        }
        public string State()=>string.Join(";",Markers.OrderBy(kv=>kv.Key).Select(kv=>kv.Key+":"+BitConverter.DoubleToInt64Bits(kv.Value.X)+","+BitConverter.DoubleToInt64Bits(kv.Value.Y)));
        public bool AnySentinel()=>Markers.Values.Any(m=>R.IsSentinel(m.X)||R.IsSentinel(m.Y));
        public bool AnyPair(){for(int k=0;k<Present.Length;k++)if(Present[k]&&Markers.ContainsKey(k))return true;return false;}
    }
    struct Src:R.IPlanSource<Mk>
    {
        public World W;public int Opens;public bool HideFromSnapshot;
        public void Open(){Opens++;}
        public int ClientCount=>W.Present.Length;
        public bool HasClient(int k)=>W.Present[k];
        public bool TryMarker(int k,out Mk m)=>W.Markers.TryGetValue(k,out m);
        public double X(int k)=>W.Cx[k];public double Y(int k)=>W.Cy[k];
        public Dictionary<int,Mk> Markers()=>HideFromSnapshot?new Dictionary<int,Mk>():W.Markers;
    }
    // The release body as the part runs it (no-op orig): the transcription, rethrowing what it throws.
    sealed class RelLog{public int Runs;public bool FlagInside=true;}
    struct Rel:R.IReleaseBody
    {
        public World W;public bool King;public K[] A;public RelLog Log;
        public void Run(){Log.Runs++;if(!R.InRelease)Log.FlagInside=false;var e=Release(true,King,A,W);if(e!=null)throw e;}
    }
    // Clients 0..n-1 at distinct cells; markers start at other distinct values so every write is visible.
    static World MakeWorld(int clients,int presentMask,int markerMask,bool shareMarker)
    {
        var w=new World{Present=new bool[clients],Cx=new int[clients],Cy=new int[clients]};
        for(int k=0;k<clients;k++){w.Present[k]=(presentMask>>k&1)!=0;w.Cx[k]=10+7*k;w.Cy[k]=-20-3*k;}
        for(int k=0;k<clients+1;k++)if((markerMask>>k&1)!=0)w.Markers[k]=new Mk(1000.5+k,-1000.25-k);
        if(shareMarker&&w.Markers.ContainsKey(0)&&clients>1)w.Markers[1]=w.Markers[0];
        return w;
    }
    static IEnumerable<World> Worlds()
    {
        yield return MakeWorld(0,0,0,false);
        yield return MakeWorld(1,1,1,false);
        yield return MakeWorld(1,0,1,false);
        yield return MakeWorld(1,1,0,false);
        yield return MakeWorld(2,3,3,false);
        yield return MakeWorld(2,2,1,false);
        yield return MakeWorld(3,5,7,false);
        yield return MakeWorld(3,7,15,false);
        yield return MakeWorld(2,3,3,true);
        yield return MakeWorld(3,6,5,false);
    }

    // Literal transcription of the release body after orig (REL 88211-88352). Returns what it throws (null: nothing).
    static Exception Release(bool circle,bool king,K[] trackers,World w)
    {
        try
        {
            if(!circle)return null;                                   // IL_000F brfalse IL_01A3
            int n=trackers.Length;                                    // IL_001B get_trackers, IL_0022 get_length
            for(int i=0;i<n;i++)
            {
                var e=trackers[i];                                    // IL_0034 getDyn
                if(e==K.Null)continue;                                // IL_00D6 IsTrue(Equal(e, null))
                if(e==K.Bad)throw new InvalidOperationException("model: RuntimeBinderException of the Convert site");
                if(!king)continue;                                    // IL_011F king == null
                if(e!=K.King)continue;                                // IL_013E Std.is(mm.e, KingSkin.Class)
                var clients=w.Present;                                // IL_0140 ldsfld clients
                for(int k=0;k<clients.Length;k++)
                {
                    if(!clients[k])continue;                          // IL_0155
                    if(!w.Markers.TryGetValue(k,out var m))continue;  // IL_0161
                    m.X=(double)w.Cx[k];                              // IL_016C get_cx, conv.r8, set_x
                    m.Y=(double)w.Cy[k];                              // IL_017B get_cy, conv.r8, set_y
                }
            }
            return null;
        }
        catch(Exception x){return x;}
    }
    // The fast path's frame: Decide, then plan + apply once.
    static Exception Fast(ref R.Memo memo,bool circle,bool king,K[] trackers,long id,long version,bool memoAllowed,World w,out R.Route route,out int calls)
    {
        route=R.Route.KingNull;calls=0;
        try
        {
            if(!circle)return null;
            int n=trackers.Length;
            var t=new Trackers{A=trackers};
            try{route=R.Decide(ref memo,king,n,id,version,memoAllowed,ref t,out bool any,out _,out _);
                if(any){var src=new Src{W=w};var plan=new R.PlanBuffer<Mk>();plan.Build(ref src);var acc=new Acc();plan.Apply(ref acc);plan.Clear();}}
            finally{calls=t.Calls;}
            return null;
        }
        catch(Exception x){return x;}
    }
    static IEnumerable<K[]> Arrays(int maxLength,params K[] kinds)
    {
        for(int n=0;n<=maxLength;n++)
        {
            int total=1;for(int i=0;i<n;i++)total*=kinds.Length;
            for(int code=0;code<total;code++)
            {
                var a=new K[n];int c=code;
                for(int i=0;i<n;i++){a[i]=kinds[c%kinds.Length];c/=kinds.Length;}
                yield return a;
            }
        }
    }
    static bool HasKing(K[] a)=>Array.IndexOf(a,K.King)>=0;

    // ---------------------------------------------------------------- sampling
    static void Sampling()
    {
        Check(R.WarmShadows==4096&&R.ShadowPeriod==256,"first 4096, then every 256th");
        Check(R.ShouldShadow(1,false)&&R.ShouldShadow(4096,false)&&!R.ShouldShadow(4097,false),"warm-up boundary");
        Check(!R.ShouldShadow(4351,false)&&R.ShouldShadow(4352,false)&&!R.ShouldShadow(4353,false),"17 x 256 compared, neighbours not");
        Check(R.ShouldShadow(256*1000,false)&&!R.ShouldShadow(256*1000+1,false),"later periods");
        Check(!R.ShouldShadow(0,false)&&!R.ShouldShadow(-256,false)&&!R.ShouldShadow(0,true),"0 and negative never");
        Check(R.ShouldShadow(4097,true)&&R.ShouldShadow(1234567,true),"all mode: every loop frame");
        long n=0;for(long i=1;i<=4096+256*10;i++)if(R.ShouldShadow(i,false))n++;
        Check(n==4096+10,"compared frames in the first 4096+2560");
        Check(R.ShadowAllMode("all")&&!R.ShadowAllMode("ALL")&&!R.ShadowAllMode("1")&&!R.ShadowAllMode(null),"COOP_OPT_SHADOW=all only");
        Check(R.SwitchSet("1")&&!R.SwitchSet("0")&&!R.SwitchSet("true")&&!R.SwitchSet(null)&&!R.SwitchSet(""),"switch value 1 only");
        Check(R.MemoSwitch=="COOP_OPT_MINIMAP_MEMO_DISABLE","memo switch name");
    }

    // The negative-memo route's own warm-ups (ShadowSampler). Frames 4097..4351 hold no multiple of 256.
    static void SamplerRoutes()
    {
        Check(R.RouteWarm==4096&&R.EpochWarm==64,"route warm-up 4096, 64 per negative memo");
        var s=new R.ShadowSampler();long n=0;
        for(long f=1;f<=4096;f++)if(s.Next(f,false,true,R.Route.IndexHit,false))n++;
        Check(n==4096&&s.NegShadows==0,"first 4096 loop frames compared whatever the route; only negative-memo frames count for its warm-up");
        n=0;for(long f=4097;f<=4096+2560;f++)if(s.Next(f,false,true,R.Route.IndexHit,false))n++;
        Check(n==10,"then every 256th ("+n+")");
        // the global warm-up used up by KingNull frames: the negative-memo route still gets its 4096
        var k=new R.ShadowSampler();
        for(long f=1;f<=5000;f++)k.Next(f,false,false,R.Route.KingNull,false);
        Check(k.NegShadows==0,"other routes do not use up the negative-memo warm-up");
        n=0;for(long f=5001;f<=9096;f++)if(k.Next(f,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==4096&&k.NegShadows==4096,"every negative-memo frame compared until 4096 were ("+n+", "+k.NegShadows+")");
        n=0;for(long f=9097;f<=9608;f++)if(k.Next(f,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==2&&k.NegShadows==4098,"after both warm-ups: the 256-period only (9216, 9472)");
        // a newly stored negative memo: its first 64 uses
        var e=new R.ShadowSampler{NegShadows=R.RouteWarm,KingBefore=true};long g=4097;
        Check(!e.Next(g++,false,true,R.Route.NegativeMemo,false),"warm-ups done, no new memo: not compared");
        Check(!e.Next(g++,false,true,R.Route.ScanNone,true),"the scan that stores a memo is not a shadow frame by itself");
        n=0;for(int i=0;i<64;i++)if(e.Next(g++,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==64,"first 64 uses of a new negative memo compared ("+n+")");
        Check(!e.Next(g++,false,true,R.Route.NegativeMemo,false),"the 65th use is not");
        e.Next(g++,false,true,R.Route.ScanNone,true);
        for(int i=0;i<100;i++){e.Next(g++,false,true,R.Route.IndexHit,false);}
        n=0;for(int i=0;i<64;i++)if(e.Next(g++,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==64&&!e.Next(g++,false,true,R.Route.NegativeMemo,false),"frames of other routes do not use up a memo's 64 ("+n+")");
        Check(e.NegShadows==R.RouteWarm+128,"compared negative-memo frames counted ("+e.NegShadows+")");
        Check(!e.Next(g++,false,true,R.Route.ScanNone,false)&&!e.Next(g++,false,true,R.Route.NegativeMemo,false),"a scan that stored no memo starts nothing");
        // king null -> non-null: the memo is used again after a pause
        var t=new R.ShadowSampler{NegShadows=R.RouteWarm,KingBefore=true};g=4097;
        t.Next(g++,false,false,R.Route.KingNull,false);t.Next(g++,false,false,R.Route.KingNull,false);
        n=0;for(int i=0;i<64;i++)if(t.Next(g++,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==64&&!t.Next(g++,false,true,R.Route.NegativeMemo,false),"king null -> non-null: the next 64 negative-memo frames compared ("+n+")");
        n=0;for(int i=0;i<20;i++)if(t.Next(g++,false,true,R.Route.NegativeMemo,false))n++;
        Check(n==0,"no restart while the king stays");
        Check(!new R.ShadowSampler{NegShadows=R.RouteWarm,KingBefore=false}.Next(4097,false,false,R.Route.KingNull,false),"king stays null: nothing");
        Check(new R.ShadowSampler{NegShadows=R.RouteWarm,KingBefore=true}.Next(4097,true,true,R.Route.IndexHit,false),"all mode: every loop frame");
        Check(new R.ShadowSampler{NegShadows=R.RouteWarm,KingBefore=true}.Next(4352,false,true,R.Route.IndexHit,false),"period frame");
    }

    // ---------------------------------------------------------------- Decide, unit cases
    static R.Route D(ref R.Memo m,bool king,K[] a,long id,long ver,bool allowed,out bool any,out int calls,out R.Rescan why)
    {
        var t=new Trackers{A=a};
        var r=R.Decide(ref m,king,a.Length,id,ver,allowed,ref t,out any,out int scanned,out why);
        calls=t.Calls;
        if(scanned!=calls)Check(false,"scanned counter equals oracle calls");
        return r;
    }
    static void DecideUnits()
    {
        var a=new[]{K.Other,K.Null,K.King,K.Other};
        var m=R.Memo.Empty;
        Check(D(ref m,false,a,1,1,true,out bool any,out int calls,out var why)==R.Route.KingNull&&!any&&calls==0&&m.Index==-1&&!m.NegValid,"no king: no tracker is looked at, nothing written");
        Check(D(ref m,true,a,1,1,true,out any,out calls,out why)==R.Route.ScanFound&&any&&calls==3&&m.Index==2&&why==R.Rescan.NoMemo,"first scan stops at the first king tracker");
        Check(D(ref m,true,a,1,1,true,out any,out calls,out why)==R.Route.IndexHit&&any&&calls==1&&m.Index==2,"next frame: one test at the remembered index");
        Check(!m.NegValid,"a positive answer leaves no negative memo");
        var b=new[]{K.Other,K.Null,K.Other};
        Check(D(ref m,true,b,1,2,true,out any,out calls,out why)==R.Route.ScanNone&&!any&&calls==4&&why==R.Rescan.IndexMiss&&m.Index==-1,"hint is no king tracker any more: one test at the hint, then a full rescan");
        var past=new R.Memo{Index=3};
        Check(D(ref past,true,b,1,2,true,out any,out calls,out why)==R.Route.ScanNone&&calls==3&&why==R.Rescan.IndexMiss,"hint past the end: not tested, full rescan");
        m=past;
        Check(m.NegValid&&m.NegId==1&&m.NegLength==3&&m.NegVersion==2,"negative memo keyed by id, length, version");
        Check(D(ref m,true,b,1,2,true,out any,out calls,out why)==R.Route.NegativeMemo&&!any&&calls==0,"same key: no tracker is looked at");
        var c=new[]{K.Other,K.King,K.Other};
        var m2=m;Check(D(ref m2,true,c,2,2,true,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.IdChanged,"other array id: rescan");
        m2=m;Check(D(ref m2,true,new[]{K.Other,K.King},1,2,true,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.LengthChanged,"other length: rescan");
        m2=m;Check(D(ref m2,true,c,1,3,true,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.VersionChanged,"other version: rescan");
        m2=m;Check(D(ref m2,true,c,1,2,false,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.MemoOff,"memo not allowed: rescan even with the same key");
        m2=R.Memo.Empty;Check(D(ref m2,true,b,1,2,false,out any,out calls,out why)==R.Route.ScanNone&&!m2.NegValid,"memo not allowed: no negative memo is stored");
        m2=new R.Memo{Index=-1,NegValid=false,NegId=1,NegLength=3,NegVersion=2};
        Check(D(ref m2,true,c,1,2,true,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.NoMemo,"no valid negative memo: matching key fields alone never answer");
        m2=R.Memo.Empty;m2.Index=0;Check(D(ref m2,true,new[]{K.King,K.King},5,5,true,out any,out calls,out why)==R.Route.IndexHit&&calls==1&&m2.Index==0,"index 0 is a valid hint");
        m2=R.Memo.Empty;m2.Index=1;Check(D(ref m2,true,new[]{K.King,K.Other},5,5,true,out any,out calls,out why)==R.Route.ScanFound&&calls==2&&m2.Index==0&&why==R.Rescan.IndexMiss,"stale hint: rescan from 0");
        m2=R.Memo.Empty;m2.Index=-1;Check(D(ref m2,true,new K[0],5,5,true,out any,out calls,out why)==R.Route.ScanNone&&calls==0&&m2.NegValid&&m2.NegLength==0,"empty array: negative memo of length 0");
        Check(D(ref m2,true,new[]{K.King},5,5,true,out any,out calls,out why)==R.Route.ScanFound&&any&&why==R.Rescan.LengthChanged,"push after an empty array: length differs");
        Check(R.RouteName(R.Route.IndexHit)=="indexHit"&&R.RouteName(R.Route.NegativeMemo)=="negMemo"&&R.RouteName(R.Route.KingNull)=="kingNull"&&R.RouteName(R.Route.ScanFound)=="scanFound"&&R.RouteName(R.Route.ScanNone)=="scanNone","route names");
    }

    // ---------------------------------------------------------------- Decide = release, every small case
    static void DecideExhaustive()
    {
        long runs=0,bad=0,negHits=0,indexHits=0;
        foreach(var a in Arrays(5,K.Null,K.King,K.Other))
        foreach(bool king in new[]{true,false})
        foreach(bool circle in new[]{true,false})
        foreach(bool allowed in new[]{true,false})
        {
            int n=a.Length;bool hasKing=HasKing(a);
            var memos=new List<R.Memo>{R.Memo.Empty};
            for(int j=0;j<=n+1;j++)memos.Add(new R.Memo{Index=j});
            if(!hasKing)memos.Add(new R.Memo{Index=-1,NegValid=true,NegId=7,NegLength=n,NegVersion=3});      // consistent
            memos.Add(new R.Memo{Index=-1,NegValid=true,NegId=8,NegLength=n,NegVersion=3});                  // other id
            memos.Add(new R.Memo{Index=-1,NegValid=true,NegId=7,NegLength=n+1,NegVersion=3});                // other length
            memos.Add(new R.Memo{Index=-1,NegValid=true,NegId=7,NegLength=n,NegVersion=4});                  // other version
            foreach(var start in memos)
            foreach(var w0 in Worlds())
            {
                var wr=w0.Clone();var wf=w0.Clone();var memo=start;
                var er=Release(circle,king,a,wr);
                var ef=Fast(ref memo,circle,king,a,7,3,allowed,wf,out var route,out int calls);
                runs++;
                if(er!=null||ef!=null||wr.State()!=wf.State()){bad++;if(bad<=5)Console.WriteLine("  differs: ["+string.Join(",",a)+"] king="+king+" circle="+circle+" route="+route+" "+wr.State()+" / "+wf.State());}
                if(route==R.Route.NegativeMemo)negHits++;
                if(route==R.Route.IndexHit){indexHits++;if(calls!=1)bad++;}
                if(circle&&king&&route!=R.Route.KingNull){if(memo.Index>=0&&a[memo.Index]!=K.King)bad++;if(memo.NegValid&&hasKing)bad++;}
            }
        }
        Check(bad==0,"fast frame leaves exactly the release's markers ("+runs+" cases, "+bad+" differ)");
        Check(negHits>0&&indexHits>0,"the cases use the negative memo ("+negHits+") and the index hint ("+indexHits+")");
    }

    // ---------------------------------------------------------------- frame sequences on a model minimap
    // Operations the game can do between two frames: MiniMap.track (the mod's handler bumps the version first, then
    // the native push), stopTracking / destroyed splice (removal), a new MiniMap (new array, then tracks).
    static void Sequences()
    {
        foreach(bool allowed in new[]{true,false})
        {
            var rnd=new Random(20261111+(allowed?1:0));
            long id=1,version=0,frames=0,wrong=0,neg=0,hit=0,scans=0,calls=0,releaseCalls=0;
            var list=new List<K>();var memo=R.Memo.Empty;
            for(int f=0;f<60000;f++)
            {
                int ops=rnd.Next(4);
                for(int o=0;o<ops;o++)
                {
                    int op=rnd.Next(100);
                    if(op<30){version++;list.Add(rnd.Next(10)==0?K.King:K.Other);}
                    else if(op<55&&list.Count>0)list.RemoveAt(rnd.Next(list.Count));
                    else if(op<62){int at=list.IndexOf(K.King);if(at>=0)list.RemoveAt(at);}
                    else if(op<70&&list.Count>0){list.RemoveAt(rnd.Next(list.Count));version++;list.Add(rnd.Next(3)==0?K.King:K.Other);}  // removal + track in one window: same length
                    else if(op<71){id++;list=new List<K>();}
                    else if(op<73){version++;list.Add(K.Null);}
                }
                bool king=rnd.Next(20)!=0;
                var a=list.ToArray();var t=new Trackers{A=a};
                var r=R.Decide(ref memo,king,a.Length,id,version,allowed,ref t,out bool any,out _,out _);
                frames++;calls+=t.Calls;if(king)releaseCalls+=a.Count(x=>x!=K.Null);
                if(any!=(king&&HasKing(a)))wrong++;
                if(r==R.Route.NegativeMemo)neg++;else if(r==R.Route.IndexHit)hit++;else if(r==R.Route.ScanFound||r==R.Route.ScanNone)scans++;
            }
            Check(wrong==0,"sequence (memo "+(allowed?"on":"off")+"): every frame's answer is the release's ("+frames+" frames, "+wrong+" wrong)");
            Check(hit>0&&scans>0&&(allowed?neg>0:neg==0),"sequence (memo "+(allowed?"on":"off")+") routes: indexHit="+hit+" negMemo="+neg+" scans="+scans);
            Check(calls<releaseCalls,"sequence (memo "+(allowed?"on":"off")+"): fewer tracker tests than the release's Std.is calls ("+calls+" < "+releaseCalls+")");
        }
    }

    // A change the version does not see (a tracker replaced in place, or pushed past the mod's track handler): the
    // negative memo is stale, and the shadow's fresh scan disagrees with it.
    static void StaleMemoDetected()
    {
        var memo=R.Memo.Empty;
        var a=new[]{K.Other,K.Other};
        D(ref memo,true,a,1,9,true,out bool any,out _,out _);
        Check(!any&&memo.NegValid,"negative memo stored");
        a[1]=K.King;                                                  // no version bump, same id, same length
        var r=D(ref memo,true,a,1,9,true,out any,out _,out _);
        var t=new Trackers{A=a};bool full=R.FullScan(a.Length,ref t,out int idx);
        Check(r==R.Route.NegativeMemo&&!any&&full&&idx==1,"stale memo answers no, fresh scan answers yes");
        Check(!R.FlagAgrees(true,any,full),"the shadow flags the stale memo as a mismatch");
        Check(!R.ShadowAgrees(R.FlagAgrees(true,any,full),true,true,false),"a flag mismatch fails the shadow frame even when the markers agree");
        // with the memo off the same change is answered right
        var m2=memo;var r2=D(ref m2,true,a,1,9,false,out any,out _,out _);
        Check(r2==R.Route.ScanFound&&any,"memo off: the change is seen");
        // FullScan itself
        var e=new Trackers{A=new K[0]};Check(!R.FullScan(0,ref e,out idx)&&idx==-1,"full scan of nothing");
        var g=new Trackers{A=new[]{K.Null,K.Other,K.King,K.King}};Check(R.FullScan(4,ref g,out idx)&&idx==2&&g.Calls==3,"full scan finds the first king tracker");
        var h=new Trackers{A=new[]{K.Other,K.King}};Check(!R.FullScan(1,ref h,out idx)&&h.Calls==1,"full scan stays inside the length");
        Check(R.FlagAgrees(true,true,true)&&R.FlagAgrees(true,false,false)&&!R.FlagAgrees(true,true,false)&&!R.FlagAgrees(true,false,true),"flag truth table with king");
        Check(R.FlagAgrees(false,false,true)&&R.FlagAgrees(false,false,false)&&!R.FlagAgrees(false,true,true)&&!R.FlagAgrees(false,true,false),"no king: the decision must be no writes, whatever the scan says");
    }

    // An element the release's DLR Convert would reject (impossible for Array<MMTracker>): the release throws on every
    // frame, the fast path only when it reaches the element. The memo is left empty after a throw, and a shadow frame
    // fails whenever the release body throws.
    static void Throwing()
    {
        var a=new[]{K.Other,K.Bad,K.King};
        var memo=R.Memo.Empty;
        bool threw=false;
        try{var t=new Trackers{A=a};R.Decide(ref memo,true,3,1,1,true,ref t,out _,out _,out _);}catch(InvalidCastException){threw=true;}
        Check(threw&&memo.Index==-1&&!memo.NegValid,"a throw during the scan leaves no memo");
        memo=new R.Memo{Index=1};threw=false;
        try{var t=new Trackers{A=a};R.Decide(ref memo,true,3,1,1,true,ref t,out _,out _,out _);}catch(InvalidCastException){threw=true;}
        Check(threw&&memo.Index==-1&&!memo.NegValid,"a throw at the remembered index leaves no memo");
        var w=MakeWorld(1,1,1,false);
        Check(Release(true,false,a,w.Clone())!=null&&Release(true,true,a,w.Clone())!=null,"the release throws at such an element, with or without king");
        Check(Release(false,true,a,w.Clone())==null,"no kingcircle: the release does not look at the trackers");
        Check(!R.ShadowAgrees(true,true,true,true),"release threw in a shadow frame: mismatch");
        Check(Release(true,true,null,w.Clone()) is NullReferenceException,"null trackers: the release throws NullReferenceException");
        var m3=R.Memo.Empty;Check(Fast(ref m3,true,true,null,1,1,true,w.Clone(),out _,out _) is NullReferenceException,"null trackers: the fast frame throws too (then the release body runs and its exception goes on)");
    }

    // ---------------------------------------------------------------- plan
    static void Plans()
    {
        var w=MakeWorld(3,5,15,false);                                // clients 0 and 2 present, markers 0..3
        var src=new Src{W=w};var plan=new R.PlanBuffer<Mk>();
        Check(plan.Build(ref src)==2&&ReferenceEquals(plan.M[0],w.Markers[0])&&ReferenceEquals(plan.M[1],w.Markers[2]),"plan: present clients with a marker, ascending k");
        Check(src.Opens==1,"plan: the source is opened (clients / _kingMarkers read) once per build");
        Check(plan.X[0]==10&&plan.Y[0]==-20&&plan.X[1]==24&&plan.Y[1]==-26,"plan: (double)cx, (double)cy");
        var acc=new Acc();plan.Apply(ref acc);
        Check(acc.Writes==4&&w.Markers[0].X==10&&w.Markers[2].Y==-26&&w.Markers[1].X==1001.5&&w.Markers[3].X==1003.5,"apply writes x and y of the planned markers only");
        plan.Clear();Check(plan.Count==0&&plan.M[0]==null&&plan.M[1]==null,"clear drops the marker references");
        var big=MakeWorld(9,511,1023,false);var bs=new Src{W=big};
        Check(plan.Build(ref bs)==9&&ReferenceEquals(plan.M[8],big.Markers[8]),"plan grows past its first size");
        var none=MakeWorld(2,0,3,false);var ns=new Src{W=none};Check(plan.Build(ref ns)==0,"no client present: empty plan");
        var nomark=MakeWorld(2,3,0,false);var nm=new Src{W=nomark};Check(plan.Build(ref nm)==0,"no marker: empty plan");
        // once = per king tracker: three king trackers write the same values three times
        foreach(var w0 in Worlds())
        {
            var w1=w0.Clone();var w3=w0.Clone();
            Release(true,true,new[]{K.King},w1);Release(true,true,new[]{K.King,K.Other,K.King,K.King},w3);
            Check(w1.State()==w3.State(),"one pass leaves what three passes leave");
        }
    }

    // ---------------------------------------------------------------- comparison rules
    static void Comparison()
    {
        double s=R.Sentinel;
        Check(R.IsSentinel(s)&&!double.IsNaN(s)&&!double.IsInfinity(s)&&s< -1e299,"sentinel is a finite value far outside the int range");
        foreach(long v in new long[]{int.MinValue,int.MinValue+1,-1,0,1,int.MaxValue-1,int.MaxValue,12345,-98765})Check(!R.IsSentinel((double)(int)v),"(double)int is never the sentinel: "+v);
        Check(!R.IsSentinel(-s)&&!R.IsSentinel(BitConverter.Int64BitsToDouble(R.SentinelBits^1)),"one bit away is not the sentinel");
        Check(!R.TheirsWritten(s,s)&&R.TheirsWritten(1,s)&&R.TheirsWritten(s,1)&&R.TheirsWritten(0,0),"written when either coordinate left the sentinel");
        Check(R.MarkerAgrees(false,0,0,false,s,s)&&R.MarkerAgrees(true,3,4,true,3,4),"agree: neither / both with same values");
        Check(!R.MarkerAgrees(true,3,4,false,s,s)&&!R.MarkerAgrees(false,3,4,true,3,4),"disagree: only one wrote");
        Check(!R.MarkerAgrees(true,3,4,true,3,5)&&!R.MarkerAgrees(true,3,4,true,2,4),"disagree: x or y differs");
        Check(!R.MarkerAgrees(true,0.0,0,true,-0.0,0)&&!R.MarkerAgrees(true,1,0.0,true,1,-0.0),"bit for bit (+0 vs -0)");
        Check(R.SameBits(double.NaN,double.NaN)&&!R.SameBits(0.0,-0.0),"same bits");
        Check(R.ShadowAgrees(true,true,true,false),"all good");
        Check(!R.ShadowAgrees(false,true,true,false)&&!R.ShadowAgrees(true,false,true,false)&&!R.ShadowAgrees(true,true,false,false)&&!R.ShadowAgrees(true,true,true,true),"any failure fails the frame");
    }

    // ---------------------------------------------------------------- ShadowFrame mechanics
    static void ShadowFrames()
    {
        var a=new Mk(5,6);var b=new Mk(7,8);
        var f=new R.ShadowFrame<Mk>();f.Begin();f.Add(a,a.X,a.Y);f.Add(b,b.X,b.Y);f.Add(a,a.X,a.Y);f.Add(null,0,0);
        Check(f.Count==2&&f.Find(a)==0&&f.Find(b)==1,"snapshot once per marker object, null skipped");
        var plan=new R.PlanBuffer<Mk>();plan.M[0]=a;plan.X[0]=1;plan.Y[0]=2;plan.M[1]=a;plan.X[1]=3;plan.Y[1]=4;plan.Count=2;
        Check(f.Mine(plan)&&f.MineW[0]&&f.MineX[0]==3&&f.MineY[0]==4&&!f.MineW[1],"mine: plan in order, last write wins");
        var acc=new Acc();f.Arm(ref acc);
        Check(R.IsSentinel(a.X)&&R.IsSentinel(a.Y)&&R.IsSentinel(b.X)&&R.IsSentinel(b.Y)&&f.Armed,"armed: every marker holds the sentinel");
        a.X=3;a.Y=4;                                                    // the release writes a only
        Check(f.Settle(ref acc,out int theirs)&&theirs==1,"settle: agree, one marker written by the release");
        Check(a.X==3&&a.Y==4&&b.X==7&&b.Y==8&&!f.Armed,"settle: release's values stay, the unwritten marker gets its old values");
        b.X=R.Sentinel;f.Restore(ref acc);Check(R.IsSentinel(b.X),"restore does nothing once settled");
        b.X=7;
        // the release writes x and then throws before y: y gets its old value, x stays
        f.Begin();f.Add(a,a.X,a.Y);f.Arm(ref acc);a.X=11;
        Check(!f.Settle(ref acc,out theirs)&&theirs==1&&a.X==11&&a.Y==4,"partial write: per-coordinate restore, and a mismatch");
        // safety net: armed, then the compare never ran
        f.Begin();f.Add(a,a.X,a.Y);f.Add(b,b.X,b.Y);f.Arm(ref acc);a.Y=99;f.Restore(ref acc);
        Check(a.X==11&&a.Y==99&&b.X==7&&b.Y==8&&!f.Armed,"restore puts back only coordinates still holding the sentinel");
        // mine writes, release does not
        f.Begin();f.Add(a,a.X,a.Y);var p2=new R.PlanBuffer<Mk>();p2.M[0]=a;p2.X[0]=1;p2.Y[0]=1;p2.Count=1;f.Mine(p2);f.Arm(ref acc);
        Check(!f.Settle(ref acc,out theirs)&&theirs==0&&a.X==11&&a.Y==99,"only mine wrote: mismatch, final = release's (unchanged)");
        // plan marker missing from the snapshot
        f.Begin();f.Add(b,b.X,b.Y);Check(!f.Mine(p2),"plan names a marker outside the snapshot");
        f.Clear();Check(f.Count==0&&f.Snap[0]==null&&!f.Armed,"clear drops references");
        var many=new R.ShadowFrame<Mk>();for(int i=0;i<20;i++)many.Add(new Mk(i,i),i,i);Check(many.Count==20&&many.PreX[19]==19,"snapshot grows");
    }

    // ---------------------------------------------------------------- the shipped loop frame (MinimapState) on the model
    // A state past every warm-up (loop frame 10000 is no multiple of 256): only COOP_OPT_SHADOW=all makes a shadow frame.
    static R.MinimapState<Mk> Settled(R.Memo memo,bool king)
    {
        var st=new R.MinimapState<Mk>{Memo=memo,LoopFrames=10000};
        st.Sampler.NegShadows=R.RouteWarm;st.Sampler.KingBefore=king;
        return st;
    }
    static R.LoopResult RunFrame(R.MinimapState<Mk> st,bool king,K[] a,long id,long version,bool usable,bool all,World w,RelLog log,out int writes,
        bool lie=false,bool hide=false,int sentinelThrows=0,bool timed=false)
    {
        var t=new Trackers{A=a,Lie=lie};var s=new Src{W=w,HideFromSnapshot=hide};var acc=new Acc{SentinelThrows=sentinelThrows};
        var rel=new Rel{W=w,King=king,A=a,Log=log};
        writes=0;
        var r=st.Run(king,a.Length,id,version,usable,all,timed,ref t,ref s,ref acc,ref rel);
        writes=acc.Writes;
        return r;
    }
    static void Releases()
    {
        var w=MakeWorld(1,1,1,false);var log=new RelLog();var rel=new Rel{W=w,King=true,A=new[]{K.King},Log=log};
        Check(!R.InRelease,"no release body running");
        Check(R.RunRelease(ref rel)==null&&log.Runs==1&&log.FlagInside&&!R.InRelease,"release body: once, with the bypass flag set, flag cleared afterwards");
        var log2=new RelLog();var bad=new Rel{W=w,King=true,A=new[]{K.King,K.Bad},Log=log2};
        var e=R.RunRelease(ref bad);
        Check(e is InvalidOperationException&&log2.Runs==1&&log2.FlagInside&&!R.InRelease,"a throwing release body: its exception is returned, the flag cleared");
    }
    static void Observing()
    {
        var st=new R.MinimapState<Mk>();
        Check(!st.Observe(5,3,9,out long f1)&&f1==1,"first loop frame: nothing to compare with");
        Check(st.Observe(5,4,9,out long f2)&&f2==2,"same array grew without a bump: a push the counter did not see");
        Check(!st.Observe(5,5,10,out _),"grew with a bump");
        Check(!st.Observe(5,5,10,out _)&&!st.Observe(5,4,10,out _),"same length, shorter");
        Check(st.Observe(5,6,10,out _),"compared with the previous loop frame");
        Check(!st.Observe(6,9,10,out long f7)&&f7==7,"another array");
        Check(st.LoopFrames==7&&st.LastId==6&&st.LastLength==9&&st.LastVersion==10,"loop frames counted, the last frame kept");
    }
    static void LoopFrames()
    {
        long cases=0,bad=0,caught=0,negPlain=0,plainWrites=0;
        foreach(var a in Arrays(4,K.Null,K.King,K.Other))
        foreach(bool king in new[]{true,false})
        foreach(bool usable in new[]{true,false})
        {
            int n=a.Length;bool truth=king&&HasKing(a);
            var starts=new List<R.Memo>{R.Memo.Empty};
            for(int j=0;j<=n;j++)starts.Add(new R.Memo{Index=j});
            starts.Add(new R.Memo{Index=-1,NegValid=true,NegId=7,NegLength=n,NegVersion=3});     // stale when the array holds a king tracker
            starts.Add(new R.Memo{Index=-1,NegValid=true,NegId=8,NegLength=n,NegVersion=3});     // memo of another array
            foreach(var m0 in starts)
            foreach(var w0 in Worlds())
            {
                var want=w0.Clone();Release(true,king,a,want);
                bool stale=m0.NegValid&&m0.NegId==7&&truth&&usable;
                // plain frame: the fast path alone, the release body does not run
                if(!stale)
                {
                    var w=w0.Clone();var st=Settled(m0,king);var log=new RelLog();
                    var r=RunFrame(st,king,a,7,3,usable,false,w,log,out int writes);
                    cases++;
                    if(r.Shadowed||log.Runs!=0||R.InRelease||w.State()!=want.State()||r.Any!=truth||r.Writes*2!=writes||st.Plan.Count!=0||st.Plan.M[0]!=null)bad++;
                    if(r.Route==R.Route.NegativeMemo)negPlain++;
                    plainWrites+=r.Writes;
                }
                // shadow frame (COOP_OPT_SHADOW=all): the release body once, compared, the frame ends in its state
                {
                    var w=w0.Clone();var st=Settled(m0,king);var log=new RelLog();
                    var r=RunFrame(st,king,a,7,3,usable,true,w,log,out _);
                    cases++;
                    bool right=r.Any==truth;
                    if(!r.Shadowed||log.Runs!=1||!log.FlagInside||R.InRelease||w.State()!=want.State()||w.AnySentinel()||r.ShadowOk!=right||r.ReleaseError!=null
                       ||st.Plan.Count!=0||st.Plan.M[0]!=null||st.Frame.Count!=0||st.Frame.Snap[0]!=null||st.Frame.Armed)bad++;
                    if(stale==right)bad++;
                    if(!right)caught++;
                }
            }
        }
        Check(bad==0,"loop frames: the plain path leaves the release's markers without running it; a shadow frame runs it once, agrees exactly when the decision is right, and ends in its state ("+cases+" cases, "+bad+" bad)");
        Check(caught>0&&negPlain>0&&plainWrites>0,"exercised: stale memos caught ("+caught+"), negative memo on the plain path ("+negPlain+"), plain writes ("+plainWrites+")");
        // a decision that says yes where the release writes nothing (the trackers adapter takes every tracker for a king
        // tracker, the fresh scan too): caught whenever a marker can tell, and the frame still ends in the release's state
        long lieBad=0,lieCaught=0;
        foreach(var a in Arrays(3,K.Null,K.King,K.Other))
        foreach(var w0 in Worlds())
        {
            var want=w0.Clone();Release(true,true,a,want);
            var w=w0.Clone();var st=Settled(R.Memo.Empty,true);var log=new RelLog();
            var r=RunFrame(st,true,a,7,3,true,true,w,log,out _,lie:true);
            bool expectOk=!r.Any||HasKing(a)||!w0.AnyPair();
            if(w.State()!=want.State()||w.AnySentinel()||r.ShadowOk!=expectOk||log.Runs!=1||!r.FlagOk)lieBad++;
            if(!expectOk)lieCaught++;
        }
        Check(lieBad==0&&lieCaught>0,"a wrong yes: the markers catch it, the frame ends in the release's state ("+lieCaught+" caught, "+lieBad+" bad)");
        // a planned marker outside the snapshot
        var wh=MakeWorld(2,3,3,false);var wantH=wh.Clone();Release(true,true,new[]{K.King},wantH);
        var rh=RunFrame(Settled(R.Memo.Empty,true),true,new[]{K.King},7,3,true,true,wh,new RelLog(),out _,hide:true);
        Check(!rh.Covered&&rh.MarkersOk&&!rh.ShadowOk&&wh.State()==wantH.State(),"a planned marker outside the snapshot fails the frame");
        // the release body throws part way (a king tracker writes, then the DLR cast fails)
        var wt=MakeWorld(2,3,3,false);var wantT=wt.Clone();var a2=new[]{K.King,K.Bad};var exPlain=Release(true,true,a2,wantT);
        var logT=new RelLog();var rt=RunFrame(Settled(R.Memo.Empty,true),true,a2,7,3,true,true,wt,logT,out _);
        Check(rt.Shadowed&&rt.ReleaseError is InvalidOperationException&&exPlain!=null&&rt.FlagOk&&rt.MarkersOk&&!rt.ShadowOk&&wt.State()==wantT.State()&&!wt.AnySentinel()&&!R.InRelease,
            "release throws in a shadow frame: mismatch, its exception returned, its partial writes kept, no sentinel left");
        // a stale negative memo where no marker can tell: the fresh scan still catches it
        var lone=MakeWorld(1,0,1,false);
        var rl=RunFrame(Settled(new R.Memo{Index=-1,NegValid=true,NegId=7,NegLength=1,NegVersion=3},true),true,new[]{K.King},7,3,true,true,lone,new RelLog(),out _);
        Check(rl.Route==R.Route.NegativeMemo&&!rl.Any&&rl.Full&&rl.FullIndex==0&&!rl.FlagOk&&rl.MarkersOk&&!rl.ShadowOk&&!lone.AnySentinel(),"no observable pair: the fresh scan still catches a stale negative memo");
        // timed frames give the same results
        var wx=MakeWorld(2,3,3,false);var wantX=wx.Clone();Release(true,true,new[]{K.Other,K.King},wantX);
        var rx=RunFrame(Settled(R.Memo.Empty,true),true,new[]{K.Other,K.King},7,3,true,true,wx,new RelLog(),out _,timed:true);
        var wy=MakeWorld(2,3,3,false);
        var ry=RunFrame(Settled(R.Memo.Empty,true),true,new[]{K.Other,K.King},7,3,true,false,wy,new RelLog(),out _,timed:true);
        Check(rx.ShadowOk&&rx.MineTicks>=0&&rx.ReleaseTicks>=0&&wx.State()==wantX.State()&&!ry.Shadowed&&ry.Writes==2&&wy.State()==wantX.State(),"timed shadow and plain frames");
    }
    static void LoopFaults()
    {
        // a fault after orig: nothing of the fast path's state is kept, the release body runs once (bypass flag set),
        // the frame has the release's result
        var w=MakeWorld(3,5,15,false);var want=w.Clone();Release(true,true,new[]{K.King},want);
        var st=new R.MinimapState<Mk>{Memo=new R.Memo{Index=0,NegValid=true,NegId=1,NegLength=1,NegVersion=1}};
        var s=new Src{W=w};st.Plan.Build(ref s);st.Frame.Add(w.Markers[0],1,2);      // left behind by a throw half way
        var log=new RelLog();var rel=new Rel{W=w,King=true,A=new[]{K.King},Log=log};
        var err=st.Fault(ref rel,out var action);
        Check(err==null&&action==R.FaultAction.SwitchOff,"fallback, release body ran clean: switch off, nothing rethrown");
        Check(log.Runs==1&&log.FlagInside&&!R.InRelease,"fallback: release body once, with the bypass flag, cleared afterwards");
        Check(st.Memo.Index==-1&&!st.Memo.NegValid,"fallback: memo emptied");
        Check(st.Plan.Count==0&&st.Plan.M[0]==null&&st.Frame.Count==0&&st.Frame.Snap[0]==null,"fallback: no plan or snapshot references kept");
        Check(w.State()==want.State(),"fallback: the frame has the release's result");
        var log2=new RelLog();var rel2=new Rel{W=w.Clone(),King=true,A=new[]{K.King,K.Bad},Log=log2};
        var err2=st.Fault(ref rel2,out var action2);
        Check(err2 is InvalidOperationException&&action2==R.FaultAction.Rethrow&&log2.Runs==1&&!R.InRelease,"fallback, the release body throws too: its exception goes on");
        // a throw while comparing (after the release body ran): the safety net, then the fallback
        var ws=MakeWorld(3,5,15,false);var wantS=ws.Clone();Release(true,true,new[]{K.King},wantS);
        var sts=Settled(R.Memo.Empty,true);var logS=new RelLog();Exception thrown=null;
        try{RunFrame(sts,true,new[]{K.King},7,3,true,true,ws,logS,out _,sentinelThrows:1);}catch(Exception x){thrown=x;}
        Check(thrown is AccessFault&&logS.Runs==1&&!ws.AnySentinel()&&!sts.Frame.Armed&&sts.Frame.Count==0&&sts.Plan.Count==0&&!R.InRelease,
            "a throw while comparing: the safety net leaves no sentinel, no references, no flag");
        var relS=new Rel{W=ws,King=true,A=new[]{K.King},Log=logS};
        Check(sts.Fault(ref relS,out var actS)==null&&actS==R.FaultAction.SwitchOff&&logS.Runs==2&&ws.State()==wantS.State(),"then the fallback: the frame ends in the release's state");
        // a throw in the decision (before any plan or snapshot)
        var wd=MakeWorld(2,3,3,false);var wantD=wd.Clone();var ad=new[]{K.Bad,K.King};var exD=Release(true,true,ad,wantD);
        var std=Settled(R.Memo.Empty,true);var logD=new RelLog();Exception thrownD=null;
        try{RunFrame(std,true,ad,7,3,true,false,wd,logD,out _);}catch(Exception x){thrownD=x;}
        var relD=new Rel{W=wd,King=true,A=ad,Log=logD};
        var errD=std.Fault(ref relD,out var actD);
        Check(thrownD is InvalidCastException&&exD!=null&&logD.Runs==1&&errD is InvalidOperationException&&actD==R.FaultAction.Rethrow&&wd.State()==wantD.State(),
            "a throw in the decision: the release body runs instead, its own exception goes on");
    }

    // The reviewer's case: long after every warm-up, a new negative memo; within its first 64 uses the array changes
    // without a key change (a push the counter did not see, hidden by a splice): that frame is compared and caught.
    // The same after a king null -> non-null transition, with the memo's first 64 uses long gone.
    static R.LoopResult Step(R.MinimapState<Mk> st,bool king,K[] a,long id,long version,World w)
    {
        st.Observe(id,a.Length,version,out _);
        return RunFrame(st,king,a,id,version,true,false,w,new RelLog(),out _);
    }
    static void StaleAfterWarmup()
    {
        var st=Settled(R.Memo.Empty,true);st.LoopFrames=4200;            // loop frames 4201.. hold no multiple of 256 below 4352
        var w=MakeWorld(1,1,1,false);var a=new[]{K.Other,K.Other};
        var r=Step(st,true,a,1,1,w);
        Check(r.Route==R.Route.ScanNone&&!r.Shadowed&&st.Memo.NegValid,"no king tracker: a negative memo is stored");
        bool compared=true,agreed=true;
        for(int i=0;i<10;i++){r=Step(st,true,a,1,1,w);compared&=r.Shadowed&&r.Route==R.Route.NegativeMemo;agreed&=r.ShadowOk;}
        Check(compared&&agreed,"its first uses are compared and agree");
        a[1]=K.King;                                                        // same id, length and version
        var want=w.Clone();Release(true,true,a,want);
        r=Step(st,true,a,1,1,w);
        Check(r.Route==R.Route.NegativeMemo&&r.Shadowed&&!r.ShadowOk&&!r.FlagOk&&w.State()==want.State(),"a stale negative memo within its first 64 uses: compared, caught, the frame ends in the release's state");
        var s2=Settled(R.Memo.Empty,true);s2.LoopFrames=4200;
        var w2=MakeWorld(1,1,1,false);var b=new[]{K.Other,K.Other};
        Step(s2,true,b,1,1,w2);
        for(int i=0;i<70;i++)Step(s2,true,b,1,1,w2);
        r=Step(s2,true,b,1,1,w2);
        Check(r.Route==R.Route.NegativeMemo&&!r.Shadowed,"past the memo's first 64 uses: not compared");
        for(int i=0;i<3;i++)Step(s2,false,b,1,1,w2);                       // the king client is gone for a while
        b[1]=K.King;var want2=w2.Clone();Release(true,true,b,want2);
        r=Step(s2,true,b,1,1,w2);
        Check(r.Route==R.Route.NegativeMemo&&r.Shadowed&&!r.ShadowOk&&w2.State()==want2.State(),"king back after a pause: the memo's next uses are compared, a stale one is caught");
    }

    // ---------------------------------------------------------------- faults, guards, patches, pins, counters
    static void Faults()
    {
        Check(R.AfterFault(false)==R.FaultAction.SwitchOff,"fast path faulted, release body ran clean: switch off");
        Check(R.AfterFault(true)==R.FaultAction.Rethrow,"both threw: the release's exception goes on");
    }
    static void Guards()
    {
        Check(R.TrackFunction==3307&&R.PostUpdateFunction==3327,"HL function indexes of MiniMap.track / postUpdate");
        Check(R.TrackHandlerSole(1,true,3307),"one handler, the mod's, on f@3307");
        Check(!R.TrackHandlerSole(2,true,3307)&&!R.TrackHandlerSole(0,true,3307)&&!R.TrackHandlerSole(1,false,3307)&&!R.TrackHandlerSole(1,true,3327),"other counts, owners or functions refused");
        Check(R.GuardDue(1)&&!R.GuardDue(2)&&!R.GuardDue(1023)&&R.GuardDue(1024)&&R.GuardDue(2048)&&!R.GuardDue(1025)&&!R.GuardDue(0),"guard: first loop frame, then every 1024th");
        Check(R.PushWithoutBump(5,3,9,5,4,9),"same array grew, counter stood still: a push was not seen");
        Check(!R.PushWithoutBump(5,3,9,5,4,10)&&!R.PushWithoutBump(5,3,9,6,4,9)&&!R.PushWithoutBump(5,3,9,5,3,9)&&!R.PushWithoutBump(5,3,9,5,2,9)&&!R.PushWithoutBump(0,3,9,0,4,9),"bumped, other array, same or shorter length, no previous frame: fine");
        // a sequence of legal operations never trips it
        var rnd=new Random(7);long id=11,ver=0,lastId=0,lastVer=0;int len=0,lastLen=0;bool tripped=false;
        for(int f=0;f<20000;f++)
        {
            int op=rnd.Next(10);
            if(op<4){ver++;len++;}else if(op<7&&len>0)len--;else if(op==7){id++;len=0;}
            if(R.PushWithoutBump(lastId,lastLen,lastVer,id,len,ver))tripped=true;
            lastId=id;lastLen=len;lastVer=ver;
        }
        Check(!tripped,"legal track / removal / new-array sequences never look like an unseen push");
    }
    static void Shapes()
    {
        // real bodies from the generated GameProxy (round2\minimap\hl\gameproxy-il.txt; tokens are placeholders)
        byte[] getter={0x02,0x72,1,0,0,0x70,0x7F,2,0,0,0x04,0x28,3,0,0,0x2B,0x2A};
        byte[] setter={0x02,0x03,0x72,1,0,0,0x70,0x7F,2,0,0,0x04,0x28,3,0,0,0x2B,0x2A};
        byte[] global={0x20,0xF0,0x03,0,0,0x7F,2,0,0,0x04,0x28,3,0,0,0x0A,0x2A};
        byte[] king={0x20,0x3C,0x0B,0,0,0x7F,2,0,0,0x04,0x28,3,0,0,0x0A,0x2A};
        byte[] getDyn={0x20,71,0,0,0,0x7F,2,0,0,0x04,0x28};
        byte[] addTrack={0x20,0xEB,0x0C,0,0,0x02,0x28,1,0,0,0x0A,0x2A};
        Check(R.FieldGetterShape(getter)&&!R.FieldGetterShape(setter)&&!R.FieldGetterShape(null),"field getter shape");
        Check(R.FieldSetterShape(setter)&&!R.FieldSetterShape(getter)&&!R.FieldSetterShape(null),"field setter shape");
        Check(R.GlobalGetterShape(global,R.StdGlobal)&&!R.GlobalGetterShape(global,R.KingSkinGlobal)&&R.GlobalGetterShape(king,R.KingSkinGlobal),"global getter shape and index (Std 1008, KingSkin 2876)");
        Check(R.StartsWithFunction(getDyn,R.ArrayObjGetDyn)&&!R.StartsWithFunction(getDyn,25)&&R.StartsWithFunction(addTrack,R.TrackFunction)&&!R.StartsWithFunction(addTrack,R.PostUpdateFunction),"function index at the start (ArrayObj.getDyn f@71, add_track f@3307)");
        Check(R.Int32At(new byte[]{0x78,0x56,0x34,0x12},0)==0x12345678,"little endian int");
        var bad=(byte[])getter.Clone();bad[16]=0x00;Check(!R.FieldGetterShape(bad),"getter without ret");
        var longer=new byte[18];Array.Copy(getter,longer,17);longer[17]=0x2A;Check(!R.FieldGetterShape(longer),"getter with more code after the ret");
        Check(!R.StartsWithFunction(new byte[]{0x00,71,0,0,0},R.ArrayObjGetDyn)&&!R.StartsWithFunction(new byte[]{0x20,71,0,0},R.ArrayObjGetDyn),"function index needs the ldc.i4 opcode and a whole operand");
        var bad2=(byte[])setter.Clone();bad2[1]=0x02;Check(!R.FieldSetterShape(bad2),"setter without ldarg.1");
        Check(R.GetterStringAt==2&&R.SetterStringAt==3&&R.GetterHelperAt==12&&R.SetterHelperAt==13,"operand positions");
    }
    // ---------------------------------------------------------------- emitted stubs on a model of orig_postUpdate
    public sealed class ModelSelf{public int Seen;}
    public delegate void ModelOrig(ModelSelf self);
    public delegate int WrongOrig(ModelSelf self);
    public sealed class ModelReveal
    {
        public static int BodyRuns;public static ModelOrig LastOrig;
        // stands for Hook_MiniMap_postUpdate(orig, self): its first statement is orig.Invoke(self)
        public void Hook(ModelOrig orig,ModelSelf self){BodyRuns++;LastOrig=orig;orig.Invoke(self);}
        public void Wrong(ModelSelf self,ModelOrig orig){}
        public void Inst(ModelSelf self){}
    }
    static int _origCalls;
    static void CountingOrig(ModelSelf s){_origCalls++;if(s!=null)s.Seen++;}
    static void ModelNoop(ModelSelf s){}
    static void Stubs()
    {
        var invoke=R.Invoker<ModelSelf>(typeof(ModelOrig));
        var self=new ModelSelf();_origCalls=0;
        invoke(new ModelOrig(CountingOrig),self);
        Check(_origCalls==1&&self.Seen==1,"invoker: orig.Invoke(self) once");
        bool nre=false;try{invoke(null,self);}catch(NullReferenceException){nre=true;}
        Check(nre,"invoker: a null orig throws NullReferenceException, as callvirt Invoke in the release");
        bool cast=false;try{invoke(new object(),self);}catch(InvalidCastException){cast=true;}
        Check(cast,"invoker: castclass to the orig type");
        var noopMethod=typeof(OptMinimapChecks).GetMethod(nameof(ModelNoop),System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic);
        var noop=R.Noop<ModelSelf>(typeof(ModelOrig),noopMethod);
        Check(noop is ModelOrig,"no-op orig has the orig delegate type");
        var body=R.BodyCaller<ModelReveal,ModelSelf>(typeof(ModelReveal).GetMethod(nameof(ModelReveal.Hook)),typeof(ModelOrig));
        ModelReveal.BodyRuns=0;_origCalls=0;var s2=new ModelSelf();
        body(new ModelReveal(),noop,s2);
        Check(ModelReveal.BodyRuns==1&&ReferenceEquals(ModelReveal.LastOrig,noop)&&_origCalls==0&&s2.Seen==0,"body caller: runs the handler with the no-op orig (the real orig is not called)");
        bool threw=false;try{body(null,noop,s2);}catch(NullReferenceException){threw=true;}
        Check(threw,"body caller: callvirt (null instance throws)");
        bool r1=false,r2=false,r3=false,r4=false;
        try{R.Invoker<ModelSelf>(typeof(WrongOrig));}catch(InvalidOperationException){r1=true;}
        try{R.Invoker<ModelSelf>(typeof(string));}catch(InvalidOperationException){r2=true;}
        try{R.BodyCaller<ModelReveal,ModelSelf>(typeof(ModelReveal).GetMethod(nameof(ModelReveal.Wrong)),typeof(ModelOrig));}catch(InvalidOperationException){r3=true;}
        try{R.Noop<ModelSelf>(typeof(ModelOrig),typeof(OptMinimapChecks).GetMethod(nameof(Stubs),System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic));}catch(InvalidOperationException){r4=true;}
        bool r5=false;try{R.Noop<ModelSelf>(typeof(ModelOrig),typeof(ModelReveal).GetMethod(nameof(ModelReveal.Inst)));}catch(InvalidOperationException){r5=true;}
        Check(r1&&r2&&r3&&r4&&r5,"stubs refuse other shapes (return type, non-delegate, parameter order, no-op signature, instance no-op)");
    }

    static void Patches()
    {
        const string own="CoopOpt.Minimap.20261111";
        Check(R.OnlyOwner(null,own)&&R.OnlyOwner(new string[0],own)&&R.OnlyOwner(new[]{own,own},own),"only ours");
        Check(!R.OnlyOwner(new[]{own,"x"},own)&&!R.OnlyOwner(new[]{"x"},own),"a foreign owner is refused");
        Check(R.ExactlyOnce(1,0,0,0)&&!R.ExactlyOnce(2,0,0,0)&&!R.ExactlyOnce(0,0,0,0)&&!R.ExactlyOnce(1,1,0,0)&&!R.ExactlyOnce(1,0,1,0)&&!R.ExactlyOnce(1,0,0,1),"exactly one prefix of ours, nothing else");
    }
    static void Pins()
    {
        // M1 B11-pre (derived copy): the five checks of the deleted ModPins table and TryPin are removed with them (parts/20-Opt/OptMinimapRules.cs; the four bodies are replica rows of build/legacy-pins.tsv); Sha256, PinMatches and IsPinText keep their checks below.
        var data=new byte[]{1,2,3};string h=R.Sha256(data);
        Check(R.PinMatches(data,3,h)&&!R.PinMatches(data,4,h)&&!R.PinMatches(null,3,h)&&!R.PinMatches(data,3,h.ToLowerInvariant()),"pin match: length, hash, case");
        Check(R.IsPinText(h)&&!R.IsPinText(h.ToLowerInvariant())&&!R.IsPinText(h.Substring(1))&&!R.IsPinText(null),"pin text");
    }
    static void Counters()
    {
        var c=new R.CounterSet("a","b");c.V[0]=5;
        Check(c.Deltas()=="a=5 b=0","first window");
        c.V[0]=7;c.V[1]=2;Check(c.Deltas()=="a=2 b=2","second window: changes only");
        c.V[1]=10;Check(c.Delta(1)==8&&c.Delta(1)==0&&c.Total(1)==10,"single delta");
        Check(R.PerCall(10,4,2)==5&&R.PerCall(10,0,2)==0,"per call");
        Check(R.Due(5,5)&&R.Due(10,5)&&!R.Due(4,5)&&!R.Due(0,5)&&R.Due(2,2)&&!R.Due(3,2),"timer periods");
        Check(R.StatsPeriodSeconds==5&&R.VerifyPeriodSeconds==2&&R.QuietHintSeconds==180,"stats every 5 s, checks every 2 s, hint at 3 min");
    }
}
