using System;
using System.Collections.Generic;

// Managed checks of LobbyUiRules (no game types). Test-Managed.ps1 -Only LobbyUi
public static class LobbyUiChecks
{
    static int _fail;
    static void Ok(bool c,string what){if(!c){_fail++;Console.WriteLine("FAIL: "+what);}}
    public static int Run()
    {
        _fail=0;
        Layout();Buttons();Ellipsis();Anim();Cards();Helpers();
        PageMatch();PageLayout();PageText();
        return _fail;
    }

    // ---- Multiplayer pages ---------------------------------------------------------------------------------------
    static UiPageExpect Two(UiPageKind k,string a,string b)=>new UiPageExpect{Kind=k,Infos=new[]{"T","S"},Choices=new[]{a,b},Back="Назад"};
    static UiPageExpect Join()=>new UiPageExpect{Kind=UiPageKind.JoinTransport,Infos=new[]{"Join a session","Friends below","No friends"},Choices=new[]{"Lan join"},
        Tail=new[]{"Open Steam friends","Join by Steam lobby code (fallback)"},FriendSuffix=" - Join",Back="Back"};
    static UiPageExpect Lan(bool host)=>new UiPageExpect{Kind=UiPageKind.LanSetup,Host=host,Infos=new[]{host?"LAN host setup":"LAN join setup",host?"Share":"Enter"},
        FieldPrefixes=new[]{"Имя: ","IP: ","Port: "},Primary=host?"Host":"Join",Back="Back"};
    static bool[] F(int n,params int[] on){var f=new bool[n];foreach(var i in on)f[i]=true;return f;}
    static void PageMatch()
    {
        // two-choice pages: exact labels in the release order, nothing else
        var hub=Two(UiPageKind.Hub,"Создать лобби","Присоединиться к лобби");
        var p=LobbyUiPageRules.Match(hub,new[]{"Создать лобби","Присоединиться к лобби","Назад"},F(3),new[]{"T","S"});
        Ok(p!=null&&p.Items.Count==3&&p.Items[0].Role==UiItemRole.Choice&&p.Items[1].Slot==1&&p.Items[2].Role==UiItemRole.Back&&p.Items[2].Button==2,"hub matches");
        Ok(LobbyUiPageRules.Match(hub,new[]{"Присоединиться к лобби","Создать лобби","Назад"},F(3),new[]{"T","S"})==null,"hub: swapped order refused");
        Ok(LobbyUiPageRules.Match(hub,new[]{"Создать лобби","Присоединиться к лобби","Назад","Extra"},F(4),new[]{"T","S"})==null,"hub: an extra button refused");
        Ok(LobbyUiPageRules.Match(hub,new[]{"Создать лобби","Присоединиться к лобби","Назад"},F(3,1),new[]{"T","S"})==null,"hub: a field-style button refused");
        Ok(LobbyUiPageRules.Match(hub,new[]{"Создать лобби","Присоединиться к лобби","Назад"},F(3),new[]{"T","other"})==null,"hub: other info refused");
        Ok(LobbyUiPageRules.Match(hub,new[]{"Создать лобби","Присоединиться к лобби","Назад"},F(3),new[]{"T"})==null,"hub: missing info refused");
        Ok(LobbyUiPageRules.Match(new UiPageExpect{Kind=UiPageKind.Hub,Infos=new[]{"T","S"},Choices=new[]{"a","b"},Back=null},new[]{"a","b",null},F(3),new[]{"T","S"})==null,"unknown back label (null) refused");
        Ok(LobbyUiPageRules.Match(Two(UiPageKind.SteamHostMode,"f","p"),new[]{"f","p","Назад"},F(3),new[]{"T","S"})?.Kind==UiPageKind.SteamHostMode,"steam mode matches");
        Ok(LobbyUiPageRules.Match(null,new[]{"a"},F(1),new[]{"T","S"})==null&&LobbyUiPageRules.Match(hub,null,F(0),new[]{"T","S"})==null,"null inputs refused");
        // join page: friend run of any length, info variant must agree with the friend count
        var j=Join();
        p=LobbyUiPageRules.Match(j,new[]{"Lan join","Open Steam friends","Join by Steam lobby code (fallback)","Back"},F(4),new[]{"Join a session","No friends"});
        Ok(p!=null&&p.Friends==0&&p.SubVariant==1&&p.Items.Count==4,"join without friends");
        Ok(LobbyUiPageRules.Match(j,new[]{"Lan join","Open Steam friends","Join by Steam lobby code (fallback)","Back"},F(4),new[]{"Join a session","Friends below"})==null,"join: 'friends below' with no friends refused");
        var labels=new List<string>{"Lan join"};for(int i=0;i<11;i++)labels.Add("Друг "+i+" - Join");labels.AddRange(new[]{"Open Steam friends","Join by Steam lobby code (fallback)","Back"});
        p=LobbyUiPageRules.Match(j,labels,F(labels.Count),new[]{"Join a session","Friends below"});
        Ok(p!=null&&p.Friends==11&&p.SubVariant==0,"join with 11 friends");
        var fr=new List<UiPageItem>(p?.Of(UiItemRole.Friend)??new UiPageItem[0]);
        Ok(fr.Count==11&&fr[0].Value=="Друг 0"&&fr[10].Button==11&&fr[10].Slot==10,"friend names without the suffix, in order");
        var ch=new List<UiPageItem>(p?.Of(UiItemRole.Choice)??new UiPageItem[0]);
        Ok(ch.Count==3&&ch[0].Button==0&&ch[1].Button==12&&ch[1].Slot==1&&ch[2].Button==13&&ch[2].Slot==2,"join choices: LAN, Steam friends, code");
        Ok(LobbyUiPageRules.Match(j,new[]{"Lan join","Someone","Open Steam friends","Join by Steam lobby code (fallback)","Back"},F(5),new[]{"Join a session","Friends below"})==null,"join: a middle button without the suffix refused");
        Ok(LobbyUiPageRules.Match(j,new[]{"Lan join"," - Join","Open Steam friends","Join by Steam lobby code (fallback)","Back"},F(5),new[]{"Join a session","Friends below"})==null,"join: a friend label that is only the suffix refused");
        Ok(LobbyUiPageRules.Match(j,new[]{"Lan join","Join by Steam lobby code (fallback)","Open Steam friends","Back"},F(4),new[]{"Join a session","No friends"})==null,"join: tail order checked");
        // LAN setup: three field blocks with the mod's prefixes, Host|Join, Back
        p=LobbyUiPageRules.Match(Lan(true),new[]{"Имя: QAHost","IP: 127.0.0.1","Port: 28497","Host","Back"},F(5,0,1,2),new[]{"LAN host setup","Share"});
        Ok(p!=null&&p.Host&&p.Items.Count==5&&p.Items[0].Value=="QAHost"&&p.Items[2].Value=="28497"&&p.Items[3].Role==UiItemRole.Primary,"LAN host matches with values");
        Ok(LobbyUiPageRules.Match(Lan(true),new[]{"Имя: ","IP: ","Port: 0","Host","Back"},F(5,0,1,2),new[]{"LAN host setup","Share"})?.Items[0].Value=="","empty field value kept empty");
        Ok(LobbyUiPageRules.Match(Lan(false),new[]{"Имя: a","IP: b","Port: c","Host","Back"},F(5,0,1,2),new[]{"LAN join setup","Enter"})==null,"LAN join: Host label refused");
        Ok(LobbyUiPageRules.Match(Lan(true),new[]{"Имя: a","IP: b","Port: c","Host","Back"},F(5,0,1),new[]{"LAN host setup","Share"})==null,"LAN: a field that is not field style refused");
        Ok(LobbyUiPageRules.Match(Lan(true),new[]{"Name: a","IP: b","Port: c","Host","Back"},F(5,0,1,2),new[]{"LAN host setup","Share"})==null,"LAN: wrong prefix refused");
        // keys: every role and slot of every page has a label and a help key
        foreach(UiPageKind k in Enum.GetValues(typeof(UiPageKind)))
        {
            if(k==UiPageKind.None)continue;
            foreach(bool host in new[]{true,false})
            {
                Ok(LobbyUiPageRules.TitleKey(k,host)!=null&&LobbyUiPageRules.SubKey(k,host,0)!=null&&LobbyUiPageRules.SubKey(k,host,1)!=null,"title/sub keys "+k);
                for(int s=0;s<UiPageLayout.ChoiceCount(k);s++)Ok(LobbyUiPageRules.LabelKey(k,host,UiItemRole.Choice,s)!=null&&LobbyUiPageRules.HelpKey(k,host,UiItemRole.Choice,s)!=null,"choice keys "+k+" "+s);
                Ok(LobbyUiPageRules.HelpKey(k,host,UiItemRole.Back,0)!=null,"back help key "+k);
            }
        }
        for(int s=0;s<3;s++)Ok(LobbyUiPageRules.LabelKey(UiPageKind.LanSetup,true,UiItemRole.Field,s)!=null&&LobbyUiPageRules.HelpKey(UiPageKind.LanSetup,true,UiItemRole.Field,s)!=null,"field keys "+s);
        Ok(LobbyUiPageRules.LabelKey(UiPageKind.LanSetup,true,UiItemRole.Primary,0)=="startHost"&&LobbyUiPageRules.LabelKey(UiPageKind.LanSetup,false,UiItemRole.Primary,0)=="connect","primary keys by role");
        Ok(LobbyUiPageRules.LabelKey(UiPageKind.Hub,true,UiItemRole.Choice,2)==null&&LobbyUiPageRules.LabelKey(UiPageKind.None,true,UiItemRole.Choice,0)==null,"no key outside a page's slots");
    }

