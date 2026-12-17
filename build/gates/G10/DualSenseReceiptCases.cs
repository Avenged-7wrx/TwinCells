// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using dc;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.hxd.res;
using dc.hxd.snd;
using dc.level;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using dc.tool.weap;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;
using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    private sealed class ReceiptRig : IDisposable
    {
        internal readonly InstalledPad Pad;
        internal readonly ClockedRender Sink=new();
        internal readonly SoundWorld W;
        internal readonly ColdUploadGraph Fields;
        internal readonly MotionSession Owner;
        internal readonly MotionRing Ring;
        internal readonly MotionSettings Settings;
        internal readonly Hero Hero, Other=Proxy<Hero>();
        internal readonly LevelAudio Audio=Proxy<LevelAudio>();
        internal readonly ChannelGroup Group=Proxy<ChannelGroup>();
        internal readonly Channel Channel=Proxy<Channel>();
        internal readonly Ev Ev=Proxy<Ev>();
        private readonly Sc _sc;
        private readonly CancellationTokenSource _connection=new();
        private readonly List<BodyMeasurement> _samples=new();
        private readonly List<(string Name,int[] Good)> _counts=new();
        internal long Now;
        internal readonly bool Hd, Clips;
        internal ReceiptRig(Sc sc,bool hd,bool clips,bool warnings=false)
        {
            _sc=sc;Hd=hd;Clips=clips;
            Settings=new MotionSettings(hd ? HapticMode.Hd : HapticMode.Motors,true,true,100)
                { Sound=new(clips,true,true,true,true,0), Warnings=warnings };
            Pad=new InstalledPad(false,Settings,hd ? _=>Sink:null);
            Pad.CompleteInstall();
            Pad.FrameUntil(()=>{Pad.Poll();return Pad.Output.ActionSession(CatalogueCue.Cell)?.Route==
                (hd ? MotionRoute.Hd : MotionRoute.Motors);},"pickup owner");
            Owner=Pad.Output.ActionSession(CatalogueCue.Cell)!;
            Ring=(MotionRing)AccessTools.Field(typeof(MotionSession),"_catalogue").GetValue(Owner)!;
            W=new();Fields=new(Pad.World);
            Hero=Pad.World.Hero;
            Fields.Attach(Hero);Fields.Attach(Other);
            Fields.Int(Hero,typeof(Entity),"cx",0);Fields.Int(Hero,typeof(Entity),"cy",0);
            Fields.DoubleField(Hero,typeof(Entity),"xr",.5);Fields.DoubleField(Hero,typeof(Entity),"yr",1);
            var view=Proxy<Viewport>();s_soundViewport=view;
            W.Value(s_heroLevel!,typeof(Level),"lAudio",Audio);
            W.Value(view,typeof(Viewport),"wid",480);W.Value(view,typeof(Viewport),"hei",240);
            W.Value<Ev?>(Ev,typeof(Ev),"next",null);W.Value<Entity?>(Ev,typeof(Ev),"target",null);
            W.Value<dc.String?>(Ev,typeof(Ev),"group",null);
            W.Value<HaxeProxy.Runtime.HlFunc<bool>?>(Ev,typeof(Ev),"holdCond",null);
            Fields.Int(Group,typeof(ChannelGroup),"mute",0);Fields.DoubleField(Group,typeof(ChannelGroup),"volume",1);
            Fields.DoubleField(Ev,typeof(Ev),"volume",1);
        }
        internal void Role(NetRole role)
        {
            Pad.Role(role,_connection);
            if(role==NetRole.Client)Fields.Identity(ModEntry.me!);
            Pad.Settle();Pad.Poll();Pad.Feedback.LocalMovement(Hero);Pad.Feedback.UpdateSoundView();
            Now=Pad.Quiet();
        }
        internal void Configure(MotionSettings value) =>
            AccessTools.Field(typeof(DualSenseOutput),"_motionSettings").SetValue(Pad.Output,value);
        internal (Sound,SoundClip) Upload(string folder,string file,int id)
        {
            var (resource,clip)=W.Upload(Pad,folder,file,id);
            Fields.Attach(resource);
            return (resource,clip!);
        }
        internal void Batch(Sound sound,bool accepted=true)
        {
            var nominate=Pad.Handler<Hook_LevelAudio.hook_getSfxChannelGroup>();
            var admit=Pad.Handler<Hook_LevelAudio.hook_canPlaySfxOn>();
            var play=Pad.Handler<Hook_Sound.hook_play>();
            Pad.Handler<Hook_LevelAudio.hook_postUpdate>()(_=>{
                nominate((_,_)=>Group,Audio,Ev);
                if(admit((_,_)=>accepted,Audio,Group))play((_,_,_,_,_)=>Channel,sound,null,1,Group,null!);
            },Audio);
        }
        internal void Advance(long ms=1001)=>Pad.At(Now+=ms);
        private uint _published;
        private uint MotorWrites() => (uint)AccessTools.Field(typeof(MotionRing),"_write").GetValue(
            AccessTools.Field(typeof(MotionSession),"_motors").GetValue(Owner))!;
        internal void Expect(CatalogueCue cue,string label,SoundClip? clip=null,int credits=1,float gain=1,float pan=0)
        {
            if(Hd)
            {
                if(cue!=0)
                {
                    bool got=Ring.Take(out var item);
                    _sc.True(got && item.Action==cue && item.Epoch==Owner.Epoch && item.Stamp==Now &&
                        item.Pan==pan && item.Weight==gain && item.Credits==credits && ReferenceEquals(item.Clip,clip),
                        label+" expected "+cue+" got "+item.Action+" pan="+item.Pan+" credits="+item.Credits+" clip="+item.Clip?.Family);
                }
                _sc.True(!Ring.Take(out var extra),label+" unexpected "+extra.Action);
                _sc.True(!Pad.Wire.Any(w=>!w.Pulse.IsSilent),label+" no motors in HD");
            }
            else if(cue==0)
            {
                _sc.True(_published==MotorWrites() && !Pad.Wire.Any(w=>!w.Pulse.IsSilent),label+" no motor queued");
            }
            else
            {
                bool got=SpinWait.SpinUntil(()=>Pad.Wire.Any(w=>!w.Pulse.IsSilent),3000);
                if(cue==CatalogueCue.Scroll)
                {
                    Advance(45);
                    _sc.True(SpinWait.SpinUntil(()=>Pad.Wire.Any(w=>w.Pulse==CatalogueHaptics.Motor(cue,1,true)),3000),label+" echo");
                }
                var starts=Pad.Wire.Where(w=>!w.Pulse.IsSilent).ToArray();
                _sc.True(got && starts.Length==(cue==CatalogueCue.Scroll?2:1) &&
                    starts[0].At==Now-(cue==CatalogueCue.Scroll?45:0) && starts[0].Pulse==CatalogueHaptics.Motor(cue,gain),label+" motor "+cue);
                Now=Pad.Quiet();_published=MotorWrites();
            }
            _sc.True(!Pad.Feedback.Faulted,label+" no fault");
        }
        private readonly MotionMixer _reference=new();
        internal void Render(CatalogueCue cue,SoundClip? clip,int units=1)
        {
            // Generation fades in once per epoch. Keep the same reference
            // mixer for subsequent events, exactly like the memory sink.
            var model=_reference;
            model.Generation(Owner.Epoch);
            for(int i=0;i<units*20;i++)
            {
                if(i%20==0)
                    model.Start(new(default,1,Now,Owner.Epoch,clip,HdCue.Catalogue,
                        Delay:i==0?clip?.Trim ?? 0:0,Action:cue),100);
                Sink.Expect(_sc,model,cue+" block "+i);
                Advance(10);
            }
            _sc.True(!Ring.Take(out _) && !Pad.Wire.Any(w=>!w.Pulse.IsSilent),cue+" PCM only");
        }
        internal void Reject(Action run,string label,bool combat,bool warning=false)
        {
            Advance();InteractionSync.InRemoteHapticAction=true;
            try{run();}finally{InteractionSync.InRemoteHapticAction=false;}
            Expect(0,label+" replay");
            var ghost=AccessTools.Field(typeof(KingWeaponSupport),"_contextDepth");
            Advance();ghost.SetValue(null,1);
            try{run();}finally{ghost.SetValue(null,0);}
            Expect(0,label+" ghost");
            Advance();Configure(warning ? Settings with {Warnings=false} : combat ? Settings with {Combat=false} : Settings with {World=false});
            try{run();}finally{Configure(Settings);}
            Expect(0,label+" category");
            Advance();s_option=false;try{run();}finally{s_option=true;}
            Expect(0,label+" disabled");
            Advance();Pad.Pad.Focus=0;try{run();}finally{Pad.Pad.Focus=1;}
            Pad.Settle();Pad.Poll();Pad.Feedback.UpdateSoundView();Expect(0,label+" unfocused");
        }
        internal void Bench(string name,Action original,Action call,CatalogueCue cue,Action? prepare=null,
            Action? after=null,SoundClip? clip=null,bool pending=false)
        {
            var good=new int[1];
            void Drain()
            {
                after?.Invoke();
                bool got=Ring.Take(out var item);
                if((got?item.Action:0)==cue && ReferenceEquals(item.Clip,clip) && !Ring.Take(out _) &&
                    Pad.Feedback.HasPending(Audio)==pending)good[0]++;
                if(pending)Pad.Feedback.EndSoundBatch();
            }
            _samples.Add(new(name,call,original,()=>{Advance();prepare?.Invoke();},Drain,true));_counts.Add((name,good));
        }
        internal void Measure(string name)
        {
            int cpu=BenchmarkProcessor();
            nint thread=GetCurrentThread();nuint mask=SetThreadAffinityMask(thread,(nuint)1<<(cpu%(8*IntPtr.Size)));
            try
            {
                long until=Stopwatch.GetTimestamp()+Stopwatch.Frequency*2;
                do{foreach(var m in _samples)m.Sample(-1);}while(Stopwatch.GetTimestamp()<until);
                foreach(var t in _counts)t.Good[0]=0;
                var window=new HookWindow(name,cpu);
                for(int i=0;i<100000;i++)
                {
                    foreach(var m in _samples)m.Sample(i);
                    window.Check(i+1);
                }
                foreach(var t in _counts)_sc.Equal(100000,t.Good[0],t.Name+" measured admissions");
                foreach(var m in _samples)m.Report(_sc);
            }
            finally{if(mask!=0)SetThreadAffinityMask(thread,mask);}
            _sc.True(!Pad.Feedback.Faulted,name+" no faults");
        }
        public void Dispose()
        {
            Fields.Dispose();W.Dispose();Pad.Dispose();_connection.Dispose();
        }
    }
}
