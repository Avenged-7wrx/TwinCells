// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.en;
using dc.en.inter;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void WorldCues(Sc sc)
    {
        sc.Install(18,27);
        UseRoute(sc,true);
        UseRoute(sc,false);
    }

    private static void UseRoute(Sc sc,bool hd)
    {
        using var conn=new CancellationTokenSource();
        var sink=new ClockedRender();
        var config=new MotionSettings(hd ? HapticMode.Hd : HapticMode.Motors,true,true,100);
        using var rig=new InstalledPad(false,config,hd ? _=>sink : null);
        rig.CompleteInstall();
        rig.FrameUntil(()=>{rig.Poll();return rig.Output.ActionSession(CatalogueCue.Teleport)?.Route==
            (hd?MotionRoute.Hd:MotionRoute.Motors);},"world owner");
        using var w=new SoundWorld();
        var owner=rig.Output.ActionSession(CatalogueCue.Teleport)!;
        var ring=(MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(owner)!;
        var settings=AccessTools.Field(typeof(DualSenseOutput),"_motionSettings");
        var ghost=AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
        var hero=rig.World.Hero;var remote=Proxy<Hero>();
        var portal=Proxy<Teleport>();var destination=Proxy<Teleport>();var chest=Proxy<TreasureChest>();
        var use=rig.Handler<Hook_Teleport.hook_startTeleport>();
        var open=rig.Handler<Hook_TreasureChest.hook_open>();
        var audio=Proxy<LevelAudio>();var group=Proxy<ChannelGroup>();var channel=Proxy<Channel>();
        var view=Proxy<Viewport>();s_soundViewport=view;
        w.Value(s_heroLevel!,typeof(Level),"lAudio",audio);
        w.Value(view,typeof(Viewport),"wid",480);w.Value(view,typeof(Viewport),"hei",240);
        var ev=Proxy<Ev>();
        w.Value<Ev?>(ev,typeof(Ev),"next",null);w.Value<Entity?>(ev,typeof(Ev),"target",null);
        w.Value<dc.String?>(ev,typeof(Ev),"group",null);
        w.Value<HaxeProxy.Runtime.HlFunc<bool>?>(ev,typeof(Ev),"holdCond",null);
        using var fields=new ColdUploadGraph(rig.World);
        fields.Int(group,typeof(ChannelGroup),"mute",0);fields.DoubleField(group,typeof(ChannelGroup),"volume",1);
        fields.DoubleField(ev,typeof(Ev),"volume",1);
        foreach (var actor in new Entity[]{hero,remote,portal,destination,chest})
        {
            fields.Int(actor,typeof(Entity),"cx",actor==chest?5:0);fields.Int(actor,typeof(Entity),"cy",0);
            fields.DoubleField(actor,typeof(Entity),"xr",0);fields.DoubleField(actor,typeof(Entity),"yr",0);
        }
        var state=fields.IntegerField(chest,typeof(TreasureChest),"isOpen",0);
        state(1);sc.True(chest.isOpen,"real open getter");state(0);sc.True(!chest.isOpen,"closed");
        var (entry,ec)=hd ? w.Upload(rig,"inter","portal_use1.wav",95) : (null,null);
        var (lid,lc)=hd ? w.Upload(rig,"inter","chest_open1.wav",96) : (null,null);
        if(hd){fields.Attach(entry!);fields.Attach(lid!);}
        var loader=Proxy<Loader>();var type=Proxy<dc.hl.Class>();
        var load=hd ? rig.Handler<Hook_Loader.hook_loadCache>():null;
        var entryPath=w.Name("sfx/inter/portal_use1.wav");var lidPath=w.Name("sfx/inter/chest_open1.wav");
        var exitPath=w.Name("sfx/inter/portal_use2.wav");
        var at=hd?rig.Handler<Hook_LevelAudio.hook_playEventAt>():null;
        var batch=hd?rig.Handler<Hook_LevelAudio.hook_postUpdate>():null;
        var nominate=hd?rig.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>():null;
        var admit=hd?rig.Handler<Hook_LevelAudio.hook_canPlaySfxOn>():null;
        var play=hd?rig.Handler<Hook_Sound.hook_play>():null;
        Hook_Loader.orig_loadCache resolve=(_,path,_)=>path==lidPath?lid!:entry!;
        Hook_LevelAudio.orig_playEventAt enqueue=(_,_,_,_,_,_,_)=>ev;
        Hook_Sound.orig_play start=(_,_,_,_,_)=>channel;
        Hook_Sound.orig_play reject=(_,_,_,_,_)=>null!;
        Hook_Teleport.orig_startTeleport noop=static (_,_,_)=>{};
        Hook_TreasureChest.orig_open raise=(_,_)=>state(1);
        Hook_Teleport.orig_startTeleport enter=(_,_,_)=>{
            load!(resolve,loader,entryPath,type);
            play!(start,entry!,null,1,group,null!);
        };
        Hook_TreasureChest.orig_open unseal=(_,_)=>{
            state(1);load!(resolve,loader,lidPath,type);at!(enqueue,audio,lid!,120,0,null,null,null!);
        };
        void Channel(bool accepted)
        {
            batch!(_=>{
                nominate!((_,_)=>group,audio,ev);
                if(admit!((_,_)=>accepted,audio,group))play!(start,lid!,null,1,group,null!);
            },audio);
        }
        long now=rig.Quiet();
        void Advance(long ms=650){rig.At(now+=ms);}
        void Reset(){Advance();state(0);}
        void Expect(CatalogueCue cue,string label,SoundClip? clip=null)
        {
            if(hd)
            {
                if(cue!=CatalogueCue.None)
                {
                    bool got=ring.Take(out var item);
                    sc.True(got && item.Action==cue && item.Epoch==owner.Epoch && item.Stamp==now &&
                        item.Pan==(cue==CatalogueCue.Chest?.5f:0) && ReferenceEquals(item.Clip,clip),
                        label+" expected "+cue+" got "+item.Action+" pan="+item.Pan);
                }
                sc.True(!ring.Take(out _),label+" no extra onset");
            }
            else
            {
                bool got=SpinWait.SpinUntil(()=>rig.Wire.Any(w=>!w.Pulse.IsSilent),3000);
                var starts=rig.Wire.Where(w=>!w.Pulse.IsSilent).ToArray();
                sc.True(got && starts.Length==1 && starts[0].At==now && starts[0].Pulse==CatalogueHaptics.Motor(cue,1),label+" motor "+cue);
                now=rig.Quiet();
            }
        }
        void Silent(string label)=>Expect(CatalogueCue.None,label);
        var model=new MotionMixer();
        foreach(var role in new[]{NetRole.None,NetRole.Host,NetRole.Client})
        {
            rig.Role(role,conn);rig.Settle();rig.Poll();rig.Feedback.LocalMovement(hero);rig.Feedback.UpdateSoundView();
            now=rig.Quiet(); Reset();use(noop,portal,hero,destination);Expect(CatalogueCue.Teleport,role+" transition");
            Reset();open(raise,chest,hero);Expect(CatalogueCue.Chest,role+" lid");
            if(!hd)continue;
            open(raise,chest,hero);Silent("duplicate");
            Reset();open(static (_,_)=>{},chest,hero);Silent("no edge");
            Reset();use(noop,portal,hero,null!);Silent("no destination");
            Reset();use(enter,portal,remote,destination);open(unseal,chest,remote);Channel(true);Silent("partner");
            Reset();InteractionSync.InRemoteHapticAction=true;
            try{use(enter,portal,hero,destination);open(unseal,chest,hero);}finally{InteractionSync.InRemoteHapticAction=false;}
            Channel(true);Silent("remote action using local hero");
            Reset();ghost.SetValue(null,1);
            try{use(noop,portal,hero,destination);open(raise,chest,hero);}finally{ghost.SetValue(null,0);}
            Silent("ghost");
            Reset();settings.SetValue(rig.Output,config with { Environment=false });
            use(enter,portal,hero,destination);open(unseal,chest,hero);Channel(true);Silent("environment disabled");
            settings.SetValue(rig.Output,config);
            Reset();s_option=false;try{use(enter,portal,hero,destination);open(unseal,chest,hero);}finally{s_option=true;}
            Channel(true);Silent("option off");
            Reset();use((_,_,_)=>{load!(resolve,loader,entryPath,type);play!(start,entry!,null,0,group,null!);},
                portal,hero,destination);Silent("muted portal");
            Reset();use((_,_,_)=>{load!(resolve,loader,entryPath,type);play!(start,lid!,null,1,group,null!);},
                portal,hero,destination);Silent("foreign sound in same scope");
            Reset();open((_,_)=>{unseal(chest,hero);state(0);},chest,hero);Channel(true);Silent("request without transition");
            Reset();open((_,_)=>{state(1);load!(resolve,loader,lidPath,type);at!(enqueue,audio,lid!,120,0,0,null,null!);},
                chest,hero);Channel(true);Silent("muted chest");
            Reset();rig.Pad.Focus=0;use(enter,portal,hero,destination);open(unseal,chest,hero);Channel(true);
            rig.Pad.Focus=1;rig.Settle();rig.Poll();
            // The producer can clear the motion window synchronously while
            // the worker still reports the old motor selection. Wait for the
            // same HD session to acknowledge focus before sending a new edge.
            rig.FrameUntil(()=>rig.Output.ActionSession(CatalogueCue.Teleport)==owner,role+" restore HD focus");
            rig.Feedback.UpdateSoundView();Silent("no replay after focus loss");
            Reset();enter(portal,hero,destination);load!(resolve,loader,exitPath,type);
            play!(start,entry!,null,1,group,null!);Silent("map reveal and exit outside transition");
            Reset();use(enter,portal,hero,destination);Expect(CatalogueCue.Teleport,"UI channel",ec);
            Advance(599);use(enter,portal,hero,destination);Silent("cooldown");
            Advance(1);use(noop,portal,hero,destination);Expect(CatalogueCue.Teleport,"600 ms");
            Reset();use((_,_,_)=>{load(resolve,loader,entryPath,type);play(reject,entry!,null,1,group,null!);},
                portal,hero,destination);Silent("no UI channel");
            Reset();use((_,_,_)=>{enter(portal,hero,destination);owner.Reset();},portal,hero,destination);Silent("revoked");
            Reset();open(unseal,chest,hero);Silent("waits for level audio");Channel(true);Expect(CatalogueCue.Chest,"lid channel",lc);
            Reset();open(unseal,chest,hero);Channel(false);Silent("refused");
            Reset();open(unseal,chest,hero);owner.Reset();Channel(true);Silent("stale lid");
            Reset();use(enter,portal,hero,destination);
            model.Generation(owner.Epoch);
            model.Start(new(default,1,now,owner.Epoch,ec,HdCue.Catalogue,Delay:ec!.Trim,Action:CatalogueCue.Teleport),100);
            for(int i=0;i<12;i++)sink.Expect(sc,model,role+" portal "+i);
            Reset();open(unseal,chest,hero);Channel(true);
            model.Start(new(default,1,now,owner.Epoch,lc,HdCue.Catalogue,.5f,Delay:lc!.Trim,Action:CatalogueCue.Chest),100);
            for(int i=0;i<12;i++)sink.Expect(sc,model,role+" chest "+i);
            sc.True(!rig.Feedback.Faulted && !rig.Wire.Any(w=>!w.Pulse.IsSilent),"no fallback duplication");
        }
        if(!hd)return;
        var samples=new List<BodyMeasurement>();
        var totals=new List<(string Name,int[] Count)>();
        void Bench(string name,Action orig,Action call,CatalogueCue expected,bool pending=false)
        {
            var n=new int[1];
            void Drain()
            {
                bool got=ring.Take(out var item);
                if ((got ? item.Action : CatalogueCue.None)==expected && !ring.Take(out _) &&
                    (expected!=CatalogueCue.Teleport || item.Clip==(name=="Teleport.startTeleport.UI"?ec:null)) &&
                    rig.Feedback.HasPending(audio)==pending)n[0]++;
                if(pending)rig.Feedback.EndSoundBatch();
            }
            samples.Add(new(name,call,orig,Reset,Drain,true));totals.Add((name,n));
        }
        Bench("Teleport.startTeleport",()=>noop(portal,hero,destination),()=>use(noop,portal,hero,destination),CatalogueCue.Teleport);
        Bench("Teleport.partner",()=>noop(portal,remote,destination),()=>use(noop,portal,remote,destination),0);
        Bench("TreasureChest.open",()=>raise(chest,hero),()=>open(raise,chest,hero),CatalogueCue.Chest);
        Bench("TreasureChest.partner",()=>raise(chest,remote),()=>open(raise,chest,remote),0);
        Bench("Teleport.startTeleport.UI",()=>enter(portal,hero,destination),()=>use(enter,portal,hero,destination),CatalogueCue.Teleport);
        Bench("TreasureChest.open.audio",()=>unseal(chest,hero),()=>open(unseal,chest,hero),0,true);
        int cpu=BenchmarkProcessor();
        nint thread=GetCurrentThread();nuint mask=SetThreadAffinityMask(thread,(nuint)1<<(cpu%(8*IntPtr.Size)));
        try
        {
            long until=Stopwatch.GetTimestamp()+Stopwatch.Frequency*2;
            do{foreach(var m in samples)m.Sample(-1);}while(Stopwatch.GetTimestamp()<until);
            foreach(var t in totals)t.Count[0]=0;
            var window=new HookWindow("world",cpu);
            for(int i=0;i<100000;i++)
            {
                foreach(var m in samples)m.Sample(i);
                window.Check(i+1);
            }
            foreach(var m in samples)m.Report(sc);
            foreach(var t in totals)sc.Equal(100000,t.Count[0],t.Name+" measured results");
            int index=0,real=0;
            var cache=new BodyMeasurement("Loader.loadCache.portal",()=>load!(resolve,loader,entryPath,type),
                ()=>resolve(loader,entryPath,type),static ()=>{},static ()=>{},true);
            var ui=new BodyMeasurement("Sound.play.portal",()=>play!(start,entry!,null,1,group,null!),
                ()=>start(entry!,null,1,group,null!),static ()=>{},static ()=>{},true);
            var request=new BodyMeasurement("LevelAudio.playEventAt.chest",()=>at!(enqueue,audio,lid!,120,0,null,null,null!),
                ()=>enqueue(audio,lid!,120,0,null,null,null!),static ()=>{},static ()=>{},true);
            Hook_Teleport.orig_startTeleport observeEntry=(_,_,_)=>{cache.Sample(index);ui.Sample(index);};
            Hook_TreasureChest.orig_open observeLid=(_,_)=>{state(1);load!(resolve,loader,lidPath,type);request.Sample(index);};
            var inner=new HookWindow("world-sound",window.Cpu);
            for(index=-5000;index<100000;index++)
            {
                Reset();use(observeEntry,portal,hero,destination);open(observeLid,chest,hero);
                if(ring.Take(out var item) && item.Action==CatalogueCue.Teleport && item.Clip==ec &&
                    rig.Feedback.HasPending(audio) && index>=0)real++;
                rig.Feedback.EndSoundBatch();
                inner.Check(index+1);
            }
            cache.Report(sc);ui.Report(sc);request.Report(sc);
            sc.Equal(100000,real,"portal clip and chest pending on all sound samples");
        }
        finally{if(mask!=0)SetThreadAffinityMask(thread,mask);}
        sc.True(!rig.Feedback.Faulted,"no world faults");
    }
}