    static void PageLayout()
    {
        var sizes=new[]{(1280.0,720.0),(1920.0,1080.0),(800.0,600.0),(2560.0,1080.0),(640.0,480.0),(3840.0,2160.0),(1366.0,768.0),(1000.0,1400.0),(320.0,200.0)};
        var kinds=new[]{UiPageKind.Hub,UiPageKind.HostTransport,UiPageKind.SteamHostMode,UiPageKind.JoinTransport,UiPageKind.LanSetup};
        foreach(var (w,h) in sizes)foreach(var k in kinds)foreach(int friends in k==UiPageKind.JoinTransport?new[]{0,1,3,4,5,8,9,17,40}:new[]{0})
        for(int page=-1;page<=(friends+3)/4+1;page++)
        {
            var l=UiPageLayout.Compute(w,h,k,friends,page);
            string tag=$"{k} {w}x{h} friends={friends} page={page}";
            var all=new List<UiRect>(l.All());
            foreach(var m in all){Ok(m.Inside(UiLayout.StageW,UiLayout.StageH)&&m.W>0&&m.H>0,"inside stage "+m+" "+tag);Ok(l.Px(m).Inside(w,h),"inside window "+l.Px(m)+" "+tag);}
            for(int i=0;i<all.Count;i++)for(int q=i+1;q<all.Count;q++)
            {
                if(l.Empty.W>0&&(all[i].Equals(l.Empty)||all[q].Equals(l.Empty))&&(l.Rows.Contains(all[i])||l.Rows.Contains(all[q])))continue;
                Ok(!all[i].Overlaps(all[q]),$"apart {all[i]} / {all[q]} {tag}");
            }
            Ok(l.Choices.Count==UiPageLayout.ChoiceCount(k)&&l.Bottom.Length==UiPageLayout.BottomCount(k),"counts "+tag);
            Ok(l.Bottom.Length==0||Math.Abs(l.Bottom[0].Y-UiLayout.BottomRowTop)<0.001,"exit in the lobby's bottom row "+tag);
            if(k==UiPageKind.LanSetup)Ok(l.Wells.Count==3&&l.Captions.Count==3&&l.Captions[0].Bottom<=l.Wells[0].Y,"three fields, caption above its well "+tag);
            if(k==UiPageKind.JoinTransport)
            {
                Ok(l.Rows.Count<=UiPageLayout.PerPage&&l.Rows.Count==l.Shown,"rows per page "+tag);
                Ok(l.Pager==(friends>UiPageLayout.PerPage),"pager only when needed "+tag);
                Ok(l.Page>=0&&l.Page<l.Pages&&(friends==0||l.Shown>0),"page clamped, never empty "+tag);
                Ok((friends==0)==(l.Empty.W>0),"empty plate only without friends "+tag);
                foreach(var r in l.Rows)Ok(r.Bottom<=UiLayout.BottomRowTop&&(!l.Pager||r.Bottom<=l.Prev.Y),"rows above pager and exit "+tag);
            }
        }
        // every friend appears on exactly one page
        foreach(int n in new[]{0,1,4,5,12,13,33})
        {
            var seen=new int[n];int pages=UiPageLayout.Compute(1280,720,UiPageKind.JoinTransport,n,0).Pages;
            for(int pg=0;pg<pages;pg++){var l=UiPageLayout.Compute(1280,720,UiPageKind.JoinTransport,n,pg);for(int i=0;i<l.Shown;i++)seen[l.First+i]++;}
            bool once=true;foreach(var s in seen)if(s!=1)once=false;
            Ok(once&&pages==Math.Max(1,(n+3)/4),"each of "+n+" friends on exactly one of "+pages+" pages");
        }
        var pgn=LobbyUiRules.Paginate(9,4,7);Ok(pgn==(2,3,8,1),"paginate clamps a page beyond the end "+pgn);
        pgn=LobbyUiRules.Paginate(0,4,3);Ok(pgn==(0,1,0,0),"paginate empty "+pgn);
        pgn=LobbyUiRules.Paginate(8,4,-2);Ok(pgn==(0,2,0,4),"paginate negative page "+pgn);
        // arrows: inside their box, columns shrink towards the tip
        foreach(bool right in new[]{true,false})
        {
            var a=LobbyUiRules.Arrow(10,20,12,16,right,6);
            bool inside=true,shrink=true;double last=double.MaxValue;
            foreach(var r in a){if(r.X<10-1e-9||r.Right>22+1e-9||r.Y<20-1e-9||r.Bottom>36+1e-9)inside=false;if(r.H>last+1e-9)shrink=false;last=r.H;}
            Ok(a.Count==6&&inside&&shrink,"arrow inside its box and narrowing to the tip ("+(right?"right":"left")+")");
            Ok(right?a[0].X<a[5].X:a[0].X>a[5].X,"arrow points "+(right?"right":"left"));
        }
        // the mockup 1:1: two tiles centred, three tiles centred, list centred
        var m1=UiPageLayout.Compute(640,384,UiPageKind.Hub,0,0);
        Ok(m1.K==1&&Math.Abs((m1.Choices[0].X+m1.Choices[1].Right)/2-320)<0.01,"two tiles centred");
        var m2=UiPageLayout.Compute(640,384,UiPageKind.JoinTransport,9,1);
        Ok(Math.Abs((m2.Choices[0].X+m2.Choices[2].Right)/2-320)<0.01&&Math.Abs(m2.Rows[0].CenterX-320)<0.01&&m2.First==4&&m2.Shown==4,"three tiles and list centred, page 2 of 9 friends");
        var m3=UiPageLayout.Compute(640,384,UiPageKind.LanSetup,0,0);
        Ok(m3.Bottom.Length==2&&m3.Wells[2].Bottom<UiLayout.BottomRowTop,"LAN fields above the bottom row");
    }

