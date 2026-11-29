using System;
using System.Collections.Generic;

// Managed checks of LobbyCapRules (run by Test-Managed.ps1 -Only LobbyCap). The handshake validators below are
// faithful copies of the installed code paths the reject line meets on a client, so the popup text is checked:
// base TryValidateHandshakeLine (release IL 4572-4703), CoopSyncFixes RequireCapability (Join.cs:46-60),
// RequireCinematicPresentation (CinematicPresentation.cs:60-73), RequireElevators/TryStripElevatorCapability
// (ElevatorProtocol.cs:66-84), and the colour part's soft strip of "+cpcol1" (SPEC Part COLOR).
public static class LobbyCapChecks
{
    static int _fail;
    static void Check(bool ok,string what){if(!ok){_fail++;Console.WriteLine("LobbyCapChecks FAIL: "+what);}}

    public static int Run()
    {
        _fail=0;
        Seats();Reject();Lines();Timing();
        return _fail;
    }

    static void Seats()
    {
        const long f=1000,pending=10*f;long now=100*f;
        var none=new List<LobbyCapRules.Peer>();
        Check(!LobbyCapRules.SeatTaken(none,now,pending),"empty host admits the first client");
        Check(LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(false,true,true,1)},now,pending),"handshaken client holds the seat");
        Check(LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(false,false,true,now-2*f)},now,pending),"young pending client holds the seat (simultaneous connect)");
        Check(!LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(false,false,true,now-11*f)},now,pending),"stale pending client frees the seat");
        Check(!LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(true,false,true,now)},now,pending),"a refused peer never holds the seat");
        Check(!LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(true,false,true,now),new LobbyCapRules.Peer(true,false,true,now)},now,pending),"two refused peers leave the seat free");
        Check(LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(true,false,true,now),new LobbyCapRules.Peer(false,true,true,1)},now,pending),"refused + admitted: seat taken");
        Check(LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(false,false,false,0)},now,pending),"an unjudged pending connection refuses (fail closed)");
        Check(LobbyCapRules.SeatTaken(new[]{new LobbyCapRules.Peer(false,true,true,now-3600*f)},now,pending),"an old handshaken client still holds the seat");
    }

    const string CsfWelcome="WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1\n";
    static void Reject()
    {
        string expect="WELCOME|0|"+LobbyCapRules.Reason+"+csf1.3a+csfcine1+csfelev1\n";
        Check(LobbyCapRules.RejectLine(CsfWelcome)==expect,"CSF tokens kept in order");
        Check(LobbyCapRules.RejectLine("WELCOME|19|0.8.91+csf1.3a+csfcine1+csfelev1+cpcol1\n")==expect,"colour token at the end dropped");
        Check(LobbyCapRules.RejectLine("WELCOME|19|0.8.91+csf1.3a+cpcol1+csfcine1+csfelev1\r\n")==expect,"colour token in the middle dropped, CRLF trimmed");
        Check(LobbyCapRules.RejectLine("WELCOME|19|0.8.91\n")=="WELCOME|0|"+LobbyCapRules.Reason+"\n","vanilla welcome gives the bare reason");
        Check(LobbyCapRules.RejectLine("garbage")=="WELCOME|0|"+LobbyCapRules.Reason+"\n","malformed welcome gives the bare reason");
        Check(LobbyCapRules.RejectLine(null)=="WELCOME|0|"+LobbyCapRules.Reason+"\n","null welcome gives the bare reason");
        Check(LobbyCapRules.RejectLine("WELCOME|19|0.8.91++csf1.3a+\n")=="WELCOME|0|"+LobbyCapRules.Reason+"+csf1.3a\n","empty tokens dropped");
        foreach(char c in LobbyCapRules.Reason)Check(c>=' '&&c<='~'&&c!='|',"reason is printable ASCII without '|'");
        Check(expect.Split('|').Length==3&&expect.EndsWith("\n")&&expect.IndexOf('\n')==expect.Length-1,"reject line is one 3-field line");

        // What each kind of client shows. CSF client (both orders of its Priority.First validators), with and
        // without the colour part: the base validator fails on protocol 0 and remoteBuild is exactly the reason.
        foreach(var order in new[]{new[]{"cine","elev"},new[]{"elev","cine"}})
            foreach(bool color in new[]{false,true})
            {
                var r=ClientValidate(LobbyCapRules.RejectLine(CsfWelcome),csf:true,color:color,order:order,out int proto,out string build,out string failure);
                Check(!r&&proto==0&&build==LobbyCapRules.Reason,"CSF client ("+order[0]+" first, color="+color+") sees the reason: proto="+proto+" build="+build+" failure="+failure);
                Check(LobbyCapRules.IsRejectBuild(proto,build),"add-on client recognizes the reject ("+order[0]+", color="+color+")");
            }
        // Same host WELCOME passes the same validators (sanity of the copies).
        var ok=ClientValidate(CsfWelcome,true,false,new[]{"cine","elev"},out int p0,out string b0,out _);
        Check(ok&&p0==19&&b0=="0.8.91","normal CSF welcome validates (proto="+p0+" build="+b0+")");
        // A 0.5.1 client without CSF: the reason plus the host's tokens, still readable and still recognized.
        var v=ClientValidate(LobbyCapRules.RejectLine(CsfWelcome),false,false,new string[0],out int p1,out string b1,out _);
        Check(!v&&p1==0&&b1.StartsWith(LobbyCapRules.Reason),"vanilla client popup starts with the reason: "+b1);
        Check(LobbyCapRules.IsRejectBuild(p1,b1),"vanilla build string still carries the marker");
        // A colour token left on a non-colour CSF client fails CSF's EndsWith check (why RejectLine drops it).
        var bad=ClientValidate("WELCOME|0|"+LobbyCapRules.Reason+"+csf1.3a+csfcine1+csfelev1+cpcol1\n",true,false,new[]{"cine","elev"},out int p2,out string b2,out _);
        Check(!bad&&b2!=LobbyCapRules.Reason,"control: colour token breaks the clean text on a non-colour client");
        Check(!LobbyCapRules.IsRejectBuild(19,LobbyCapRules.Reason),"protocol 19 is never a reject");
        Check(!LobbyCapRules.IsRejectBuild(0,"0.8.92"),"plain mismatch is not a reject");
        Check(!LobbyCapRules.IsRejectBuild(0,null),"null build is not a reject");
    }

    static void Lines()
    {
        Check(LobbyCapRules.IsWelcome("WELCOME|19|x\n")&&!LobbyCapRules.IsWelcome("ID|2\n")&&!LobbyCapRules.IsWelcome(null)&&!LobbyCapRules.IsWelcome("welcome|1|x"),"welcome detection");
        Check(LobbyCapRules.DropLine(true,true,true,true,false),"current refused connection: drop");
        Check(!LobbyCapRules.DropLine(true,true,true,false,true),"id reused by an admitted connection: keep");
        Check(LobbyCapRules.DropLine(true,true,false,false,true),"refused connection already cleaned up: drop its queued lines");
        Check(!LobbyCapRules.DropLine(true,true,false,false,false),"departed admitted peer: original behaviour");
        Check(!LobbyCapRules.DropLine(false,true,true,true,true),"client role never drops");
        Check(!LobbyCapRules.DropLine(true,false,true,true,true),"no sender id: keep");
        Check(LobbyCapRules.Handshake(true,false,false)==LobbyCapRules.HandshakeVerdict.Refuse,"refused peer never completes");
        Check(LobbyCapRules.Handshake(true,true,false)==LobbyCapRules.HandshakeVerdict.Refuse,"refused peer stays out after a trip");
        Check(LobbyCapRules.Handshake(false,false,true)==LobbyCapRules.HandshakeVerdict.RefuseLate,"third player caught at the handshake");
        Check(LobbyCapRules.Handshake(false,false,false)==LobbyCapRules.HandshakeVerdict.Allow,"first client completes");
        Check(LobbyCapRules.Handshake(false,true,true)==LobbyCapRules.HandshakeVerdict.Allow,"tripped part leaves the mod alone");
        // HELLO branch selection is the mod's own (StartsWith "HELLO", OrdinalIgnoreCase, IL 10030-10032).
        Check(LobbyCapRules.IsHello("HELLO|19|0.8.91+csf1.3a\n")&&LobbyCapRules.IsHello("hello|19|x")&&LobbyCapRules.IsHello("HELLOX"),"hello detection follows the mod (case-insensitive prefix)");
        Check(!LobbyCapRules.IsHello("HELO|19")&&!LobbyCapRules.IsHello(null)&&!LobbyCapRules.IsHello("WELCOME|19|x")&&!LobbyCapRules.IsHello(" HELLO|19"),"not a hello");
        Check(LobbyCapRules.RefuseAtHello(true,true,true,true,false,true),"third player refused at HELLO, before the HELLO branch runs");
        Check(!LobbyCapRules.RefuseAtHello(true,true,true,true,false,false),"first client's HELLO passes");
        Check(!LobbyCapRules.RefuseAtHello(true,true,true,true,true,true),"an already refused peer is the drop path's job, not refused twice");
        Check(!LobbyCapRules.RefuseAtHello(true,true,false,true,false,true),"tripped or not installed: HELLO left to the mod");
        Check(!LobbyCapRules.RefuseAtHello(true,false,true,true,false,true),"other lines are not judged here");
        Check(!LobbyCapRules.RefuseAtHello(false,true,true,true,false,true),"client role never refuses");
        Check(!LobbyCapRules.RefuseAtHello(true,true,true,false,false,true),"no connection holds the id: left to the mod");
        // The HELLO rule and the handshake backstop agree on every input (so the backstop only fires on a fault).
        foreach(bool refused in new[]{false,true})
            foreach(bool other in new[]{false,true})
                Check(LobbyCapRules.RefuseAtHello(true,true,true,true,refused,other)==(LobbyCapRules.Handshake(refused,false,other)==LobbyCapRules.HandshakeVerdict.RefuseLate),
                    "HELLO rule matches the backstop (refused="+refused+", other="+other+")");
        // Record clearing: DropLine false on a recorded id means the record is stale.
        Check(!LobbyCapRules.DropLine(true,true,true,false,true)&&!LobbyCapRules.DropLine(true,true,false,false,false),"admitted holder or collected refusal: record cleared");
        var texts=new List<string>{"a","Host disconnected from server.","b","Host disconnected from server."};
        Check(LobbyCapRules.NewestIndex(texts,"Host disconnected from server.")==3,"newest matching toast");
        Check(LobbyCapRules.NewestIndex(texts,"zzz")==-1&&LobbyCapRules.NewestIndex(texts,"")==-1,"no match");
    }

    static void Timing()
    {
        const long f=1000;
        Check(LobbyCapRules.RateAllows(0,5*f,2*f),"first send allowed");
        Check(!LobbyCapRules.RateAllows(5*f,6*f,2*f),"resend within 2 s refused");
        Check(LobbyCapRules.RateAllows(5*f,7*f,2*f),"resend after 2 s allowed");
        Check(LobbyCapRules.NewBurst(0,5*f,15*f)&&!LobbyCapRules.NewBurst(5*f,10*f,15*f)&&LobbyCapRules.NewBurst(5*f,21*f,15*f),"burst window");
        long s=100*f,settle=f/4,fb=3*f,gu=12*f;
        Check(LobbyCapRules.Popup(0,s,false,true,settle,fb,gu)==LobbyCapRules.PopupStep.Idle,"no pending popup");
        Check(LobbyCapRules.Popup(s,s+f/10,false,true,settle,fb,gu)==LobbyCapRules.PopupStep.Wait,"settle first");
        Check(LobbyCapRules.Popup(s,s+f/2,true,true,settle,fb,gu)==LobbyCapRules.PopupStep.Wait,"waiting menu still up: wait");
        Check(LobbyCapRules.Popup(s,s+f/2,false,true,settle,fb,gu)==LobbyCapRules.PopupStep.Show,"waiting menu gone: show");
        Check(LobbyCapRules.Popup(s,s+4*f,true,true,settle,fb,gu)==LobbyCapRules.PopupStep.Show,"fallback shows even if the flag stuck");
        Check(LobbyCapRules.Popup(s,s+5*f,false,false,settle,fb,gu)==LobbyCapRules.PopupStep.Wait,"no title screen: wait");
        Check(LobbyCapRules.Popup(s,s+13*f,false,false,settle,fb,gu)==LobbyCapRules.PopupStep.GiveUp,"give up");
        var sent=new Dictionary<ulong,long>();for(ulong i=0;i<40;i++)sent[i]=(long)i*f;
        LobbyCapRules.Prune(sent,100*f,70*f,32);
        Check(sent.Count==9&&sent.ContainsKey(31)&&sent.ContainsKey(39)&&!sent.ContainsKey(30),"prune keeps entries younger than 70 s: "+sent.Count);
        var small=new Dictionary<ulong,long>{[1]=0};LobbyCapRules.Prune(small,100*f,70*f,32);
        Check(small.Count==1,"small map is left alone");
        // Eviction delay: long enough for the reliable reject, shorter than the mod's 5 s session-fail grace and the
        // 10 s pending window, and not shorter than the resend interval (the registration gate takes over after it).
        Check(LobbyCapRules.SteamEvictSeconds>=LobbyCapRules.SteamResendSeconds&&LobbyCapRules.SteamEvictSeconds<5&&LobbyCapRules.SteamEvictSeconds<LobbyCapRules.PendingSeconds,"eviction delay window");
        Check(LobbyCapRules.LobbyNoticeKeepSeconds>0&&LobbyCapRules.LobbyNoticeKeepSeconds<3,"lobby notice is withdrawn quickly if nobody takes it");
        Check(LobbyCapRules.Ticks(LobbyCapRules.SteamEvictSeconds,1000)==2000,"ticks conversion");
    }

    // ---- client-side validator chain copies ----
    static bool ClientValidate(string line,bool csf,bool color,string[] order,out int proto,out string build,out string failure)
    {
        proto=0;build="unknown";failure="";
        if(color)StripColor(ref line);
        if(csf)
        {
            foreach(var o in order)
                if(!(o=="cine"?Cine(ref line,out proto,out build,out failure):Elev(ref line,out proto,out build,out failure)))return false;
            if(!CsfBase(ref line,out proto,out build,out failure))return false;
        }
        return BaseValidate(line,"WELCOME",out proto,out build,out failure);
    }
    static void StripColor(ref string line)
    {
        var parts=(line??"").TrimEnd('\r','\n').Split('|');if(parts.Length!=3)return;
        int at=parts[2].IndexOf(LobbyCapRules.ColorToken,StringComparison.Ordinal);
        if(at<0||(at+LobbyCapRules.ColorToken.Length<parts[2].Length&&parts[2][at+LobbyCapRules.ColorToken.Length]!='+'))return;
        parts[2]=parts[2].Remove(at,LobbyCapRules.ColorToken.Length);line=string.Join("|",parts);
    }
    static bool Cine(ref string line,out int proto,out string build,out string failure)
    {
        proto=0;build="unknown";failure="";const string T="+csfcine1";
        var parts=(line??"").TrimEnd('\r','\n').Split('|');
        var b=parts.Length==3?parts[2]:"";var at=b.IndexOf(T,StringComparison.Ordinal);
        if(at<0||b.IndexOf(T,at+T.Length,StringComparison.Ordinal)>=0||at+T.Length<b.Length&&b[at+T.Length]!='+'){failure="cine";return false;}
        parts[2]=b.Remove(at,T.Length);line=string.Join("|",parts);return true;
    }
    static bool Elev(ref string line,out int proto,out string build,out string failure)
    {
        proto=0;build="unknown";failure="";const string T="+csfelev1";
        var parts=(line??"").TrimEnd('\r','\n').Split('|');int at=parts.Length==3?parts[2].IndexOf(T,StringComparison.Ordinal):-1;
        if(at<0||parts[2].IndexOf(T,at+T.Length,StringComparison.Ordinal)>=0||at+T.Length<parts[2].Length&&parts[2][at+T.Length]!='+'){failure="elev";return false;}
        parts[2]=parts[2].Remove(at,T.Length);line=string.Join("|",parts);return true;
    }
    static bool CsfBase(ref string line,out int proto,out string build,out string failure)
    {
        proto=0;build="unknown";failure="";const string T="+csf1.3a";
        var parts=(line??"").TrimEnd('\r','\n').Split('|');
        if(parts.Length!=3||!parts[2].EndsWith(T,StringComparison.Ordinal)){failure="csf";if(parts.Length>=3)build=parts[2];return false;}
        parts[2]=parts[2].Substring(0,parts[2].Length-T.Length);line=string.Join("|",parts);return true;
    }
    static bool BaseValidate(string line,string tag,out int proto,out string build,out string failure)
    {
        proto=0;build="unknown";failure="";
        if(string.IsNullOrWhiteSpace(line)){failure="empty handshake";return false;}
        var parts=line.Split('|');
        if(parts.Length!=3||!string.Equals(parts[0],tag,StringComparison.OrdinalIgnoreCase)){failure="legacy or malformed handshake";return false;}
        build=string.IsNullOrWhiteSpace(parts[2])?"unknown":parts[2].Trim();
        if(!int.TryParse(parts[1],System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out proto)){failure="invalid protocol number";return false;}
        if(proto!=19){failure="protocol "+proto+" is incompatible with 19";return false;}
        if(!string.Equals(build,"0.8.91",StringComparison.OrdinalIgnoreCase)){failure="build mismatch";return false;}
        return true;
    }
}
