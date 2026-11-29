using System;
using System.Globalization;

// Managed checks of LobbyColorRules (Test-Managed.ps1 -Only LobbyColor). Returns the number of failures.
public static class LobbyColorChecks
{
    static int _failures;
    static void Check(bool ok,string what){if(!ok){_failures++;Console.WriteLine("  FAIL: "+what);}}
    const string N="0123456789abcdef0123456789abcdef",N2="fedcba9876543210fedcba9876543210";

    public static int Run()
    {
        _failures=0;
        Capability();Messages();Host();HostPeer();Client();ClientLink();Reconnect();Persistence();Render();
        return _failures;
    }

    // Soft capability: our lines must be ignored by a peer without the part (release HandleLine falls through to
    // TryParsePositionLine, which needs an int first field, IL 8484-8496, then returns true, IL 14204-14205) and must
    // never look like a line the base or CSF handles.
    static void Capability()
    {
        string hi=LobbyColorRules.Hi(N);
        Check(hi=="CPCOL1|HI|1|"+N+"\n","HI format");
        Check(LobbyColorRules.TryParse(hi,out var m)&&m.Kind==LobbyColorRules.Kind.Hi&&m.Nonce==N,"HI round trip");
        var t=LobbyColorRules.NewTable();t[1]=0;
        foreach(var line in new[]{hi,LobbyColorRules.Req(1,0,N),LobbyColorRules.Set(1,t,0,N)})
        {
            var first=line.Split('|')[0];
            Check(!int.TryParse(first,NumberStyles.Integer,CultureInfo.InvariantCulture,out _),"first field is not a number (no position line): "+line.Trim());
            foreach(var tag in new[]{"ID|","WELCOME","HELLO","PING","KICK","BYE","CSF","MOB","ATK|"})
                Check(!line.StartsWith(tag,StringComparison.OrdinalIgnoreCase),"not a base or CSF tag "+tag+": "+line.Trim());
            Check(line.StartsWith(LobbyColorRules.Tag,StringComparison.Ordinal)&&line.EndsWith("\n",StringComparison.Ordinal)&&line.IndexOf('\n')==line.Length-1,"one tagged line: "+line.Trim());
        }
        string[] bad={"CPCOL1|HI|2|"+N,"CPCOL1|HI|1","CPCOL1|HI|1|"+N+"|x","CPCOL1|HI|1|"+N.ToUpperInvariant(),"CPCOL1|HI||"+N,"CPCOL1|HI|01|"+N,"CPCOL1|HI|1|0123"};
        foreach(var s in bad)Check(!LobbyColorRules.TryParse(s,out _),"rejects: "+s);
    }

    static void Messages()
    {
        var t=LobbyColorRules.NewTable();t[1]=0;t[2]=3;
        string set=LobbyColorRules.Set(7,t,2,N);
        Check(set=="CPCOL1|SET|7|1=0,2=3|2|"+N+"\n","SET format");
        Check(LobbyColorRules.TryParse(set,out var m)&&m.Kind==LobbyColorRules.Kind.Set&&m.Number==7&&m.Ack==2&&m.Nonce==N&&m.Table[1]==0&&m.Table[2]==3&&m.Table[3]==-1,"SET round trip");
        string req=LobbyColorRules.Req(3,5,N);
        Check(req=="CPCOL1|REQ|3|5|"+N+"\n","REQ format");
        Check(LobbyColorRules.TryParse(req,out m)&&m.Kind==LobbyColorRules.Kind.Req&&m.Number==3&&m.Index==5&&m.Nonce==N,"REQ round trip");
        Check(LobbyColorRules.TryParse("CPCOL1|REQ|3|5|"+N+"\r",out _),"trailing CR accepted");
        // rejects
        string[] bad={
            "CPCOL1|REQ|0|1|"+N,"CPCOL1|REQ|-1|1|"+N,"CPCOL1|REQ|+1|1|"+N,"CPCOL1|REQ|1|6|"+N,"CPCOL1|REQ|1|1|"+N.ToUpperInvariant(),
            "CPCOL1|REQ|1|1|"+N+"|x","CPCOL1|REQ|1|1","CPCOL1|REQ|1 |1|"+N,"CPCOL1|REQ|1234567890|1|"+N,
            "CPCOL1|SET|1|1=0,1=2|0|"+N,"CPCOL1|SET|1|1=0,2=0|0|"+N,"CPCOL1|SET|1|5=0|0|"+N,"CPCOL1|SET|1|0=0|0|"+N,
            "CPCOL1|SET|1||0|"+N,"CPCOL1|SET|0|1=0|0|"+N,"CPCOL1|SET|1|1=0|-1|"+N,"CPCOL1|SET|1|1=x|0|"+N,"CPCOL1|SET|1|=0|0|"+N,
            "CPCOL1|SET|1|1=0|0","CPCOL1|DENY|1|1|"+N,"CPCOL1|","CPCOL1","cpcol1|REQ|1|1|"+N,"HELLO|19|0.8.91",null,
            "CPCOL1|SET|1|1=0|0|"+N+new string(' ',300),
        };
        foreach(var s in bad)Check(!LobbyColorRules.TryParse(s,out _),"rejects: "+(s??"null"));
        Check(LobbyColorRules.IsNonce(LobbyColorRules.NewNonce()),"new nonce is valid");
        Check(LobbyColorRules.NewNonce()!=LobbyColorRules.NewNonce(),"nonces differ");
        Check(!LobbyColorRules.IsNonce("0123"),"short nonce");
        // the whole SET for 4 ids stays far below the line cap
        var full=LobbyColorRules.NewTable();for(int id=1;id<=4;id++)full[id]=id;
        Check(LobbyColorRules.Set(999999999,full,999999999,N).Length<LobbyColorRules.MaxLine,"max SET under the cap");
        // a table without valid rows still formats (host always has its own row in practice)
        Check(!LobbyColorRules.TryParse(LobbyColorRules.Set(1,LobbyColorRules.NewTable(),0,N),out _),"empty table is rejected on receive");
    }