    static void PageText()
    {
        Ok(LobbyUiPageRules.UseOwnText("ru")&&LobbyUiPageRules.UseOwnText("en")&&!LobbyUiPageRules.UseOwnText("de")&&!LobbyUiPageRules.UseOwnText("zh"),"own text in en/ru only");
        Ok(LobbyUiPageRules.Pick(true,"ours","theirs")=="ours"&&LobbyUiPageRules.Pick(false,"ours","theirs")=="theirs"&&LobbyUiPageRules.Pick(false,"ours","  ")=="ours","pick");
        Ok(LobbyUiPageRules.Plain("No friends — list refreshes…")=="No friends - list refreshes...","dash and ellipsis replaced");
        Ok(LobbyUiPageRules.Plain("a b «c» {x}\n")=="a b \"c\" x","nbsp, guillemets, braces, controls");
        Ok(LobbyUiPageRules.Plain(null)==""&&LobbyUiPageRules.Value(null)=="","null text");
        Ok(LobbyUiPageRules.Value(" Ник{1}\t ")=="Ник1"&&LobbyUiPageRules.Value("192.0.2.10")=="192.0.2.10","field values keep the text, drop markup and controls");
        Ok(LobbyUiPageRules.Caption("Username: ")=="Username"&&LobbyUiPageRules.Caption("Имя пользователя:")=="Имя пользователя"&&LobbyUiPageRules.Caption("端口：")=="端口"&&LobbyUiPageRules.Caption(null)=="","captions without the colon");
    }

