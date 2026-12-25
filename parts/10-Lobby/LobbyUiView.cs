using System;
using System.Collections.Generic;
using System.Diagnostics;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using dc.libs.heaps.slib;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.UI;

// One captured PendingButton (ConnectionUI.PendingButtons, IL 93677-93707). OnClick is the mod's own closure; it is
// replaced in place on every hidden rebuild (new closure objects each time) without redrawing the bar.
sealed class LobbyUiButton
{
    public string Label="",Help="",Key;public bool Enabled,OwnHelp;public int Color;public Action OnClick;
    public bool SameLook(LobbyUiButton o)=>o!=null&&o.Label==Label&&o.Help==Help&&o.Enabled==Enabled&&o.Color==Color&&o.OwnHelp==OwnHelp;
}

// Our own lobby layer: a child of ConnectionUI.root at the bottom of its layer 0 (below the hidden _panelRoot and the
// text prompt). Everything is laid out on the 640x384 mockup stage scaled into the visible area (UiLayout) and every text
// is measured after makeText + customScale + onResize. Persistent: the hidden original keeps rebuilding itself about
// once a second (brief C7); this layer only changes the parts whose inputs changed.
sealed class LobbyUiView
{
    internal const int BgColor=0x0D1018,CardFace=0x151A27,CardEdgeEmpty=0x2B3956,TagFace=0x24324D,TagInk=0xA9C3EF,Fg=0xE8E6DF,Muted=0x8D93A3,
        Gold=0xE0B43A,GoldInk=0x2A1F05,GoldText=0xF3D27A,PillOff=0x232836,TitleColor=0xF2C14E,Accent=0x59D5FF,HintColor=0x7B8296,
        BtnFace=0x161B28,BtnEdge=0x2F3E5E,BtnOffEdge=0x232B3D,BtnOffText=0x5F6577,ModeColor=0xB9BFCC,FocusFace=0x223648,FocusOffEdge=0x3B7F9B,RefusalColor=0xFF9090;// M1 (D-M1-14): M0b's refusal info colour (legacy LobbySession.Connection.cs:129)
    const double NoticeSeconds=3;

    sealed class Seat{public UiReadyAnim Anim;public bool Ready;}
    sealed class Card
    {
        public readonly int Index;public Card(int i){Index=i;}
        public dc.h2d.Object Root,Back,BodyRoot,Front;
        public HSprite Body;public dc.h2d.Object Head;public readonly List<object> Fx=new();
        public string Skin="",HeadId="",BodyKey,Sig;public int Id=-1,Color=-1;public bool Empty=true,CanCarry,Carry,Silhouette;
        public int LastCursor=-1,Shown=-1,DotsN=-1;public double HeadFallback;public dc.ui.Text Dots;
    }
    sealed class Btn
    {
        public LobbyUiButton M;public UiButtonKind Kind;public UiRect R;public dc.h2d.Graphics G;public dc.ui.Text T;public dc.h2d.Interactive I;
        public bool Hover,Focus;public int Drawn=-1;public string HelpText="";public HlAction<dc.hxd.Event> Over,Out,Click;public MenuItem Item;
    }

    public readonly ConnectionUI Ui;
    readonly dc.h2d.Layers _root;
    readonly dc.h2d.Object _layer,_bgRoot,_headRoot,_cardRoot,_swRoot,_barRoot,_modeRoot,_hintRoot;
    readonly dc.ui.Text _probe;
    readonly Card[] _cards={new Card(0),new Card(1)};
    readonly Dictionary<int,Seat> _seats=new();
    readonly List<Btn> _btns=new();
    // Delegates handed to native Interactives stay referenced while their Interactive can still call them: one list per
    // section. A section that clears its root retires its list; retired delegates are dropped at the next Tick (P3,
    // never inside an Interactive callback), so a rebuild started from inside a callback never drops the running one.
    // Without this the views' delegates piled up for the whole lobby (21 per bar rebuild, 18 per swatch redraw).
    readonly List<HlAction<dc.hxd.Event>> _keepBg=new(),_keepHead=new(),_keepSw=new(),_keepBar=new(),_retired=new();
    UiLayout _l;int _w,_h;double _unit,_lastProbe;string _lang="";
    List<LobbyUiButton> _buttons=new();bool _hostBar;string _modeLabel,_difficultyLabel,_continueDifficulty,_difficultyNotice,_pairHead,_exitLabel;
    string _headSig,_swSig,_modeSig,_hintShown,_stateKey,_stateText="";
    object _hoverOwner;string _hoverText;string _notice;double _noticeUntil;
    bool _localReady,_allReady;int _localCard=-1;string _otherName="";
    readonly double _born=Now;
    // Gamepad and keyboard: every button, colour and the lobby code, published again after a section was rebuilt.
    readonly List<MenuItem> _swItems=new();MenuItem _chipItem;dc.h2d.Graphics _swMark;bool _itemsDirty;string _focusText;

    static double Now=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;

    public LobbyUiView(ConnectionUI ui)
    {
        Ui=ui;_root=ui.root??throw new InvalidOperationException("ConnectionUI has no root");
        _layer=new dc.h2d.Object(null);
        _root.addChild(_layer);
        try
        {
            _root.under(_layer);    // bottom of layer 0: below the (hidden) _panelRoot and below _promptRoot (h2d/Layers.hx under)
            _bgRoot=new dc.h2d.Object(_layer);_headRoot=new dc.h2d.Object(_layer);_cardRoot=new dc.h2d.Object(_layer);
            _swRoot=new dc.h2d.Object(_layer);_modeRoot=new dc.h2d.Object(_layer);_barRoot=new dc.h2d.Object(_layer);_hintRoot=new dc.h2d.Object(_layer);
            _probe=LobbyUiNative.MakeText("Ag",0xFFFFFF,_layer);_probe.set_visible(false);
            Rebuild();
        }
        catch{foreach(var c in _cards)DropBody(c);try{_layer.remove();}catch{}throw;}   // never leave a half-built layer attached
    }
    public bool Valid(ConnectionUI ui)=>ReferenceEquals(ui,Ui)&&ui.root!=null&&ui.root.HashlinkPointer==_root.HashlinkPointer&&_layer.parent!=null;
    public void Show(){if(!_layer.visible){_layer.set_visible(true);_itemsDirty=true;}}
    public void HideNow(){CoopMenuInput.Focus.Hide(this);if(_layer.visible)_layer.set_visible(false);}
    public void Publish()
    {
        if(!_itemsDirty)return;
        _itemsDirty=false;
        var items=new List<MenuItem>(_btns.Count+_swItems.Count+1);
        foreach(var b in _btns)items.Add(b.Item);
        items.AddRange(_swItems);
        if(_chipItem!=null)items.Add(_chipItem);
        CoopMenuInput.Focus.Show(this,1,items);
    }
    MenuItem Item(string site,string key,UiRect r,Action press,Action<bool> mark,string help)=>new MenuItem{Site=site,Key=key,X=r.X,Y=r.Y,W=r.W,H=r.H,
        Press=()=>Safe(press),Mark=on=>Safe(()=>
        {
            if(_layer.parent==null)return;    // this view was replaced
            mark(on);
            _focusText=!on?null:CoopMenuInput.Focus.SelectedLeaves?LobbyText.Format("leaveHow",help):help;
        })};