    static void Host()
    {
        var t=LobbyColorRules.NewTable();
        t[1]=LobbyColorRules.HostColor(-1,0);Check(t[1]==0,"host default without a pick");
        Check(LobbyColorRules.HostColor(4,0)==4,"host saved pick");
        Check(LobbyColorRules.HostColor(9,0)==0,"invalid saved pick falls back");
        // join: client default free
        Check(LobbyColorRules.JoinColor(t,2,1)==1,"join gets the client default");
        // clash at connect: host saved Ice (=client default) -> client gets the first free (Ember)
        var c=LobbyColorRules.NewTable();c[1]=1;
        Check(LobbyColorRules.JoinColor(c,2,1)==0,"clash at connect: host keeps, client gets next free");
        c[1]=0;c[3]=1;Check(LobbyColorRules.JoinColor(c,2,1)==2,"skips every taken colour");
        var full=LobbyColorRules.NewTable();full[1]=0;full[2]=1;full[3]=2;
        Check(LobbyColorRules.JoinColor(full,4,1)==3,"first free in palette order when the wish is taken");
        full[4]=3;Check(LobbyColorRules.JoinColor(full,4,1)==3,"the joining id's own row does not count as taken");
        // grant / deny
        t[2]=1;
        Check(LobbyColorRules.TryGrant(t,2,3)&&t[2]==3,"free colour granted");
        Check(!LobbyColorRules.TryGrant(t,2,0)&&t[2]==3,"host's colour denied, row unchanged");
        Check(LobbyColorRules.TryGrant(t,2,3)&&t[2]==3,"own colour again is a grant");
        Check(!LobbyColorRules.TryGrant(t,1,3)&&t[1]==0,"host pick of the client's colour denied");
        Check(LobbyColorRules.TryGrant(t,1,5)&&t[1]==5,"host pick of a free colour");
        Check(!LobbyColorRules.TryGrant(t,0,2)&&!LobbyColorRules.TryGrant(t,5,2)&&!LobbyColorRules.TryGrant(t,2,6)&&!LobbyColorRules.TryGrant(t,2,-1),"bad id or colour denied");
        // race: client asks for the colour the host just took -> denied
        var r=LobbyColorRules.NewTable();r[1]=0;r[2]=1;
        LobbyColorRules.TryGrant(r,1,4);
        Check(!LobbyColorRules.TryGrant(r,2,4)&&r[2]==1,"first one wins");
        // holder for the "taken" notice
        Check(LobbyColorRules.Holder(r,4,2)==1,"holder of a taken colour is named");
        Check(LobbyColorRules.Holder(r,3,2)==-1,"no holder: denial for another reason gets no name");
        Check(LobbyColorRules.Holder(r,1,2)==-1,"own row is not a holder (no 'taken by Player 2' for the requester)");
        Check(LobbyColorRules.Holder(r,-1,2)==-1&&LobbyColorRules.Holder(null,1,2)==-1,"bad input");
        // resend policy: lobby 3 s, run 5 s
        Check(LobbyColorRules.ShouldSend(true,false,100,90,3000,5000),"change sends");
        Check(LobbyColorRules.ShouldSend(false,false,100,0,3000,5000),"first contact sends");
        Check(!LobbyColorRules.ShouldSend(false,false,5099,100,3000,5000)&&LobbyColorRules.ShouldSend(false,false,5100,100,3000,5000),"periodic resend in a run (mid-run epoch change backstop)");
        Check(LobbyColorRules.ShouldSend(false,true,3100,100,3000,5000)&&!LobbyColorRules.ShouldSend(false,true,3099,100,3000,5000),"periodic resend in the lobby");
        Check(LobbyColorRules.ShouldSend(false,true,50,100,3000,5000),"clock backwards sends");
    }