    static void Layout()
    {
        var sizes=new[]{(1280.0,720.0),(1920.0,1080.0),(800.0,600.0),(2560.0,1080.0),(640.0,480.0),(3840.0,2160.0),(1366.0,768.0),(1000.0,1400.0)};
        var shapes=new[]{new[]{3,4},new[]{3,3},new[]{3},new[]{0},new[]{3,5},new int[0]};
        foreach(var (w,h) in sizes)foreach(var rows in shapes)foreach(int local in new[]{0,1})
        {
            var l=UiLayout.Compute(w,h,rows,local);
            string tag=$"{w}x{h} rows=[{string.Join(",",rows)}] local={local}";
            Ok(l.K>0,"k>0 "+tag);
            var all=new List<(string,UiRect)>{("title",l.Title),("sub",l.Sub),("hint",l.Hint),("mode",l.Mode),("card0",l.Cards[0]),("card1",l.Cards[1])};
            for(int i=0;i<6;i++)all.Add(("sw"+i,l.Swatches[i]));
            for(int r=0;r<l.Rows.Count;r++)for(int i=0;i<l.Rows[r].Length;i++)all.Add(($"b{r}.{i}",l.Rows[r][i]));
            foreach(var (n,m) in all)
            {
                var px=l.Px(m);
                Ok(m.Inside(UiLayout.StageW,UiLayout.StageH),$"{n} inside stage {m} {tag}");
                Ok(px.Inside(w,h),$"{n} inside window {px} {tag}");
                Ok(m.W>0&&m.H>0,$"{n} has size {tag}");
            }
            Ok(!l.Cards[0].Overlaps(l.Cards[1]),"cards apart "+tag);
            Ok(Math.Abs((l.Cards[0].X+l.Cards[1].Right)/2-UiLayout.StageW/2)<0.01,"cards centred "+tag);
            // buttons never overlap each other, the cards, the swatches, the hint or the title rows
            var buttons=new List<UiRect>();foreach(var row in l.Rows)buttons.AddRange(row);
            for(int i=0;i<buttons.Count;i++)
            {
                for(int j=i+1;j<buttons.Count;j++)Ok(!buttons[i].Overlaps(buttons[j]),$"button {i}/{j} apart {tag}");
                Ok(!buttons[i].Overlaps(l.Cards[0])&&!buttons[i].Overlaps(l.Cards[1]),$"button {i} clear of cards {tag}");
                Ok(!buttons[i].Overlaps(l.Hint),$"button {i} clear of hint {tag}");
                foreach(var s in l.Swatches)Ok(!buttons[i].Overlaps(s),$"button {i} clear of swatches {tag}");
            }
            foreach(var s in l.Swatches){Ok(!s.Overlaps(l.Cards[0])&&!s.Overlaps(l.Cards[1]),"swatch clear of cards "+tag);Ok(s.X>=l.Cards[local].X&&s.Right<=l.Cards[local].Right,"swatches under the local card "+tag);}
            Ok(!l.Title.Overlaps(l.Sub)&&!l.Sub.Overlaps(l.Cards[0]),"header rows apart "+tag);
            Ok(l.Cards[0].Bottom<=UiLayout.SwatchTop,"swatches below cards "+tag);
            Ok(l.Mode.Bottom<=UiLayout.BottomRowTop&&l.Mode.Y>=UiLayout.SwatchTop+UiLayout.SwatchSize,"client mode line between swatches and the bottom row "+tag);
            // the stage keeps the mockup aspect and is centred
            Ok(Math.Abs(l.Ox*2+UiLayout.StageW*l.K-w)<0.01&&Math.Abs(l.Oy*2+UiLayout.StageH*l.K-h)<0.01,"stage centred "+tag);
        }
        // mockup positions at 1:1
        var mk=UiLayout.Compute(640,384,new[]{3,3},0);
        Ok(mk.K==1&&mk.Cards[0].X==120&&mk.Cards[1].X==340,"mockup card x 120/340");
        Ok(mk.Rows[0][0].X==80&&mk.Rows[0][1].X==245&&mk.Rows[0][2].X==410&&mk.Rows[0][0].Y==300&&mk.Rows[1][0].Y==332,"mockup button grid");
        Ok(Math.Abs(mk.Swatches[0].X-(120+(180-148)/2.0))<0.01,"mockup swatch x0");
        var four=UiLayout.Row(4,332);Ok(four[0].X>=80&&four[3].Right<=560.001,"four buttons fit the row");
        Ok(UiLayout.HeroScale(2.8125)==5.75&&UiLayout.HeroScale(0.3)==1&&UiLayout.HeroScale(1.875)==3.75,"hero scale steps");
    }