    // The kept delegate lists are not cleared here: Dispose can run inside one of those delegates (Safe -> Fault ->
    // Shutdown, or a click whose action re-enters the lobby), and they go away with this view object anyway.
    public void Dispose()
    {
        CoopMenuInput.Focus.Hide(this);
        foreach(var c in _cards)DropBody(c);
        try{_layer.remove();}catch{}
        _btns.Clear();
    }

    // A rebuild supplies these rows once. Reserve real space below the hint for every line.
    string[] _statusLines = Array.Empty<string>();
    internal void SetStatus(string[] lines)
    {
        if(_statusLines.AsSpan().SequenceEqual(lines))return;
        bool resize = lines.Length != _statusLines.Length;
        _statusLines=lines;
        if(resize)Rebuild();
        else {_headSig=null;BuildHeader();}
    }

    // ---- inputs ----------------------------------------------------------------------------------------------
    // exitLabel: the mod's own label of this screen's exit button (LobbyUiRules.Classify)
    public void SetButtons(List<LobbyUiButton> list,bool host,bool allReady,string modeLabel,string difficultyLabel,string continueDifficulty,string difficultyNotice,string pairHead,string exitLabel)
    {
        bool roleChanged=host!=_hostBar;
        bool same=list.Count==_buttons.Count&&host==_hostBar&&allReady==_allReady&&exitLabel==_exitLabel;
        for(int i=0;same&&i<list.Count;i++)same=list[i].SameLook(_buttons[i]);
        if(same){for(int i=0;i<list.Count;i++)_buttons[i].OnClick=list[i].OnClick;}
        else{_buttons=list;_hostBar=host;_allReady=allReady;_exitLabel=exitLabel;try{BuildBar();}catch{_buttons=new List<LobbyUiButton>();throw;}}   // a failed build is retried by the next call
        if(roleChanged||modeLabel!=_modeLabel||difficultyLabel!=_difficultyLabel||continueDifficulty!=_continueDifficulty)
        {
            _modeLabel=modeLabel;_difficultyLabel=difficultyLabel;_continueDifficulty=continueDifficulty;
            try{BuildMode();}catch{_modeLabel="\0";throw;}
        }
        if(pairHead!=_pairHead)
        {
            _pairHead=pairHead;
            _headSig=null;
        }
        if(difficultyNotice!=_difficultyNotice)
        {
            _difficultyNotice=difficultyNotice;
            if(_pairHead==null)Notice(difficultyNotice);
        }
    }

    // After LobbyModel.Poll (10 Hz): seat states keyed by net id, then the two cards, header and swatches in place.
    public void Apply()
    {
        var players=LobbyModel.Players;
        // The Ready bit can still belong to the previous launch. Use the same evidence as
        // the hint, only for the remote card. Never change launch consent or its network copy.
        _waitKey=WaitKey();
        _partnerPlaying=_hostBar?DeadCellsMultiplayerMod.LobbySession.NetRef?.PartnerInWorld==true:_waitKey!="waitHost";
        var seen=new HashSet<int>();
        var pick=new List<(int,bool,bool)>(players.Count);
        foreach(var p in players)
        {
            seen.Add(p.Id);pick.Add((p.Id,p.IsHost,p.IsYou));
            // trigger only on a change seen by the poll diff, never on a rebuild (SPEC Part UI)
            bool ready=p.Ready&&(p.IsYou||!_partnerPlaying);
            if(!_seats.TryGetValue(p.Id,out var s))_seats[p.Id]=new Seat{Anim=UiReadyAnim.Initial(ready),Ready=ready};
            else if(s.Ready!=ready){s.Ready=ready;s.Anim.SetReady(ready);}
            if(p.IsYou)_localReady=p.Ready;
        }
        foreach(var id in new List<int>(_seats.Keys))if(!seen.Contains(id))_seats.Remove(id);
        var (left,right)=LobbyUiRules.PickCards(pick);
        int localCard=-1;
        for(int i=0;i<2;i++)
        {
            var p=Find(i==0?left:right);
            if(p!=null&&p.IsYou)localCard=i;
            UpdateCard(_cards[i],p);
        }
        var other=Find(localCard==0?right:left);_otherName=other?.Name??"";
        if(localCard!=_localCard){_localCard=localCard;_l=Layout();_swSig=null;}
        BuildHeader();BuildSwatches();
        foreach(var b in _btns)if(b.Kind==UiButtonKind.Ready)DrawButton(b);
    }
    bool _partnerPlaying;
    string _waitKey="waitHost";
    // A run of the pair takes nobody in, also before this guest has turned pair progress on. Without a pair he goes on into the host's run.
    // An ordinary run is closed to him while he has pair progress on. A new one lets him in from manual slots, and nobody can join a continued save.
    static string WaitKey()=>DeadCellsMultiplayerMod.LobbySession.NetRef is not {IsHost:false} net?"waitHost":
        net.PartnerInWorld?"hostPlays":CoopSyncFixes.OutsideHostRun(net)?net.HostContinuesSlot switch{true=>"hostSave",false=>"hostSlot",_=>"hostPlays"}:
        CoopSyncFixes.WaitsForHostWorld(net)?"hostJoin":"waitHost";
    static LobbyPlayer Find(int id){if(id<=0)return null;foreach(var p in LobbyModel.Players)if(p.Id==id)return p;return null;}