    static LobbyColorRules.Message Req(int seq,string nonce){LobbyColorRules.TryParse(LobbyColorRules.Req(seq,2,nonce),out var m);return m;}
    static LobbyColorRules.Message SetMsg(int rev,string nonce){var t=LobbyColorRules.NewTable();t[1]=0;t[2]=1;LobbyColorRules.TryParse(LobbyColorRules.Set(rev,t,0,nonce),out var m);return m;}

    static void HostPeer()
    {
        var p=new LobbyColorRules.HostPeer();
        Check(!p.TakeReq(Req(1,N)),"no REQ before HI");
        Check(!p.OnHi("bad",100)&&!p.Supports&&p.Nonce==null,"bad HI nonce ignored");
        Check(p.OnHi(N,100)&&p.Supports&&p.Nonce==N&&p.HandledSeq==0&&p.SentRev==0&&p.LastSent==0,"first HI: supported, new epoch");
        Check(p.TakeReq(Req(1,N))&&p.HandledSeq==1,"REQ of the epoch taken");
        Check(!p.TakeReq(Req(1,N))&&p.HandledSeq==1,"replay dropped");
        Check(p.TakeReq(Req(3,N))&&p.HandledSeq==3&&!p.TakeReq(Req(2,N)),"newer seq taken, older dropped");
        Check(!p.TakeReq(Req(4,N2)),"REQ of another epoch dropped");
        LobbyColorRules.TryParse(LobbyColorRules.Hi(N),out var hiMsg);
        Check(!p.TakeReq(hiMsg),"HI is not a REQ");
        // repeated HI of the same epoch: answered again, rate limited
        p.SentRev=7;p.LastSent=1000;
        Check(!p.OnHi(N,1500)&&p.SentRev==7&&p.HandledSeq==3,"repeat HI within the answer interval: nothing reset");
        Check(!p.OnHi(N,2000)&&p.SentRev==0&&p.HandledSeq==3,"repeat HI after the interval: forced resend, ack kept");
        p.SentRev=7;Check(!p.OnHi(N,900)&&p.SentRev==0,"clock backwards: resend");
    }

    static void Client()
    {
        Check(LobbyColorRules.AcceptSet(0,1)&&!LobbyColorRules.AcceptSet(3,3)&&!LobbyColorRules.AcceptSet(3,2),"rev must grow");
        var t=LobbyColorRules.NewTable();t[1]=0;t[2]=4;
        Check(LobbyColorRules.Resolve(4,2,2,t,2)==LobbyColorRules.Answer.Granted,"granted when the row matches");
        Check(LobbyColorRules.Resolve(0,3,3,t,2)==LobbyColorRules.Answer.Denied,"denied when the row differs");
        Check(LobbyColorRules.Resolve(4,3,2,t,2)==LobbyColorRules.Answer.None,"older ack does not answer (periodic SET before the REQ)");
        Check(LobbyColorRules.Resolve(-1,3,3,t,2)==LobbyColorRules.Answer.None,"nothing pending");
        Check(LobbyColorRules.Resolve(4,3,5,t,2)==LobbyColorRules.Answer.Granted,"newer ack answers too");
        Check(LobbyColorRules.NeedsInitialRequest(3,1)&&!LobbyColorRules.NeedsInitialRequest(1,1)&&!LobbyColorRules.NeedsInitialRequest(-1,1),"initial request only for a different saved pick");
        Check(!LobbyColorRules.Expired(100,0,5000)&&LobbyColorRules.Expired(5100,100,5000)&&!LobbyColorRules.Expired(5099,100,5000)&&LobbyColorRules.Expired(50,100,5000),"pending timeout");
    }