    static void Buttons()
    {
        var host6=new[]{"Continue (Normal Mode)","Normal Mode","Custom Mode","Ready: Off","Сохранение: слот 1","Вернуться"};
        var k=LobbyUiRules.Classify(true,host6);
        Ok(k[0]==UiButtonKind.Continue&&k[1]==UiButtonKind.Start&&k[2]==UiButtonKind.Custom&&k[3]==UiButtonKind.Ready&&k[4]==UiButtonKind.Save&&k[5]==UiButtonKind.Back,"host LAN by position");
        var host7=new[]{"Continue (Custom Mode)","Normal Mode","Custom Mode","Ready: On","Save: Slot 2","Пригласить","Back"};
        k=LobbyUiRules.Classify(true,host7);
        Ok(k[5]==UiButtonKind.Invite&&k[6]==UiButtonKind.Back&&k[4]==UiButtonKind.Save,"host Steam by position");
        k=LobbyUiRules.Classify(false,new[]{"Ready: On","Save: Slot 1","Отключиться"});
        Ok(k[0]==UiButtonKind.Ready&&k[1]==UiButtonKind.Save&&k[2]==UiButtonKind.Disconnect,"client by position");
        // unexpected shape: by label, unknown extras kept, the exit only by the mod's own exit label
        k=LobbyUiRules.Classify(true,new[]{"Ready: Off","Something new","Save: Slot 1","Назад"},"Назад");
        Ok(k[0]==UiButtonKind.Ready&&k[1]==UiButtonKind.Unknown&&k[2]==UiButtonKind.Save&&k[3]==UiButtonKind.Back,"host by label with an unknown button");
        k=LobbyUiRules.Classify(false,new[]{"Extra","Ready: Off","Save: Slot 1","Отключиться"},"Отключиться");
        Ok(k[0]==UiButtonKind.Unknown&&k[1]==UiButtonKind.Ready&&k[3]==UiButtonKind.Disconnect,"client by label with an extra button");
        k=LobbyUiRules.Classify(true,new[]{"Ready: Off","Save: Slot 1","Назад","Extra after back"},"Назад");
        Ok(k[2]==UiButtonKind.Back&&k[3]==UiButtonKind.Unknown,"a button after Back keeps its own label (not forced to Back)");
        k=LobbyUiRules.Classify(false,new[]{"Ready: Off","Save: Slot 1","Something"},"Отключиться");
        Ok(k[0]==UiButtonKind.Ready&&k[1]==UiButtonKind.Save&&k[2]==UiButtonKind.Unknown,"client: an unknown last button is not forced to Disconnect");
        k=LobbyUiRules.Classify(false,new[]{"Ready: On","Сохранение: слот 1","Отключиться"},"Отключиться");
        Ok(k[0]==UiButtonKind.Ready&&k[1]==UiButtonKind.Save&&k[2]==UiButtonKind.Disconnect,"client release shape with its exit label");
        k=LobbyUiRules.Classify(true,new[]{"Ready: Off","Back"},null);
        Ok(k[1]==UiButtonKind.Unknown,"exit label not known: no exit forced");
        k=LobbyUiRules.Classify(true,new[]{"Ready: Off",""},"");
        Ok(k[1]==UiButtonKind.Unknown,"empty exit label matches nothing");
        var host6en=new[]{"Continue (Normal Mode)","Normal Mode","Custom Mode","Ready: Off","Save: Slot 1","Back"};
        k=LobbyUiRules.Classify(true,host6en,"Back");
        Ok(k[0]==UiButtonKind.Continue&&k[4]==UiButtonKind.Save&&k[5]==UiButtonKind.Back,"host release shape with its exit label");
        k=LobbyUiRules.Classify(true,host6en,"Retour");
        Ok(k[0]==UiButtonKind.Continue&&k[3]==UiButtonKind.Ready&&k[4]==UiButtonKind.Save&&k[5]==UiButtonKind.Unknown,"host: a last button that is not the exit keeps its own label");
        var host7Extra=new[]{"Continue (Normal Mode)","Normal Mode","Custom Mode","Ready: Off","Save: Slot 1","Back","Extra"};
        k=LobbyUiRules.Classify(true,host7Extra,"Back");
        Ok(k[5]==UiButtonKind.Back&&k[6]==UiButtonKind.Unknown,"host: an extra after Back in a 7-button list is not taken for Back");
        Ok(LobbyUiRules.Classify(true,new string[0]).Length==0,"no buttons");
        k=LobbyUiRules.Classify(true,host7);
        var rows=LobbyUiRules.Rows(true,k);
        Ok(rows.Count==2&&rows[0].Count==3&&rows[1].Count==4&&rows[0][0]==0&&rows[1][0]==3&&rows[1][3]==6,"host rows launch / actions");
        rows=LobbyUiRules.Rows(false,LobbyUiRules.Classify(false,new[]{"Ready: On","Save: Slot 1","Отключиться"}));
        Ok(rows.Count==1&&rows[0].Count==3,"client one row");
        var many=new List<UiButtonKind>();for(int i=0;i<8;i++)many.Add(UiButtonKind.Unknown);
        rows=LobbyUiRules.Rows(true,many);Ok(rows.Count==2&&rows[0].Count==5&&rows[1].Count==3,"overflow wraps at 5");
        Ok(LobbyUiRules.SlotNumber("Save: Slot 12")==12&&LobbyUiRules.SlotNumber("Сохранение: слот 3")==3&&LobbyUiRules.SlotNumber("存档：槽位 2")==2&&LobbyUiRules.SlotNumber("Save")==-1,"slot number");
        Ok(LobbyUiRules.LabelKey(UiButtonKind.Unknown)==null&&LobbyUiRules.LabelKey(UiButtonKind.Ready)=="ready"&&LobbyUiRules.HelpKey(UiButtonKind.Custom)==null,"label/help keys");
        Ok(LobbyUiRules.SelectedMode("Selected mode: Continue (Normal Mode)")=="Continue (Normal Mode)"&&LobbyUiRules.SelectedMode("Transport: LAN")==null,"selected mode parse");
        Ok(LobbyUiRules.ModeText("Normal Mode")=="normalMode"&&LobbyUiRules.ModeText("Continue (Custom Mode)")=="msgid:Continuer (mode personnalisé)"&&LobbyUiRules.ModeText("x")==null,"mode text");
    }