    public void Notice(string text){if(string.IsNullOrEmpty(text))return;_notice=text;_noticeUntil=Now+NoticeSeconds;}

    // ---- per frame -------------------------------------------------------------------------------------------
    public void Tick(double dt)
    {
        _retired.Clear();
        var (w,h)=ConnectionUI.MenuSize(_root);
        double now=Now;
        bool rebuild=w!=_w||h!=_h;
        if(!rebuild&&now-_lastProbe>0.5)
        {
            // the font step follows Main.pixelScale, which can change a few frames after the window (map C7d), and the
            // language can change in Options: re-measure twice a second and rebuild when either moved
            _lastProbe=now;
            rebuild=Math.Abs(MeasureUnit()-_unit)>_unit*0.01||LobbyText.Lang!=_lang;
        }
        if(rebuild){Rebuild();return;}
        double tmod=Ui.tmod;if(!(tmod>0))tmod=1;      // the mod's own lobby step (GetLobbyAnimDt, IL 97759-97775)
        foreach(var s in _seats.Values)s.Anim.Step(dt);
        foreach(var c in _cards)TickCard(c,dt,tmod,now);
        var n=LobbyColorState.Take();      // fresh notices only (posted within 1.5 s)
        if(n!=null)Notice(n=="taken"?LobbyText.Format("colorTaken",_otherName):n);
        if(_notice!=null&&now>_noticeUntil)_notice=null;
        string key=LobbyColorState.CanPick&&LobbyColorState.Pending>=0?"colorPending":_hostBar?(_allReady?"allReady":"notAllReady"):_waitKey;
        if(key!=_stateKey){_stateKey=key;_stateText=LobbyText.Get(key);}
        var consentNotice=_pairHead!=null&&!_hostBar?_difficultyNotice:null;
        // not over the pair panel's exit and slots button: their help says that the connection ends, and how to confirm
        if(consentNotice!=null&&((_hoverOwner as Btn)??_btns.Find(static b=>b.Focus)) is {M.OwnHelp:true})consentNotice=null;
        var state=(_hostBar?_continueDifficulty:null)??_stateText;
        bool focus=consentNotice==null&&_hoverText==null&&_focusText!=null;
        SetHint(consentNotice??(focus?LobbyUiRules.FocusHint(_focusText,_notice,state):LobbyUiRules.Hint(_hoverText,_notice,state)),focus&&_notice==null?_focusText:null);
    }

    void TickCard(Card c,double dt,double tmod,double now)
    {
        if(c.Dots!=null)
        {
            int d=LobbyUiRules.Dots(now-_born);
            if(d!=c.DotsN){c.DotsN=d;c.Dots.set_text(LobbyUiRules.DotsText(d).AsHaxeString());Put(c.Dots,_l.L(UiLayout.CardW/2)-TW(c.Dots)/2,_l.L(UiLayout.DotsTop));}
        }
        var b=c.Body;if(b==null)return;
        UiReadyAnim a=c.Id>0&&_seats.TryGetValue(c.Id,out var s)?s.Anim:default;
        bool want=!c.Silhouette&&c.CanCarry&&a.Carry;
        if(want&&!c.Carry)
        {
            // carryItem driven by setFrame from this tick: genSpeed 0 so neither _update nor HSprite.sync moves it
            // (cpt += dt*genSpeed*speed, f@1210 op25-31); the probe's pose capture used the same calls
            var am=LobbyUiNative.PlayOnce(b.get_anim(),"carryItem");
            if(am!=null)am.genSpeed=0;
            c.Carry=true;c.Shown=-1;
        }
        else if(!want&&c.Carry){LobbyUiNative.IdleLoop(b,"idle");c.Carry=false;c.LastCursor=-1;}
        if(c.Carry){if(c.Shown!=a.Frame){b.get_anim().setFrame(a.Frame);c.Shown=a.Frame;}}
        else
        {
            // title-screen sprites do not always step on their own: same rule as TickLobbyHeadBones (IL 97694-97712)
            int cur=LobbyUiNative.AnimCursor(b);
            if(cur==c.LastCursor){var am=b.get_anim();if(am!=null){am._update(tmod);cur=LobbyUiNative.AnimCursor(b);}}
            c.LastCursor=cur;
        }
        // per frame with fallbackLocalY 0 like TickLobbyHeadBones (IL 97741-97750): keeps the creation placement when
        // a skin has no headBone key for the shown frame
        if(c.Head!=null)LobbyUiNative.PlaceHead(Ui,c.Head,b,c.Skin,0,c.HeadId);
        LobbyUiNative.TickEmitters(c.Fx,Math.Min(Math.Max(dt,0),0.1));
    }

