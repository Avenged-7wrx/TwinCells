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

using TwinCells.Platform;
using TwinCells.Platform.Haptics;
using Ev = dc.level._LevelAudio.Event;
using King = dc.en.mob.boss.KingsHand;
using KingHook = dc.en.mob.boss.Hook_KingsHand;

namespace TwinCells.Tests.Parts.G10;

internal static partial class DualSenseLiveCases
{
    internal static void Partners(Sc sc)
    {
        sc.Install(18,27);
        foreach (bool hd in new[] { false, true })
        {
            PartnerFlow(sc, hd);
            sc.True(ModEntry.LocalView == null && ModEntry.LocalDownEdge == null &&
                ModEntry.LocalCorpse == null && LootGateway.Observer == null &&
                InteractionSync.LocalLiftRequested == null && InteractionSync.LocalLiftCancelled == null, "detach retires local observers");
        }
    }
    private static void PartnerFlow(Sc sc,bool hd)
    {
        using var r=new ReceiptRig(sc,hd,false);
        var rig=r.Pad;var hero=r.Hero;var f=rig.Feedback;
        var mod=Proxy<ModEntry>();var original=ModEntry.Instance;
        var active=AccessTools.PropertySetter(typeof(ModEntry),nameof(ModEntry.Instance));
        var dead=AccessTools.Field(typeof(ModEntry),"_localFakeDead");
        var down=AccessTools.Field(typeof(DualSenseFeedback),"_downed");
        var vibration=(VibrationPolicy)AccessTools.Field(typeof(DualSenseFeedback),"_vibration").GetValue(f)!;
        var live=AccessTools.Field(typeof(DualSenseFeedback),"_liveSince");
        var view=ModEntry.LocalView!;var edge=ModEntry.LocalDownEdge!;var branch=ModEntry.LocalCorpse!;
        var ready=AccessTools.Method(typeof(DualSenseHooks),"AfterRevived").CreateDelegate<Action<NetNode>>();
        var local=AccessTools.Method(typeof(DualSenseHooks),"AfterDowned").CreateDelegate<Action<Hero>>();
        var generation=AccessTools.Field(typeof(NetNode),"_pairedPositionGeneration");
        var body=new ModEntry.RemoteDownedState { UserId=2,X=-108,Y=24,LevelId="same" };
        var net=Proxy<NetNode>();
        void Witness()
        {
            view(net,body.UserId,true);
            live.SetValue(f,Stopwatch.GetTimestamp()-Stopwatch.Frequency);
        }
        void Mark()
        {
            body.ReceivedAtTicks=Stopwatch.GetTimestamp();
            edge(net,body.UserId,body);
        }
        void Admit()=>branch(net,body,true);
        void Pair(){Witness();Mark();}
        void Signal(){Pair();Admit();}
        void Recover()
        {
            vibration.Reset();dead.SetValue(mod,false);down.SetValue(f,true);
        }
        void Original(){ }
        try
        {
            active.Invoke(null,new object[]{mod});
            r.Role(NetRole.None);
            Signal();r.Expect(0,"no solo ghost");
            foreach(var role in new[]{NetRole.Host,NetRole.Client})
            {
                r.Role(role);net=ModEntry._net!;body.UserId=role==NetRole.Host?2:1;
                AccessTools.Field(typeof(NetNode),"ID").SetValue(net,3-body.UserId);
                AccessTools.Field(typeof(NetNode),"_clientBaselineReceived").SetValue(net,1);
                generation.SetValue(net,4L);
                r.Advance();Mark();Admit();r.Expect(0,"initial snapshot");
                Witness();r.Advance(1000);Mark();Admit();r.Expect(CatalogueCue.Partner,"left help",pan:-.5f);
                r.Advance(10);Admit();r.Advance(90);Mark();Admit();r.Expect(0,"duplicate or resend");
                r.Advance(900);edge(net,body.UserId,null);r.Expect(0,"up");
                r.Advance(1000);body.X=132;Signal();r.Expect(CatalogueCue.Partner,"right help",pan:.5f);
                r.Advance();Pair();branch(net,body,false);Admit();r.Expect(0,"adjacent room exhausted");
                r.Advance();Witness();generation.SetValue(net,5L);Mark();Admit();r.Expect(0,"rejoin");
                r.Advance();Pair();body.ReceivedAtTicks--;Admit();r.Expect(0,"replaced record");
                r.Advance();Pair();rig.Pad.Focus=0;Admit();rig.Pad.Focus=1;rig.Settle();rig.Poll();r.Expect(0,"unfocused");
                r.Advance();r.Configure(r.Settings with { Coop=false });Signal();r.Expect(0,"category");
                r.Configure(r.Settings);
                r.Advance();dead.SetValue(mod,true);local(hero);Signal();r.Expect(0,"no partner voice on own down");
                sc.True(vibration.HasWork,"own 29");vibration.Reset();
                ready(net);r.Expect(0,"unaccepted rescue remains down");
                r.Advance();dead.SetValue(mod,false);ready(net);
                if(hd)
                {
                    r.Expect(CatalogueCue.Rescued,"one replacement");
                    sc.True(!vibration.HasWork,"no legacy 30");
                }
                else
                {
                    var model=new VibrationPolicy(100);model.Life(LifeFeedback.Revived);
                    foreach(long delta in new long[]{0,99,100,170})
                    {
                        bool actual=vibration.Take(r.Now+delta,out var a);
                        bool expected=model.Take(r.Now+delta,out var e);
                        sc.True(actual==expected && a==e,"original A/30 "+delta);
                    }
                }
                r.Advance();ready(net);r.Expect(0,"duplicate response");sc.True(!vibration.HasWork,"no motor duplicate");
                if(!hd)continue;
                r.Advance();for(int i=0;i<256;i++)sc.True(r.Ring.Put(default),"fill");
                Signal();while(r.Ring.Take(out _)){}r.Advance();Admit();Mark();Admit();r.Expect(0,"no retry after overflow");
                body.X=-108;
            }
            if(!hd)return;
            r.Bench("Partner.visible",Original,()=>view(net,body.UserId,true),0);
            r.Bench("Partner.accepted",Original,Mark,0,Witness);
            r.Bench("Partner.branch",Original,Admit,CatalogueCue.Partner,Pair);
            r.Bench("Partner.up",Original,()=>edge(net,body.UserId,null),0,Pair);
            r.Bench("ReviveLocalPlayer.postfix",Original,()=>ready(net),CatalogueCue.Rescued,Recover);
            r.Measure("partner");
        }
        finally {active.Invoke(null,new object?[]{original});}
    }
}