    static void Ellipsis()
    {
        Func<string,double> mono=s=>s.Length*7.0;
        Ok(LobbyUiRules.Ellipsize("Short",mono,100)=="Short","fits unchanged");
        var e=LobbyUiRules.Ellipsize("AVeryLongNicknameThatGoesOnAndOn",mono,100);
        Ok(e.EndsWith("...")&&mono(e)<=100&&e.Length==14,"ellipsized to the max ("+e+")");
        Ok(LobbyUiRules.Ellipsize("Word word word word",mono,56)=="Word...","trailing space trimmed before the dots");
        Ok(LobbyUiRules.Ellipsize("Abcdef",mono,21)=="...","only the dots fit");
        Ok(LobbyUiRules.Ellipsize("Abcdef",mono,10)=="","nothing fits");
        Ok(LobbyUiRules.Ellipsize("",mono,10)==""&&LobbyUiRules.Ellipsize(null,mono,10)=="","empty input");
        // proportional widths: still never above the max
        Func<string,double> prop=s=>{double w=0;foreach(char c in s)w+=c=='W'?12:c=='i'?3:7;return w;};
        foreach(var s in new[]{"WWWWWWWWWWWWWWWWWW","iiiiiiiiiiiiiiiiiiiiiiiiiiiiii","Привет, мир, длинный ник"})
            for(double max=20;max<200;max+=13){var r=LobbyUiRules.Ellipsize(s,prop,max);Ok(prop(r)<=max,"proportional fit "+s+" "+max);}
        Ok(LobbyUiRules.FitFactor(100,80,0.8)==0.8&&LobbyUiRules.FitFactor(100,90,0.8)==0.9&&LobbyUiRules.FitFactor(50,80,0.8)==1,"fit factor");
    }