    // ---- build -----------------------------------------------------------------------------------------------
    // Every section stores its signature only after it was drawn, so a section that threw is drawn again on the next
    // poll (and keeps faulting until the part trips) instead of staying half-drawn.
    void Rebuild(){try{RebuildAll();}catch{_w=-1;throw;}}
    void RebuildAll()
    {
        (_w,_h)=ConnectionUI.MenuSize(_root);
        _lang=LobbyText.Lang;
        _unit=MeasureUnit();_lastProbe=Now;
        _l=Layout();
        _bgRoot.removeChildren();Retire(_keepBg);
        var bg=new dc.h2d.Graphics(_bgRoot);Fill(bg,0,0,_w,_h,BgColor,0.94);
        var block=new dc.h2d.Interactive(_w,_h,_bgRoot,null);                    // swallows clicks like the original's inter (IL 96408-96423)
        Keep(_keepBg,block,null,null,e=>{});
        _headSig=_swSig=_modeSig=_hintShown=_stateKey=null;
        foreach(var c in _cards){DropBody(c);c.Sig=null;c.BodyKey=null;c.Root=null;}
        _cardRoot.removeChildren();
        for(int i=0;i<2;i++)
        {
            var c=_cards[i];
            c.Root=new dc.h2d.Object(_cardRoot);Put(c.Root,_l.X(_l.Cards[i].X),_l.Y(_l.Cards[i].Y));
            c.Back=new dc.h2d.Object(c.Root);c.BodyRoot=new dc.h2d.Object(c.Root);c.Front=new dc.h2d.Object(c.Root);
            UpdateCard(c,Find(c.Id));
        }
        BuildHeader();BuildSwatches();BuildBar();BuildMode();
        _hintRoot.removeChildren();
    }
    UiLayout Layout()=>Layout(out _,out _);
    UiLayout Layout(out UiButtonKind[] kinds,out List<List<int>> rows)
    {
        kinds=LobbyUiRules.Classify(_hostBar,Labels(),_exitLabel);
        var needs=new double[kinds.Length];
        _probe.customScale=1;_probe.onResize();
        for(int i=0;i<needs.Length;i++)
        {
            _probe.set_text(ButtonLabel(kinds[i],_buttons[i]).AsHaxeString());
            needs[i]=Math.Ceiling(TW(_probe)/_unit*UiLayout.SizeButton*UiLayout.LineFactor)+UiLayout.ButtonPad+1;
        }
        _probe.set_text("Ag".AsHaxeString());
        rows=LobbyUiRules.Rows(_hostBar,kinds,needs);
        var counts=new List<int>();var widths=new List<double[]>();
        foreach(var r in rows)
        {
            var w=new double[r.Count];
            for(int i=0;i<w.Length;i++)w[i]=needs[r[i]];
            counts.Add(r.Count);widths.Add(w);
        }
        return UiLayout.Compute(_w,_h,counts,_localCard<0?0:_localCard,_statusLines.Length,widths,_hostBar?2:1);
    }
    List<string> Labels(){var l=new List<string>(_buttons.Count);foreach(var b in _buttons)l.Add(b.Label);return l;}
    double MeasureUnit()
    {
        _probe.customScale=1;_probe.onResize();
        double u=TH(_probe);
        return u>0.5?u:16;
    }

    void UpdateCard(Card c,LobbyPlayer p)
    {
        if(c.Root==null)return;
        int id=p?.Id??0,color=p==null?-1:LobbyColorState.ColorOf(p.Id);
        string bodyKey=p==null?"empty":id+"|"+p.Skin+"|"+p.Head;
        c.Id=id;c.Empty=p==null;
        if(bodyKey!=c.BodyKey){BuildBody(c,p,color);c.BodyKey=bodyKey;}
        else if(color!=c.Color&&!c.Silhouette)Tint(c.Body,color);
        c.Color=color;
        string sig=p==null?"E|"+c.Index:id+"|"+p.Name+"|"+p.Ready+"|"+_partnerPlaying+"|"+p.IsHost+"|"+p.IsYou+"|"+color;
        if(sig==c.Sig)return;
        c.Sig=null;
        BuildChrome(c,p,color);
        c.Sig=sig;
    }
    void BuildChrome(Card c,LobbyPlayer p,int color)
    {
        c.Back.removeChildren();c.Front.removeChildren();c.Dots=null;c.DotsN=-1;
        var g=new dc.h2d.Graphics(c.Back);
        double cw=_l.L(UiLayout.CardW),ch=_l.L(UiLayout.CardH),border=Math.Max(1,Math.Round(_l.L(2)));
        int edge=p==null?CardEdgeEmpty:LobbyUiRules.Mix(LobbyPalette.Rgb(color),CardFace,0.6);
        Frame(g,0,0,cw,ch,_l.L(8),edge,CardFace,border);
        double nickW=_l.L(UiLayout.CardW-2*UiLayout.NickPad);
        if(p==null)
        {
            var wait=Text(c.Front,LobbyText.Get(LobbyUiRules.EmptyKey(c.Index)),HintColor,UiLayout.SizeWait,nickW);
            Put(wait,cw/2-TW(wait)/2,_l.L(UiLayout.WaitTop));
            c.Dots=Text(c.Front,"",HintColor,UiLayout.SizeDots,0);
            return;
        }
        // role tag (top left) with a plate measured from its text
        var tag=Text(c.Front,LobbyText.Get(LobbyUiRules.RoleKey(p.IsHost,p.IsYou)),TagInk,UiLayout.SizeTag,cw-_l.L(UiLayout.TagX+30+12));
        double tx=_l.L(UiLayout.TagX),ty=_l.L(UiLayout.TagY),tw=TW(tag)+_l.L(12),th=TH(tag)+_l.L(2);
        Round(g,tx,ty,tw,th,_l.L(4),TagFace);
        Put(tag,tx+_l.L(6),ty+(th-TH(tag))/2);
        double dr=_l.L(UiLayout.DotR);
        Circle(g,cw-_l.L(UiLayout.DotRight)-dr,_l.L(UiLayout.DotTop)+dr,dr,LobbyPalette.Rgb(color));
        // nickname: game charset choice for peer text (LeaderboardPanel.addEntry -> autoCharset, f@6509 op24), centred
        // and ellipsized by measured width
        var nick=Text(c.Front,p.Name,Fg,UiLayout.SizeNick,nickW,nick:true);
        Put(nick,cw/2-TW(nick)/2,_l.L(UiLayout.NickTop));
        double px=_l.L(UiLayout.PillX),py=_l.L(UiLayout.PillTop),pw=cw-2*px,ph=_l.L(UiLayout.PillH);
        bool playing=!p.IsYou&&_partnerPlaying,ready=p.Ready&&!playing;
        Round(g,px,py,pw,ph,ph/2,ready?Gold:PillOff);
        var pill=Text(c.Front,LobbyText.Get(playing?"playing":ready?"ready":"notReady"),ready?GoldInk:Muted,UiLayout.SizePill,pw-_l.L(12));
        Put(pill,px+(pw-TW(pill))/2,py+(ph-TH(pill))/2);
    }