    static void ClientLink()
    {
        var l=new LobbyColorRules.ClientLink();
        Check(!l.HiDue(100)&&!l.GiveUpDue(100000),"nothing before an accepted WELCOME");
        l.NewEpoch();
        Check(l.Epoch==1&&l.WelcomeAccepted&&LobbyColorRules.IsNonce(l.Nonce),"epoch with a nonce");
        Check(l.HiDue(100),"HI due at once");
        l.SentHi(100);
        Check(!l.HiDue(1599)&&l.HiDue(1600),"HI resent after the interval while unanswered");
        l.SentHi(1600);l.SentHi(3100);l.SentHi(4600);
        Check(l.HiSends==LobbyColorRules.HiMaxSends&&!l.HiDue(100000),"HI sends are capped");
        Check(!l.GiveUpDue(6099)&&l.GiveUpDue(6100),"partner without support after the HI timeout (from the first HI)");
        l.GaveUp=true;
        Check(!l.GiveUpDue(7000),"gives up once");
        Check(!l.TakeSet(SetMsg(1,N2)),"SET of another nonce dropped");
        Check(l.TakeSet(SetMsg(1,l.Nonce))&&l.Answered&&!l.GaveUp&&l.LastRev==1,"late SET still turns support on");
        Check(!l.TakeSet(SetMsg(1,l.Nonce))&&l.TakeSet(SetMsg(2,l.Nonce)),"SET rev must grow");
        Check(!l.HiDue(200000)&&!l.GiveUpDue(200000),"answered: no more HI, no give-up");
        Check(l.NextSeq(5000,true)==1&&l.PendingSeq==1&&l.PendingExplicit&&l.PendingSince==5000&&l.NextSeq(0,false)==2&&l.PendingSince==1,"request seq");
        // Steam's second WELCOME (or a reconnect on this node): new epoch, everything of the old one is void
        string old=l.Nonce;
        l.NewEpoch();
        Check(l.Epoch==2&&l.Nonce!=old&&!l.Answered&&l.LastRev==0&&l.Seq==0&&l.PendingSeq==0&&l.HiSends==0&&!l.InitialSent,"new epoch resets");
        Check(!l.TakeSet(SetMsg(5,old)),"SET of the old epoch dropped");
        Check(l.HiDue(300000),"new epoch says HI again");
    }

    // Steam host reuses the SteamClientConnection object of a known SteamID (IL 19582-19599); the client comes back with
    // a new NetNode whose seq starts at 1 again. The new HI must reset the host's ack so REQ 1 is not a "replay".
    static void Reconnect()
    {
        var host=new LobbyColorRules.HostPeer();
        var first=new LobbyColorRules.ClientLink();first.NewEpoch();
        host.OnHi(first.Nonce,100);
        for(int s=1;s<=3;s++)host.TakeReq(Req(first.NextSeq(200,true),first.Nonce));
        host.SentRev=9;host.LastSent=300;
        Check(host.HandledSeq==3,"three requests handled in the first incarnation");
        var again=new LobbyColorRules.ClientLink();again.NewEpoch();
        Check(host.OnHi(again.Nonce,400)&&host.HandledSeq==0&&host.SentRev==0&&host.LastSent==0,"new client nonce re-incarnates the peer");
        Check(host.TakeReq(Req(again.NextSeq(500,true),again.Nonce))&&host.HandledSeq==1,"its REQ seq 1 is taken");
        Check(!host.TakeReq(Req(4,first.Nonce)),"the old incarnation's REQ is dropped");
        Check(LobbyColorRules.ShouldSend(host.SentRev!=9,false,600,host.LastSent,3000,5000),"first SET of the new incarnation goes out even in a run");
    }

    static void Persistence()
    {
        var keys=new[]{"ember","ice","violet","moss","rose","azure"};
        Check(LobbyColorRules.StoreKey("color.ice")=="ice","store key");
        Check(LobbyColorRules.ParsePreference("violet",keys)==2,"parse saved");
        Check(LobbyColorRules.ParsePreference(null,keys)==-1&&LobbyColorRules.ParsePreference("",keys)==-1,"no pick");
        Check(LobbyColorRules.ParsePreference("Violet",keys)==-1&&LobbyColorRules.ParsePreference("gold",keys)==-1,"unknown or wrong case is no pick");
        Check(LobbyColorRules.ParsePreference("ice",null)==-1,"no keys");
    }

    static void Render()
    {
        int d=0;
        Check(LobbyColorRules.EnterRender(ref d)&&!LobbyColorRules.EnterRender(ref d),"only the outer render tints");
        Check(!LobbyColorRules.LeaveRender(ref d)&&LobbyColorRules.LeaveRender(ref d)&&d==0,"only the outer leave restores");
        Check(LobbyColorRules.LeaveRender(ref d)&&d==0,"unbalanced leave restores");
        Check(Math.Abs(LobbyColorRules.Channel(0x61E0FF,16)-0x61/255.0)<1e-12&&LobbyColorRules.Channel(0x61E0FF,0)==1.0,"channel");
    }
}