    static void Anim()
    {
        var a=UiReadyAnim.Initial(false);Ok(a.Pose==UiPose.Idle&&!a.Carry,"initial not ready = idle");
        var b=UiReadyAnim.Initial(true);Ok(b.Pose==UiPose.Held&&b.Frame==20,"initial ready = held at 20 (no animation on first sight or rebuild)");
        a.SetReady(true);Ok(a.Pose==UiPose.Raising&&a.Frame==0,"ready starts the raise at 0");
        int last=0;bool mono=true;
        for(int i=0;i<60&&a.Pose==UiPose.Raising;i++){a.Step(1/60.0);if(a.Frame<last)mono=false;if(a.Frame-last>1)mono=false;last=a.Frame;}
        Ok(mono,"raise steps one frame at a time, upwards");
        Ok(a.Pose==UiPose.Held&&a.Frame==20,"raise ends held at 20");
        var t=UiReadyAnim.Initial(false);t.SetReady(true);double time=0;while(t.Pose==UiPose.Raising&&time<5){t.Step(1/60.0);time+=1/60.0;}
        Ok(Math.Abs(time-20/30.0)<0.05,"raise takes 20 frames at 30 fps ("+time+")");
        for(int i=0;i<100;i++)a.Step(1/60.0);Ok(a.Pose==UiPose.Held&&a.Frame==20,"held stays at 20");
        a.SetReady(true);Ok(a.Pose==UiPose.Held,"ready again while held: no change");
        a.SetReady(false);Ok(a.Pose==UiPose.Lowering&&a.Frame==20,"not ready lowers from 20");
        last=20;mono=true;
        for(int i=0;i<120&&a.Pose==UiPose.Lowering;i++){a.Step(1/60.0);if(a.Frame>last||last-a.Frame>1)mono=false;last=a.Frame;}
        Ok(mono&&a.Pose==UiPose.Idle&&a.Frame==0,"lowering steps down to 0, then idle");
        // toggle mid-raise: turns around at the current frame, never jumps
        var c=UiReadyAnim.Initial(false);c.SetReady(true);for(int i=0;i<16;i++)c.Step(1/60.0);int mid=c.Frame;
        Ok(mid>3&&mid<20,"mid raise frame "+mid);
        c.SetReady(false);Ok(c.Pose==UiPose.Lowering&&c.Frame==mid,"unready mid-raise lowers from the current frame");
        c.Step(1/30.0+1e-9);Ok(c.Frame==mid-1,"and goes down");
        c.SetReady(true);Ok(c.Pose==UiPose.Raising&&c.Frame==mid-1,"ready mid-lowering raises from the current frame");
        // a long hitch never skips more than 0.25 s of frames
        var d=UiReadyAnim.Initial(false);d.SetReady(true);d.Step(10);Ok(d.Frame<=8&&d.Frame>=7,"hitch clamped ("+d.Frame+")");
        var e=UiReadyAnim.Initial(false);Ok(!e.Step(1)&&!e.Step(double.NaN)&&!e.Step(-1),"idle and bad dt do nothing");
    }