    // Body + head with the mod's own lobby helpers, called (not patched), exactly like PlaceLobbyBeheadedUnderPlayerList
    // (IL 97161-97240): CreateLobbyBeheaded -> addChild -> ApplyLobbyBeheadedSkin(.., "idle", ..) -> CreateLobbyHead
    // (same scale) -> addChild -> PositionLobbyHeadOnBone(.., -48*u, ..). Rebuilt only when the player's id, skin or head
    // changes; a body rebuilt while ready shows frame 20 at once (the seat state is kept).
    void BuildBody(Card c,LobbyPlayer p,int color)
    {
        DropBody(c);
        c.Silhouette=p==null;
        string skin=p==null||string.IsNullOrWhiteSpace(p.Skin)?"PrisonerDefault":p.Skin;
        string head=p==null||string.IsNullOrWhiteSpace(p.Head)?"BaseFlame":p.Head;
        double s=UiLayout.HeroScale(_l.K);
        var body=LobbyUiNative.CreateBody(Ui,skin,0,s);
        if(body==null&&skin!="PrisonerDefault"){skin="PrisonerDefault";body=LobbyUiNative.CreateBody(Ui,skin,0,s);}
        if(body==null)return;
        c.Body=body;
        c.BodyRoot.addChild(body);
        Put(body,_l.L(UiLayout.CardW/2),_l.L(UiLayout.FeetY)-2*s);      // pivot 0.5/0.5, feet 2 px under the centre (scroll-anim verify row 6)
        LobbyUiNative.ApplySkin(Ui,body,skin,"idle",-1,"coop-lobby");
        c.Body=body;c.Skin=skin;c.HeadId=head;c.Carry=false;c.Shown=-1;c.LastCursor=-1;
        try{c.CanCarry=body.lib?.groups?.exists("carryItem".AsHaxeString())==true;}catch{c.CanCarry=false;}
        if(c.Silhouette){LobbyUiNative.Silhouette(body);Darken(body);}else Tint(body,color);
        int before=LobbyUiNative.ActiveCount();
        var h=LobbyUiNative.CreateHead(head,s);
        LobbyUiNative.TakeEmitters(before,h,c.Fx);
        if(h==null)return;
        c.Head=h;c.BodyRoot.addChild(h);c.HeadFallback=-48*s/2.75;
        if(c.Silhouette){LobbyUiNative.DisposeEmitters(c.Fx);LobbyUiNative.Silhouette(h);Darken(h);}   // no live flames on the empty seat
        LobbyUiNative.PlaceHead(Ui,h,body,skin,c.HeadFallback,head);
    }
    static void DropBody(Card c)
    {
        LobbyUiNative.DisposeEmitters(c.Fx);
        try{c.Body?.remove();}catch{}
        try{c.Head?.remove();}catch{}
        try{c.BodyRoot?.removeChildren();}catch{}     // anything a failed build left behind
        c.Body=null;c.Head=null;c.BodyKey=null;c.Carry=false;
    }
    // Player colour: body colour multipliers (the CoopSyncFixes / CoopFrameFix body tint method, PlayerTint.cs:216)
    // The mod's silhouette (0.18,0.18,0.22, IL 97481) still reads as a lit hero under the lobby DirLighted pass (native
    // capture lobbyqa-full-01 host-alone); the empty seat of the approved mockup is a dark shape, so go darker.
    static void Darken(dc.h2d.Object o)
    {
        if(o==null)return;
        if(o is HSprite s){var v=s.color;if(v!=null){v.x=0.07;v.y=0.07;v.z=0.09;}}
        var ch=o.children;if(ch==null)return;
        for(int i=0;i<ch.length;i++)if(ch.getDyn(i) is dc.h2d.Object k)Darken(k);
    }
    static void Tint(HSprite body,int color)
    {
        var v=body?.color;if(v==null)return;
        var (r,g,b)=LobbyPalette.Multipliers(color);v.x=r;v.y=g;v.z=b;
    }

    void BuildHeader()
    {
        var players=LobbyModel.Players;
        bool steam=LobbyUiNative.Steam;
        string code="";try{code=LobbyUiNative.LobbyCode()??"";}catch{}
        LobbyPlayer host=null;foreach(var p in players)if(p.IsHost){host=p;break;}
        string mode=_hostBar ? LocalizedMode() : null;
        string second=_hostBar?LobbyText.Format("players",players.Count):host!=null?LobbyText.Format("hostedBy",host.Name):LobbyText.Get("connecting");
        if(mode!=null)second+="  |  "+LobbyText.Format("hostMode",mode);
        bool hasPairHead=_pairHead!=null;
        string sig=_hostBar+"|"+steam+"|"+second+"|"+code+"|"+_pairHead;
        if(sig==_headSig)return;
        _headSig=null;_chipItem=null;_itemsDirty=true;
        _headRoot.removeChildren();Retire(_keepHead);
        double mid=_l.X(UiLayout.StageW/2),titleMax=_l.L(400);
        if(code.Length>0)titleMax=Math.Max(_l.L(80),Math.Min(titleMax,2*(Chip(code)-mid)-_l.L(12)));   // the centred title never reaches the chip
        var title=Text(_headRoot,LobbyText.Get("title"),TitleColor,UiLayout.SizeTitle,titleMax);
        Put(title,mid-TW(title)/2,_l.Y(hasPairHead?2:UiLayout.TitleTop));
        // "LAN <dot> Players: 1 of 2": the separator is drawn (no bullet glyphs in the fonts)
        double gap=_l.L(14),max=_l.L(mode!=null?560:420);
        var a=Text(_headRoot,steam?"Steam":"LAN",Muted,UiLayout.SizeSub,0);
        var b=Text(_headRoot,second,Muted,UiLayout.SizeSub,Math.Max(_l.L(40),max-TW(a)-gap));
        double total=TW(a)+gap+TW(b),x=mid-total/2,y=_l.Y(hasPairHead?23:UiLayout.SubTop);
        Put(a,x,y);Put(b,x+TW(a)+gap,y);
        var g=new dc.h2d.Graphics(_headRoot);Circle(g,x+TW(a)+gap/2,y+TH(a)/2,Math.Max(1,_l.L(1.5)),Muted);
        if(hasPairHead)
        {
            var summary=Text(_headRoot,_pairHead,Muted,UiLayout.SizeSub,_l.L(620));
            Put(summary,mid-TW(summary)/2,_l.Y(UiLayout.CardTop-16));
        }
        for(int i=0;i<_statusLines.Length;i++)
        {
            var refusal=_hostBar&&_statusLines[i]==DeadCellsMultiplayerMod.LobbySession._hostRefusalNotice;
            var line=Text(_headRoot,_statusLines[i],refusal?RefusalColor:HintColor,UiLayout.SizeHint,_l.L(UiLayout.StageW-24));
            Put(line,mid-TW(line)/2,_l.Y(UiLayout.StageH+_l.Extra+i*UiLayout.StatusStep));
        }
        _headSig=sig;
    }
    // Steam lobby code chip, top right of the stage, apart from the cards (fixes the old card overlap, brief C4).
    // Returns its left edge in px. It ends above the subline (ChipTop+ChipH = 30 < SubTop 35).
    double Chip(string code)
    {
        var t=Text(_headRoot,LobbyText.Format("code",code),TagInk,UiLayout.SizeChip,_l.L(200));
        double cw=TW(t)+_l.L(16),ch=_l.L(UiLayout.ChipH),cx=_l.X(UiLayout.ChipRight)-cw,cy=_l.Y(UiLayout.ChipTop);
        var cg=new dc.h2d.Graphics(_headRoot);Put(cg,cx,cy);
        void Draw(bool focus){cg.clear();Frame(cg,0,0,cw,ch,_l.L(5),focus?Accent:BtnEdge,focus?FocusFace:BtnFace,Math.Max(1,Math.Round(_l.L(1.5))));}
        Draw(false);
        cg.parent.addChild(t);   // text above its plate
        Put(t,cx+(cw-TW(t))/2,cy+(ch-TH(t))/2);
        var hit=new dc.h2d.Interactive(cw,ch,_headRoot,null);Put(hit,cx,cy);
        // same action as the original card click (ConnectionUI.OnClick, IL 96772-96777), our words
        void Copy(){if(LobbyUiNative.CopyCode()){var msg=LobbyText.Get("codeCopied");Notice(msg);LobbyUiNative.Toast(msg,10,2.5);}}
        _chipItem=Item("code","",new UiRect(cx,cy,cw,ch),Copy,Draw,LobbyText.Get("codeCopy"));
        Keep(_keepHead,hit,null,null,e=>_chipItem.Press());
        return cx;
    }

    void BuildSwatches()
    {
        int local=LobbyModel.LocalId;
        bool show=LobbyColorState.CanPick&&_localCard>=0;
        var sb=new System.Text.StringBuilder().Append(show).Append('|').Append(_localCard).Append('|').Append(LobbyColorState.Revision).Append('|').Append(LobbyColorState.Pending).Append('|').Append(_otherName);
        if(show)for(int i=0;i<LobbyPalette.Count;i++)sb.Append(LobbyColorState.TakenByOther(i,local)?'x':'-');
        string sig=sb.ToString();
        if(sig==_swSig)return;
        _swSig=null;
        if(_hoverOwner is dc.h2d.Interactive)ClearHover(_hoverOwner);      // its Interactive is about to go (no onOut then)
        _swRoot.removeChildren();Retire(_keepSw);_swItems.Clear();_itemsDirty=true;
        if(show)DrawSwatches(local);
        _swSig=sig;
    }
    void DrawSwatches(int local)
    {
        int mine=LobbyColorState.ColorOf(local),pending=LobbyColorState.Pending;
        var mark=_swMark=new dc.h2d.Graphics(_swRoot);     // below the swatches
        var g=new dc.h2d.Graphics(_swRoot);
        for(int i=0;i<LobbyPalette.Count&&i<_l.Swatches.Length;i++)
        {
            var r=_l.Px(_l.Swatches[i]);double cx=r.X+r.W/2,cy=r.Y+r.H/2,rad=r.W/2;
            bool taken=LobbyColorState.TakenByOther(i,local);
            int rgb=LobbyPalette.Rgb(i);
            if(i==pending&&i!=mine){Circle(g,cx,cy,rad+_l.L(2.5),Accent);Circle(g,cx,cy,rad+_l.L(1),BgColor);}
            if(taken)
            {
                Circle(g,cx,cy,rad,LobbyUiRules.Mix(rgb,BgColor,0.3));
                int ink=LobbyUiRules.Mix(0xFFFFFF,BgColor,0.3);
                foreach(var q in LobbyUiRules.CrossSquares(cx,cy,rad,Math.Max(1,_l.L(2))))Fill(g,q.X,q.Y,q.W,q.H,ink,1);
            }
            else if(i==mine){Circle(g,cx,cy,rad,0xFFFFFF);Circle(g,cx,cy,rad-_l.L(2),rgb);}
            else Circle(g,cx,cy,rad,rgb);
            int index=i;
            var hit=new dc.h2d.Interactive(r.W,r.H,_swRoot,null);Put(hit,r.X,r.Y);
            string name=LobbyText.Get(LobbyPalette.Colors[i].Key),takenText=LobbyText.Format("colorTaken",_otherName);
            var item=Item("color",i.ToString(),r,()=>
            {
                if(taken){Notice(takenText);return;}
                LobbyColorState.Request(index);LobbyUi.PollSoon();
            },on=>
            {
                ClearHover(hit);
                if(!ReferenceEquals(mark,_swMark))return;    // these swatches were redrawn
                mark.clear();
                if(on){Circle(mark,cx,cy,rad+_l.L(4),Accent);Circle(mark,cx,cy,rad+_l.L(2.5),BgColor);}
            },taken?takenText:name);
            _swItems.Add(item);
            Keep(_keepSw,hit,e=>Safe(()=>{if(CoopMenuInput.Pointer(item))SetHover(hit,taken?takenText:name);}),e=>Safe(()=>ClearHover(hit)),e=>item.Press());
        }
    }

    void BuildMode()
    {
        string text=null;
        if(!_hostBar&&_modeLabel!=null)
        {
            text=LobbyText.Format("hostMode",LocalizedMode());
        }
        string first=text??_difficultyLabel;
        string second=_hostBar?null:text!=null?_difficultyLabel:_continueDifficulty;
        string sig=first+"\n"+second;
        if(sig==_modeSig)return;
        _modeSig=null;
        _modeRoot.removeChildren();
        if(first!=null)
            DrawModeLine(first,ModeColor,second!=null?UiLayout.ModeTop-3:UiLayout.ModeTop);
        if(second!=null)
            DrawModeLine(second,ModeColor,UiLayout.ModeTop+12);
        _modeSig=sig;
    }