    static void Cards()
    {
        var host=LobbyUiRules.PickCards(new List<(int,bool,bool)>{(1,true,true)});Ok(host==(1,0),"host alone");
        var two=LobbyUiRules.PickCards(new List<(int,bool,bool)>{(1,true,true),(2,false,false)});Ok(two==(1,2),"host + client on host");
        var cl=LobbyUiRules.PickCards(new List<(int,bool,bool)>{(1,true,false),(2,false,true)});Ok(cl==(1,2),"client screen");
        var three=LobbyUiRules.PickCards(new List<(int,bool,bool)>{(1,true,false),(2,false,false),(3,false,true)});Ok(three==(1,3),"third client sees host + self");
        var early=LobbyUiRules.PickCards(new List<(int,bool,bool)>{(2,false,true)});Ok(early==(0,2),"client before the host's lines: left empty");
        Ok(LobbyUiRules.RoleKey(true,true)=="hostYou"&&LobbyUiRules.RoleKey(true,false)=="host"&&LobbyUiRules.RoleKey(false,true)=="you"&&LobbyUiRules.RoleKey(false,false)=="player2","role keys");
        Ok(LobbyUiRules.EmptyKey(0)=="connecting"&&LobbyUiRules.EmptyKey(1)=="waiting","empty card keys");
    }

    static void Helpers()
    {
        Ok(LobbyUiRules.Dots(0)==0&&LobbyUiRules.Dots(0.5)==1&&LobbyUiRules.Dots(1.0)==2&&LobbyUiRules.Dots(1.4)==3&&LobbyUiRules.Dots(1.8)==0,"dots cycle every 0.45 s");
        Ok(LobbyUiRules.DotsText(0)==""&&LobbyUiRules.DotsText(3)==". . .","dots text");
        Ok(LobbyUiRules.Hint("h","n","s")=="h"&&LobbyUiRules.Hint(null,"n","s")=="n"&&LobbyUiRules.Hint("",null,"s")=="s"&&LobbyUiRules.Hint(null,null,null)=="","hint priority");
        Ok(LobbyUiRules.Mix(0xFFFFFF,0x000000,1)==0xFFFFFF&&LobbyUiRules.Mix(0xFFFFFF,0x000000,0)==0&&LobbyUiRules.Mix(0xFF0000,0x0000FF,0.5)==0x800080,"mix");
        var sq=LobbyUiRules.CrossSquares(0,0,9,2);
        Ok(sq.Count>=9,"cross squares count");
        bool diag=true;foreach(var s in sq){double cx=s.X+s.W/2,cy=s.Y+s.H/2;if(Math.Abs(cx+cy)>1e-6||Math.Abs(cx)>9*0.7072+2)diag=false;}
        Ok(diag,"cross squares on the -45 degree diagonal through the centre");
        Ok(sq[0].X<sq[sq.Count-1].X&&sq[0].Y>sq[sq.Count-1].Y,"cross goes from bottom-left to top-right");
    }
}