    string LocalizedMode()
    {
        if(_modeLabel==null)return null;
        var key=LobbyUiRules.ModeText(_modeLabel);
        return key==null?_modeLabel:key.StartsWith("msgid:",StringComparison.Ordinal)?LobbyText.GameString(key.Substring(6))??LobbyText.Get("continue"):LobbyText.Get(key);
    }

    void DrawModeLine(string value,int color,double top)
    {
        var t=Text(_modeRoot,value,color,UiLayout.SizeMode,_l.L(UiLayout.RowWidth));
        Put(t,_l.X(UiLayout.StageW/2)-TW(t)/2,_l.Y(top));
    }

    void BuildBar()
    {
        if(_l==null)return;
        var next=Layout(out var kinds,out var rows);
        if(next.Extra!=_l.Extra){Rebuild();return;}      // another number of rows: the whole stage has another size
        _l=next;
        _barRoot.removeChildren();_btns.Clear();Retire(_keepBar);_itemsDirty=true;
        if(_hoverOwner is Btn)ClearHover(_hoverOwner);
        for(int r=0;r<rows.Count&&r<_l.Rows.Count;r++)for(int j=0;j<rows[r].Count;j++)
        {
            int idx=rows[r][j];var m=_buttons[idx];
            var b=new Btn{M=m,Kind=kinds[idx],R=_l.Px(_l.Rows[r][j])};
            b.G=new dc.h2d.Graphics(_barRoot);Put(b.G,b.R.X,b.R.Y);
            var label=ButtonLabel(b.Kind,m);
            b.T=Text(_barRoot,label,Fg,UiLayout.SizeButton,b.R.W-_l.L(UiLayout.ButtonPad));
            Put(b.T,b.R.X+(b.R.W-TW(b.T))/2,b.R.Y+(b.R.H-TH(b.T))/2);
            b.HelpText=ButtonHelp(b.Kind,m);
            if(_cut)b.HelpText=string.IsNullOrEmpty(b.HelpText)?label:label+": "+b.HelpText;     // the button shows only its start
            b.I=new dc.h2d.Interactive(b.R.W,b.R.H,_barRoot,null);Put(b.I,b.R.X,b.R.Y);
            var bb=b;
            b.Item=Item(MenuItem.SiteOf(m.OnClick),LobbyUiRules.IsReady(m.Label)?"Ready":m.Label,b.R,()=>{if(bb.M.Enabled)LobbyUi.Click(bb.M);},
                on=>{bb.Hover=false;bb.Focus=on;DrawButton(bb);ClearHover(bb);},b.HelpText);
            b.Item.Enabled=m.Enabled;b.Item.First=LobbyUiRules.IsReady(m.Label);
            b.Over=e=>Safe(()=>{if(!CoopMenuInput.Pointer(bb.Item))return;bb.Hover=true;DrawButton(bb);SetHover(bb,bb.HelpText);});
            b.Out=e=>Safe(()=>{bb.Hover=false;DrawButton(bb);ClearHover(bb);});
            b.Click=e=>bb.Item.Press();
            Keep(_keepBar,b.I,b.Over,b.Out,b.Click);
            DrawButton(b);
            _btns.Add(b);
        }
    }
    // A save of the pair takes two lines: what it holds, and when it was made. Each fits a line of the lobby at 1280x720.
    internal static string PairSummary(TwinCells.Pairs.PairManifest save, bool russian)
    {
        if (save == null) return russian ? "Новая пара" : LobbyText.Spanish ? "Nueva pareja" : "New pair";
        if (!save.HasRun) return PairLevel(save, russian);
        var difficulty = LobbyText.DifficultyName((TwinCells.Difficulty.CoopDifficulty)save.Summary.CoopDifficulty, russian);
        return $"{LobbyText.LootName(save.Summary.CoopMode, russian)} · {difficulty} · {PairLevel(save, russian)}";
    }
    internal static string PairLevel(TwinCells.Pairs.PairManifest save, bool russian) => !save.HasRun || string.IsNullOrEmpty(save.Summary.Level)
        ? (russian ? "Между забегами" : LobbyText.Spanish ? "Entre partidas" : "Between runs") : LobbyModel.Clean(LevelNames.Of(save.Summary.Level), 64);
    internal static string PairTime(TwinCells.Pairs.PairManifest save) =>
        DateTimeOffset.ParseExact(save.Summary.SavedUtc, "O", System.Globalization.CultureInfo.InvariantCulture)
            .ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    internal static string PairDetails(TwinCells.Pairs.PairManifest save, bool russian) => russian
        ? $"Стволовые клетки {save.Summary.BossCells} · Поколение {save.Generation} · {PairTime(save)}"
        : LobbyText.Spanish ? $"Células de jefe {save.Summary.BossCells} · Generación {save.Generation} · {PairTime(save)}"
        : $"Boss Cells {save.Summary.BossCells} · Generation {save.Generation} · {PairTime(save)}";

    string ButtonLabel(UiButtonKind k,LobbyUiButton m)
    {
        var key=LobbyUiRules.LabelKey(k);
        if(key==null)return m.Label;
        if(k==UiButtonKind.Ready)return LobbyText.Get(LobbyUiRules.ReadyOn(m.Label)?"readyYes":"readyNo");
        if(k==UiButtonKind.Save && m.Label == DeadCellsMultiplayerMod.LobbySession.PairMenuLabel) return m.Label;
        if(k==UiButtonKind.Save){int n=LobbyUiRules.SlotNumber(m.Label);return n>=0?LobbyText.Format("slot",n):m.Label;}
        return LobbyText.Get(key);
    }
    string ButtonHelp(UiButtonKind k,LobbyUiButton m)
    {
        // a disabled launch button says why (its captured Help is the mod's reason, IL 71680-71694)
        if(!m.Enabled)return LobbyUiRules.IsLaunch(k)&&!_allReady?LobbyText.Get("notAllReady"):m.Help;
        if(!m.OwnHelp&&k is (UiButtonKind.Custom or UiButtonKind.Invite)&&LobbyText.Spanish)
            return LobbyText.Get(k==UiButtonKind.Custom?"customHelp":"inviteHelp");
        var key=LobbyUiRules.HelpKey(k,m.OwnHelp);
        return key==null?m.Help:LobbyText.Get(key);
    }
    void DrawButton(Btn b)
    {
        bool on=b.Kind==UiButtonKind.Ready&&_localReady&&b.M.Enabled;
        int edge=b.Focus?(b.M.Enabled?Accent:FocusOffEdge):!b.M.Enabled?BtnOffEdge:on?Gold:b.Hover?Accent:BtnEdge;
        int state=(on?1:0)|(b.Hover?2:0)|(b.M.Enabled?4:0)|(b.Focus?8:0);
        if(state==b.Drawn)return;
        b.Drawn=state;
        b.G.clear();
        Frame(b.G,0,0,b.R.W,b.R.H,_l.L(6),edge,b.Focus&&b.M.Enabled?FocusFace:BtnFace,Math.Max(1,Math.Round(_l.L(b.Focus?2:1.5))));
        b.T.set_textColor(!b.M.Enabled?BtnOffText:on?GoldText:Fg);
    }

    // shorter: what to show when the whole line does not fit
    void SetHint(string text,string shorter=null)
    {
        text??="";
        if(text==_hintShown)return;
        _hintShown=null;
        _hintRoot.removeChildren();
        if(text.Length>0)
        {
            var t=Text(_hintRoot,text,HintColor,UiLayout.SizeHint,_l.L(UiLayout.StageW-40));
            if(_cut&&shorter!=null){t.remove();t=Text(_hintRoot,shorter,HintColor,UiLayout.SizeHint,_l.L(UiLayout.StageW-40));}
            Put(t,_l.X(UiLayout.StageW/2)-TW(t)/2,_l.Y(UiLayout.HintTop+_l.Extra));
        }
        _hintShown=text;
    }
    void SetHover(object owner,string text){_hoverOwner=owner;_hoverText=text;}
    void ClearHover(object owner){if(ReferenceEquals(owner,_hoverOwner)){_hoverOwner=null;_hoverText=null;}}

    // ---- primitives ------------------------------------------------------------------------------------------
    // Text measured in px: the Haxe getters h2d.Text.get_textWidth / get_textHeight (findex 3389 / 3388, bound by
    // MethodInfo in LobbyUiNative, not the same-signature raw field accessor) times the scale ui.Text.onResize set
    // (f@3413). customScale gives a line box of size*1.2 mockup px; too wide: shrink to 80 %, then ellipsize
    // (nicknames: ellipsize only).
    bool _cut;    // the last text did not fit and was ellipsized
    dc.ui.Text Text(dc.h2d.Object parent,string s,int color,double size,double maxW,bool nick=false)
    {
        s??="";_cut=false;
        var t=LobbyUiNative.MakeText(s,color,parent);
        double cs=size*UiLayout.LineFactor*_l.K/_unit;
        t.customScale=cs;
        if(nick)t.autoCharset(s.AsHaxeString());else t.onResize();     // autoCharset ends with onResize (Text.hx:196-197)
        if(maxW>0&&TW(t)>maxW)
        {
            if(!nick){double f=LobbyUiRules.FitFactor(TW(t),maxW,0.8);if(f<1){t.customScale=cs*f;t.onResize();}}
            if(TW(t)>maxW+0.5){_cut=true;var fit=LobbyUiRules.Ellipsize(s,c=>{t.set_text(c.AsHaxeString());return TW(t);},maxW);t.set_text(fit.AsHaxeString());}
        }
        return t;
    }
    static double TW(dc.ui.Text t)=>LobbyUiNative.TextWidth(t)*t.scaleX;
    static double TH(dc.ui.Text t)=>LobbyUiNative.TextHeight(t)*t.scaleY;
    // x / y are raw field writes in the proxy (h2d.Object.set_x is inlined in the game), so the transform must be
    // flagged as the mod does after moving a head (PositionLobbyHeadOnBone set_posChanged, IL 99246-99248)
    static void Put(dc.h2d.Object o,double x,double y){o.x=x;o.y=y;o.posChanged=true;}
    void Round(dc.h2d.Graphics g,double x,double y,double w,double h,double r,int c)=>LobbyUiNative.RoundRect(g,x,y,w,h,r,c,1.0);
    void Frame(dc.h2d.Graphics g,double x,double y,double w,double h,double r,int edge,int face,double b)
    {
        Round(g,x,y,w,h,r,edge);
        Round(g,x+b,y+b,w-2*b,h-2*b,Math.Max(0,r-b),face);
    }
    static void Fill(dc.h2d.Graphics g,double x,double y,double w,double h,int color,double alpha)
    {
        int c=color;double a=alpha;
        g.beginFill(Ref<int>.From(ref c),Ref<double>.From(ref a));g.drawRect(x,y,w,h);g.endFill();
    }
    static void Circle(dc.h2d.Graphics g,double cx,double cy,double r,int color)
    {
        if(!(r>0))return;
        int c=color;double a=1;
        g.beginFill(Ref<int>.From(ref c),Ref<double>.From(ref a));g.drawCircle(cx,cy,r,Ref<int>.Null);g.endFill();
    }
    static void Keep(List<HlAction<dc.hxd.Event>> keep,dc.h2d.Interactive i,HlAction<dc.hxd.Event> over,HlAction<dc.hxd.Event> @out,HlAction<dc.hxd.Event> click)
    {
        if(over!=null){i.onOver=over;keep.Add(over);}
        if(@out!=null){i.onOut=@out;keep.Add(@out);}
        if(click!=null){i.onClick=click;keep.Add(click);}
    }
    // called right after the section's root lost its children (their Interactives left the scene, so the scene sends
    // them no more events: h2d Interactive.onRemove -> Scene.removeEventTarget)
    void Retire(List<HlAction<dc.hxd.Event>> keep){_retired.AddRange(keep);keep.Clear();}
    // Interactive callbacks run inside the game's event dispatch: nothing may escape into it.
    static void Safe(Action a){try{a();}catch(Exception e){LobbyUi.Fault(e);}}
}
