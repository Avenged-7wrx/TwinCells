using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using dc.en;
using dc.libs.heaps.slib;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

public static partial class MobDrawChecks
{
    private const string Blink = "blink~0~1";
    private static readonly Type? drawType = ms.GetNestedType("ClientMobDraw", Any);
    private static readonly MethodInfo? settle = drawType?.GetMethod("Settle", Any);
    private static readonly MethodInfo? readCounters = ms.GetMethod("GetMobDrawCounters", Any);
    private delegate bool ReadOffset(Mob? mob, out double x, out double y, out long warpSeq);
    private delegate bool ReadLegacyOffset(Mob? mob, out double x, out double y, out int warpSeq);
    private static readonly ReadOffset? readOffset = BindOffsetReader();

    private static ReadOffset? BindOffsetReader()
    {
        var method = ms.GetMethod("TryGetMobDrawOffset", Any);
        if (method == null) return null;
        if (method.GetParameters()[3].ParameterType == typeof(long).MakeByRefType())
            return method.CreateDelegate<ReadOffset>();
        var legacy = method.CreateDelegate<ReadLegacyOffset>();
        return (Mob? enemy, out double x, out double y, out long sequence) =>
        {
            bool found = legacy(enemy, out x, out y, out int stamp);
            sequence = stamp;
            return found;
        };
    }

    private static double Counter(string name)
    {
        var stats = readCounters?.Invoke(null, null);
        return stats == null ? 0 : Convert.ToDouble(stats.GetType().GetField(name, Any)!.GetValue(stats));
    }

    private static (double x, double y, long seq) OffsetState(Mob? enemy = null)
    {
        if (readOffset != null)
        {
            readOffset(enemy ?? mob, out var x, out var y, out var seq);
            return (x, y, seq);
        }
        var offset = Frame(true);
        return (offset.x, offset.y, 0);
    }

    private static double Magnitude((double x, double y, long seq) offset) =>
        Math.Sqrt(offset.x*offset.x + offset.y*offset.y);

    private static object? Binding(Mob enemy) => Call(drawType!, "Find", null, enemy);
    private static string? EaseState(Mob enemy) => drawType?.GetField("easeState", Any)?.GetValue(Binding(enemy))?.ToString();
    private static object? Pending() => drawType?.GetField("pending", Any)!.GetValue(null);

    private static void Accept(Mob enemy, int id, double time)
    {
        if (drawType == null) return;
        var accept = drawType.GetMethod("Accept",Any)!;
        switch (accept.GetParameters().Length)
        {
            case 5: accept.Invoke(null,new object[]{enemy,7,id,time,100}); break;
            case 6: accept.Invoke(null,new object[]{enemy,7,id,time,100,false}); break;
            case 7: accept.Invoke(null,new object[]{enemy,7,id,time,100,"walk",false}); break;
        }
    }

    private static void ForceOffset(Mob enemy, double vx, double vy, double eased = 0)
    {
        var binding = Binding(enemy)!;
        if (settle != null)
        {
            object step = Activator.CreateInstance(drawType!.GetNestedType("Step", Any)!, Any, null,
                new object[] {vx, vy, X(enemy), Y(enemy), 0.0, eased, false, false, false, false}, null)!;
            settle.Invoke(binding, new[]{step});
            return;
        }
        // The smooth-1 arm produces a residual by moving its raw pivot after the first submitted draw.
        Call(drawType!, "Capture", binding);
        Presented();
        enemy.setPosPixel(X(enemy) - vx, Y(enemy) - vy);
        Presented();
    }

    private static void Offset()
    {
        if (mob.hasGravity)
        {
            MobDrawNative.NativeStep(mob, -200, 0);
            for (int i=0; i<3; i++) Fixed(0,0);
        }
        else
        {
            State(13, X(mob)+30, Y(mob), anim: Blink);
            Fixed(0,0);
        }
    }

    private static void WarmAt(double x = 47, double y = 100)
    {
        mob.setPosPixel(x,y);
        State(10,x,y);
        Fixed(0,0);
        Presented();
        Move(11,x,y);
        Fixed(0,0);
        Presented();
    }

    private static void HeroAt(double x, double y)
    {
        ModEntry.me ??= Blank<Hero>();
        MobDrawNative.Pixel(ModEntry.me,x,y);
    }

    private static void Attack(bool enabled)
    {
        var active = (HashSet<Mob>)Field("clientActiveNetworkAttackMobs").GetValue(null)!;
        if (enabled) active.Add(mob);
        else active.Remove(mob);
    }

    private static void Advance(double timeMs, ref double previousTimeMs, Action fixedStep)
    {
        level.accu += .060 * (timeMs - previousTimeMs);
        previousTimeMs = timeMs;
        now = Ms(timeMs);
        level.ftime++;
        while (level.accu >= 2 - 1e-8)
        {
            level.accu = Math.Max(0, level.accu - 2);
            fixedStep();
        }
    }

    private static void OnContact(bool touch, Action callback)
    {
        if (touch) Call(ms, "Hook_Mob_onTouch", receiver, (Hook_Mob.orig_onTouch)((_, _) => callback()), mob, target);
        else Call(ms, "Hook_Mob_contactAttack", receiver, (Hook_Mob.orig_contactAttack)((_, _) => callback()), mob, target);
    }

    private static void CheckDrain(int fps)
    {
        Offset();
        Presented();   // the first frame stamps the render clock
        Move(14, X(mob), Y(mob));
        double previous = Magnitude(OffsetState()), time = 0;
        Assert(previous is >0 and <=24.00001, "offset did not start within 24 px");
        int frames = (int)Math.Ceiling(.14546 * fps) + 1;
        for (int i=1; i<=frames; i++)
        {
            Advance(1 + i * 1000.0 / fps, ref time, () => RunFixed(mob,0,0));
            Presented();
            double next = Magnitude(OffsetState());
            Assert(next <= previous && previous-next <= 165.0/fps+.251, "render-clock drain");
            previous = next;
        }
        Near(previous, 0, "145 ms drain");
    }

    public static void RunSmooth2(long baselineBytes)
    {
        fixedBaselineBytes=baselineBytes;
        Initialize();
        Smooth2();
    }

    private static void Smooth2()
    {
        var failures = new List<int>();
        void Check(int number, string label, Action action)
        {
            try { action(); Console.WriteLine($"SMOOTH2 {number:D2} PASS {label}"); }
            catch (Exception ex)
            {
                failures.Add(number);
                var failure = ex.GetBaseException();
                Console.WriteLine($"SMOOTH2 {number:D2} FAIL {label} | {failure.Message}");
                if (failure is not InvalidOperationException) Console.WriteLine(failure.StackTrace);
            }
        }

        Check(1,"combat body at contact and touch, 30/60/144", ContactMotion);
        // #2 uses the archived delayed FPS60 capture in the replay driver.
        Check(3,"blink plus ordinary packet before one step", () =>
            Warp(() => { State(12,347,100,anim:Blink); Move(13,348,100,anim:""); }));
        Check(4,"sparse blink", () => Warp(() => State(18,347,100,anim:Blink)));
        Check(5,"unlabelled horizontal and diagonal placements", () =>
        {
            Warp(() => State(12,347,100));
            Warp(() => State(12,247,300));
        });
        Check(6,"repeat label with a 13 px actual correction", RepeatedLabel);
        Check(7,"sub-warp placement free and armed, 30/60/144", ShortBlink);
        Check(8,"warp followed by two ordinary steps before render", WarpThenSteps);
        Check(9,"both colour switches retain the actual render subscription", ColorSwitches);
        Check(10,"Waiting timeout and GiveBack retain the adapter", AdapterLifetime);
        Check(11,"single lobby tint with live mob bracket", LobbyTint);
        Check(12,"same-object pool reuse leaves no active render entry", PoolReuse);
        Check(13,"level/full-game reset during render and reused cache key", RoomReset);
        Check(14,"32 stationary bindings have no render visits and allocate 0 B", () => BenchRender("stationary"));
        Check(15,"32 native-moving bindings have no render visits and allocate 0 B", () => BenchRender("native"));
        Check(16,"native 19 px steps ease at 60/144 Hz", NativeCadence);
        Check(17,"stale L is skipped and valid L restores ease", StaleLast);
        Check(18,"ease-off has no lastSpr restore and uses 24/6 budgets", EaseOff);
        Check(19,"contact spends 20 and arms exactly two settles", ContactLatch);
        Check(20,"approach from 400 px at 600/1000 px/s, 30/60/144", Approach);
        Check(21,"recorded floor recovery and contact, 30/60", RecordedFloor);
        Check(22,"large floor recovery, free and armed", LargeFloor);
        Check(23,"flyer alpha catch-up without a warp", FlyerCatchup);
        Check(24,"boss catch-up, placements, attack radius and floor recovery", BossRoutes);
        Check(25,"all three skill execute hooks spend only remaining overflow", SkillHits);
        Check(26,"identity, fixed shift, scaled slots and BoilerRoom UI guard", EaseSlots);
        Check(27,"warmed gameplay hooks and active rendering allocate 0 new bytes", Allocations);
        Check(28,"removing the adapter leads to zero carrier after 250 ms", RemovedAdapter);
        Check(29,"free floor recovery retains its carrier, mobs and bosses at 30/60/144", FreeFloorCarry);
        Check(30,"Lil Staphy stays carrier-only across native Y slot changes", LilStaphySlots);
        Check(31,"grounded blinks draw at floor height through landing", GroundedBlinkLanding);
        Check(32,"warp stamps increase across rebinding and null reads are safe", WarpStamps);
        Console.WriteLine($"SMOOTH2 fixture cases=31 failures={failures.Count}");
        PrintCounters();
        if (failures.Count != 0) throw new InvalidOperationException("Smooth 2 fixture failures: " + string.Join(",", failures));
    }

    private static void Warp(Action feed)
    {
        Setup(false); WarmAt();
        double previous = Counter("Warps");
        now = Ms(1000/60.0);
        feed(); Fixed(0,0);
        var p = Presented();
        Assert(Step(p,(X(mob),Y(mob))) <= .01, $"warp gap={Step(p,(X(mob),Y(mob))):F3}");
        Near(mob.lastSprX,X(mob),"warp lastSprX");
        Near(mob.lastSprY,Y(mob),"warp lastSprY");
        Near(Magnitude(OffsetState()),0,"warp offset");
        Near(Counter("Warps")-previous,1,"warps");
        Assert(OffsetState().seq > 0, "warp sequence");
    }

    private static void ContactMotion()
    {
        foreach (int fps in new[]{30,60,144})
        {
            Setup(false); WarmAt(); Attack(true);
            double time = 0;
            int fixedSteps = 0;
            for (int i=1; fixedSteps<10; i++)
            {
                Advance(1000.0*i/fps, ref time, () =>
                {
                    Move(12+fixedSteps++, X(mob)+16.5+18,100);
                    RunFixed(mob,16.5,0);
                });
                if (fixedSteps<10) Presented();
            }
            var raw = Raw();
            var collider = (X(mob), Y(mob));
            double nativeRemainder = 16.5 * (1-level.accu*.5);
            var vanilla = (Math.Floor(collider.Item1-nativeRemainder+.5), collider.Item2);
            before();
            try
            {
                foreach (bool touch in new[]{false,true})
                    OnContact(touch, () =>
                    {
                        var shown = MobDrawNative.Submit(mob.spr);
                        double gap = Step(shown, collider);
                        Console.WriteLine($"CONTACT fps={fps} touch={touch} bodyToCollider={gap:F3} bodyToVanilla={Step(shown,vanilla):F3}");
                        Assert(Step(shown,vanilla)<=6 && gap<=nativeRemainder+6.50001,
                            $"fps={fps} contact body outside native phase and 6 px: raw={raw}, draw={shown}, collider={collider}");
                        Near(Magnitude(OffsetState()),0,"contact carrier");
                    });
            }
            finally { after(); }
        }
    }

    private static void RepeatedLabel()
    {
        Setup(false); WarmAt();
        State(12,73,100,anim:Blink);
        Fixed(13,0); // Accept compares against 47, then native movement reaches 60.
        Near(X(mob),73,"short placed endpoint");
        var first = Presented();
        Near(Magnitude(OffsetState()),7,"unspent repeated-label overflow");
        Assert(OffsetState().seq == 0, "small repeated label was a warp");
        level.accu = 1; now = Ms(1000.0/60);
        var next = Presented();
        // Unrounded native advance is 6.5 px; quantization can move the pixel sample by 0.5.
        Assert(Math.Abs(next.x-first.x-6.5)<=5.75+.50001, $"repeated label correction advance {next.x-first.x-6.5:F3}");
    }

    private static void ShortBlink()
    {
        foreach (int fps in new[]{30,60,144})
        foreach (bool armed in new[]{true,false})
        {
            Setup(false); WarmAt();
            if (armed) HeroAt(127,100);
            State(12,77,100,anim:Blink); Fixed(0,0);
            var p = Presented();
            Near(77-p.x,armed?6:30,"short blink gap");
            Assert(OffsetState().seq==0, "short blink was classified as a warp");
            Move(13,77,100);
            double time = 0;
            for (int i=1; i<=Math.Ceiling(.14546*fps)+1; i++)
            {
                Advance(1000.0*i/fps,ref time,() => RunFixed(mob,0,0));
                p = Presented();
            }
            Near(p.x,77,"short blink settled");
        }
    }

    private static void WarpThenSteps()
    {
        Setup(false); WarmAt();
        ForceOffset(mob,-20,0);
        State(12,347,100,anim:Blink); Fixed(0,0);
        Move(13,366,100); Fixed(19,0);
        Move(14,405,100); Fixed(19,0); // P0=385, c=10, e=6, overflow 4.
        level.accu = 1;
        var p = Presented();
        Near(X(mob),395,"final collider");
        Near(mob.lastSprX,370,"post-warp lastSpr");
        Assert(OffsetState().seq > 0, "warp sequence disappeared on ordinary steps");
        Near(Magnitude(OffsetState()),4,"only post-warp overflow");
        Near(p.x,379,"final eased and translated draw");
    }

    private static readonly Type hubType = node.Assembly.GetType("TwinCells.Platform.HookHub",true)!;
    private static object Module(string name) => Enum.Parse(node.Assembly.GetType("TwinCells.Platform.ModuleId",true)!,name);
    private static void InstallRender(string name, Action install)
    {
        object owner = Module(name);
        Call(hubType,"Begin",null,owner);
        install();
        Call(hubType,"Commit",null,owner);
    }

    private static void RemoveFrameAdapter()
    {
        var hook = typeof(PlayerTint).GetField("RenderHook",Any)!.GetValue(null);
        if (hook != null)
        {
            var ev = typeof(PlayerTint).GetField("RenderEvent",Any)!.GetValue(null);
            var remove = hubType.GetMethod("Remove",Any,null,new[]{Module("Frame").GetType(),typeof(EventInfo),typeof(Delegate)},null)!;
            remove.Invoke(null,new[]{Module("Frame"),ev,hook});
        }
    }

    private static void TintMode(PlayerTint.Mode mode) => typeof(PlayerTint).GetField("State",Any)!.SetValue(null,mode);

    private static void WithTintSwitch(string? colors, string? disabled, Action check)
    {
        const string colorsName = "COOP_SYNC_DISABLE_COLORS", tintName = "COOP_FRAME_TINT_DISABLE";
        string? previousColors = Environment.GetEnvironmentVariable(colorsName), previousTint = Environment.GetEnvironmentVariable(tintName);
        Environment.SetEnvironmentVariable(colorsName,colors);
        Environment.SetEnvironmentVariable(tintName,disabled);
        TintMode(PlayerTint.Mode.NotInstalled);
        typeof(PlayerTint).GetField("RenderHook",Any)!.SetValue(null,null);
        typeof(PlayerTint).GetField("RenderHookRemoved",Any)?.SetValue(null,false);
        typeof(PlayerTint).GetField("WaitFrames",Any)!.SetValue(null,0L);
        try { InstallRender("Frame",PlayerTint.Install); check(); }
        finally
        {
            RemoveFrameAdapter();
            TintMode(PlayerTint.Mode.NotInstalled);
            Environment.SetEnvironmentVariable(colorsName,previousColors);
            Environment.SetEnvironmentVariable(tintName,previousTint);
        }
    }

    private static void InvokeRender(Action submit)
    {
        dc.Hook_Boot.orig_render orig = (_,_) => submit();
        foreach (dc.Hook_Boot.hook_render handler in MobDrawNative.Render?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            var next = orig;
            orig = (boot,engine) => handler(next,boot,engine);
        }
        orig(null!,null!);
    }

    private static void CheckSubscribedOffset()
    {
        Setup(false); WarmAt();
        State(12,77,100,anim:Blink); Fixed(0,0);
        var raw = Raw();
        InvokeRender(() => Near(raw.x - MobDrawNative.Submit(mob.spr).x,24,"subscribed 24 px carrier"));
    }

    private static void ColorSwitches()
    {
        WithTintSwitch("1",null,() =>
        {
            Assert(PlayerTint.Current==PlayerTint.Mode.OwnerAbsent, "colors-off mode");
            CheckSubscribedOffset();
            Assert(MobDrawNative.Render != null,"colors-off adapter absent");
        });
        WithTintSwitch(null,"1",() =>
        {
            Assert(PlayerTint.Current==PlayerTint.Mode.Disabled && MobDrawNative.Render != null,"tint-disabled adapter absent");
            CheckSubscribedOffset();
        });
    }

    private static void AdapterLifetime()
    {
        WithTintSwitch(null,null,() =>
        {
            Assert(PlayerTint.Current==PlayerTint.Mode.Waiting,"waiting mode");
            for (int i=0; i<3601; i++) InvokeRender(static () => {});
            Assert(PlayerTint.Current==PlayerTint.Mode.OwnerAbsent,"waiting timeout");
            bool afterTimeout = MobDrawNative.Render != null;
            if (afterTimeout) CheckSubscribedOffset();
            Call(typeof(PlayerTint),"GiveBack",null,new InvalidOperationException("simulated tint fault"));
            InvokeRender(static () => {});
            Assert(afterTimeout && PlayerTint.Current==PlayerTint.Mode.Failed && MobDrawNative.Render != null,
                "render adapter retired on colour timeout or failure");
            CheckSubscribedOffset();
        });
    }

    private static void LobbyTint()
    {
        WithTintSwitch("1",null,() =>
        {
            Setup(false); WarmAt();
            InstallRender("Lobby",LobbyColorTint.Install);
            var oldNet = ModEntry._net;
            try
            {
                LobbyColorState.PartRunning=true;
                ModEntry._net=net;
                var ghost=Blank<GhostKing>();
                ghost.spr=Blank<HSprite>();
                var color=Blank<dc.h3d.Vector>();
                ghost.spr.color=color;
                color.x=color.y=color.z=1;
                ModEntry.clients[0]=ghost; ModEntry.clientIds[0]=2;
                ghost.setPosPixel(5000,100);
                Assert(LobbyColorTint.Check(1)==null,"lobby did not own player colours");
                var (r,g,b)=LobbyPalette.Multipliers(LobbyColorState.ColorOf(2));
                State(12,77,100,anim:Blink); Fixed(0,0); var raw = Raw();
                InvokeRender(() =>
                {
                    Near(color.x,r,"single red tint"); Near(color.y,g,"single green tint"); Near(color.z,b,"single blue tint");
                    Near(raw.x-MobDrawNative.Submit(mob.spr).x,24,"lobby coexistence offset");
                });
                Assert((color.x,color.y,color.z)==(1,1,1),"lobby RGB not restored");
            }
            finally { LobbyColorTint.Uninstall(); ModEntry._net=oldNet; LobbyColorState.PartRunning=false; }
        });
    }

    private static void PoolReuse()
    {
        Setup(false); WarmAt();
        ForceOffset(mob,-20,0); Presented();
        var old = DrawBinding();
        M("DetachTrackedMobForTemporaryUnregisterLocked",mob);
        mob.setPosPixel(600,150);
        Move(12,600,150);
        bool fresh = EaseState(mob) == "Unknown";
        Fixed(0,0); var p=Presented();
        Assert(!ReferenceEquals(old,DrawBinding()) && p == (600,150), "old body or binding survived detach");
        double visits=Counter("BeginVisits");
        Presented();
        Assert(fresh && Pending()==null && Counter("BeginVisits")==visits,"new idle binding is still tracked by rendering");
    }

    private static void RoomReset()
    {
        foreach (bool full in new[]{false,true})
        {
            Setup(false); WarmAt();
            HeroAt(600,150); ForceOffset(mob,-20,0);
            var raw=Raw(); before();
            try
            {
                Assert(mob.spr.shaders != null,"offset missing before teardown");
                if (full) M("ResetForFullGameDispose","smooth 2 fixture");
                else Call(ms,"Hook_Level_onDispose",null,(dc.pr.Hook_Level.orig_onDispose)(_ =>
                    Assert(MobDrawNative.Submit(mob.spr)==raw,"level callback observed residual")),level);
                Assert(DrawBinding()==null,"teardown retained binding");
            }
            finally { after(); }
            Assert(mob.spr.shaders==null,"teardown retained material");
            if (full && settle != null)
                Near((int)drawType!.GetField("playerCount",Any)!.GetValue(null)!,0,"reset cleared player cache");

            level=Blank<dc.pr.Level>(); level.ftime=10;
            Field("currentLevel").SetValue(null,level);
            Field("s_levelIdentityToken").SetValue(null,7);
            Field("s_levelIdentityReady").SetValue(null,true);
            session.GetProperty("NetRef",Any)!.SetValue(null,net);
            mob._level=level;
            Map("IdToMob")[3]=mob; Map("MobToId")[mob]=3;
            ModEntry.me=null!;
            var partner=Blank<GhostKing>(); partner.setPosPixel(650,150);
            ModEntry.clients[0]=partner;
            WarmAt(600,150);
            double visits=Counter("BeginVisits");
            var p=Presented();
            Assert(p==(600,150) && Pending()==null && Counter("BeginVisits")==visits,"idle new-room binding still renders");
            State(12,630,150,anim:Blink); Fixed(0,0);
            Near(Magnitude(OffsetState()),0,"new room partner arms correction at reused token/frame");
        }
    }

    private static void NativeCadence()
    {
        foreach (int fps in new[]{60,144})
        {
            Setup(false); WarmAt();
            State(12, X(mob),100);
            var prior = Presented();
            double time=0;
            int next=13;
            for (int i=1;i<=fps/2;i++)
            {
                Advance(1000.0*i/fps,ref time,() =>
                {
                    Move(next++,X(mob)+19,100);
                    RunFixed(mob,19,0);
                });
                var p=Presented();
                if (i>=Math.Ceiling(fps/30.0))
                {
                    double px = 47 + i*19*30.0/fps - 19;
                    Assert(Math.Abs(p.x-px)<=.50001,$"wrong phase fps={fps} frame={i} draw={p.x:F3} expected={px:F3}");
                    if (i>Math.Ceiling(fps/30.0)) Assert(p.x>prior.x, $"held native pose at {fps} Hz frame {i}");
                }
                prior=p;
            }
        }
    }

    private static void StaleLast()
    {
        Setup(false); WarmAt();
        mob.lastSprX=-200;
        Move(12,57,100); Fixed(0,0,refresh:false);
        Near(mob.lastSprX,X(mob),"stale L was not restored");
        Move(13,X(mob)+19,100); Fixed(19,0);
        Near(X(mob)-mob.lastSprX,19,"valid native L preserves glide");
    }

    private static void EaseOff()
    {
        foreach (bool armed in new[]{false,true})
        {
            Setup(false); WarmAt();
            mob.easeSpritePos=false;
            if (armed) HeroAt(127,100);
            State(12,77,100,anim:Blink); Fixed(0,0);
            var p=Presented();
            Near(mob.lastSprX,77,"ease-off lastSpr remains setter value");
            Near(Magnitude(OffsetState()),armed?6:24,"ease-off carrier only");
            Near(p.x,armed?71:53,"ease-off draw");
        }
    }

    private static void ContactLatch()
    {
        Setup(false); WarmAt();
        ForceOffset(mob,-20,0);
        var raw=Raw(); double spends=Counter("ContactSpends"), max=Counter("ContactSpendMaxPx");
        before();
        try { OnContact(false,()=>Assert(MobDrawNative.Submit(mob.spr)==raw,"contact failed to neutralize 20 px")); }
        finally { after(); }
        Near(Counter("ContactSpends")-spends,1,"contact count");
        Near(Counter("ContactSpendMaxPx"),Math.Max(max,20),"contact max");
        for(int i=1;i<=3;i++)
        {
            ForceOffset(mob,-20,0,eased:6);
            Near(Magnitude(OffsetState()),i<=2?0:20,$"contact latch settle {i}");
        }
    }

    private static void Approach()
    {
        foreach(int fps in new[]{30,60,144})
        foreach(int speed in new[]{600,1000})
        {
            Setup(false); WarmAt();
            HeroAt(477,100);
            State(12,77,100,anim:Blink); Fixed(0,0);
            Presented();
            double time=0, nonce=Counter("ContactSpends");
            int seq=13;
            for (int i=1;;i++)
            {
                double frameTime = 1000.0*i/fps, distance = 400-speed*frameTime/1000;
                HeroAt(X(mob)+distance,100);
                Advance(frameTime,ref time,() =>
                {
                    Move(seq++, X(mob)+20,100);
                    RunFixed(mob,0,0);
                });
                Presented();
                if (distance>40) continue;
                Assert(Magnitude(OffsetState())<=.25 && Counter("ContactSpends")==nonce,
                    $"unsettled at reach; fps={fps}, speed={speed}, offset={Magnitude(OffsetState()):F3}");
                break;
            }
        }
    }

    private static void RecordedFloor()
    {
        foreach (int fps in new[]{30,60})
        foreach (int fallInStep in new[]{1,2,3})
        {
            Setup(true); WarmAt(2726,3063);
            HeroAt(2789,3048);
            Move(12,2736,3048); // avoid a setup warp before installing the authoritative target
            double lifts=Counter("FloorLifts"), warps=Counter("Warps"), time=0;
            var y=3063.0;
            double minY=double.PositiveInfinity, maxY=double.NegativeInfinity, maxStep=0, maxSpend=0;
            var falls=new[]{2,3,4,5,4};
            int tick=0;
            for (int i=1;i<=Math.Ceiling(fps*.26);i++)
            {
                Advance(1000.0*i/fps,ref time,() =>
                {
                    if (tick==0) RunFixed(mob,-3,fallInStep);
                    else RunFixed(mob,0,tick<=falls.Length?falls[tick-1]:0);
                    tick++;
                });
                if (tick==0) continue;
                Raw(); before();
                try
                {
                    var p=MobDrawNative.Submit(mob.spr);
                    Assert(p.y>=3042 && p.y<=3060 && Math.Abs(p.y-y)<24,$"floor display {p.y:F3} at {fps}/{i}");
                    minY=Math.Min(minY,p.y); maxY=Math.Max(maxY,p.y); maxStep=Math.Max(maxStep,Math.Abs(p.y-y));
                    if (time >= (1000.0/30 + 2000.0/fps)-1e-6 && time < (1000.0/30+3000.0/fps)-1e-6)
                    {
                        OnContact(true,() =>
                        {
                            var safe=MobDrawNative.Submit(mob.spr);
                            Assert(Step(safe,p)<=6.00001 && safe.y>=3042,$"floor contact lifted body: {p} -> {safe}");
                            maxSpend=Math.Max(maxSpend,Step(safe,p));
                        });
                    }
                    y=p.y;
                }
                finally { after(); }
            }
            Near(Counter("FloorLifts")-lifts,1,"floor lift");
            Near(Counter("Warps")-warps,0,"floor warp");
            Console.WriteLine(FormattableString.Invariant(
                $"FLOOR21 fps={fps} inStepFall={fallInStep} y=[{minY:F3},{maxY:F3}] maxVerticalStep={maxStep:F3} contactSpend={maxSpend:F3}"));
        }
    }

    private static void LargeFloor()
    {
        foreach (var (below,armed) in new[]{(34,false),(60,false),(40,true)})
        {
            Setup(true); WarmAt(47,100+below);
            if (armed) HeroAt(97,100);
            double count=Counter("FloorOverflowCount");
            Move(12,47,100); Fixed(0,0);
            Near(Y(mob),82,"lift collider");
            Near(mob.lastSprY,88,"lift native ease");
            Near(OffsetState().y,armed?24:42,"vertical floor cap");
            Near(Counter("FloorOverflowCount")-count,1,"floor overflow count");
            Near(100+below-Presented().y,below+18-(armed?30:48),"floor instant portion");
        }
    }

    private static void FlyerCatchup()
    {
        foreach (double alpha in new[]{.72,1.0})
        foreach (bool armed in new[]{false,true})
        foreach (var (dx,dy) in new[]{(0,200),(60,0),(95,0)})
        {
            Setup(false); WarmAt();
            MobDrawNative.InterpolationAlpha=alpha;
            if (armed) HeroAt(47+dx,100+dy);
            double count=Counter(armed?"ArmedOverflowCount":"FreeOverflowCount");
            Move(12,47+dx,100+dy); Fixed(0,0);
            Near(Step((47,100),(X(mob),Y(mob))),Step((0,0),(dx,dy))*alpha,"unplaced correction");
            Near(Step((mob.lastSprX,mob.lastSprY),(X(mob),Y(mob))),6,"flyer ease");
            Near(Magnitude(OffsetState()),armed?0:24,"flyer carrier");
            Assert(OffsetState().seq==0,"flyer catch-up warped");
            Near(Counter(armed?"ArmedOverflowCount":"FreeOverflowCount")-count,1,"flyer counted overflow");
        }
        Setup(true); WarmAt();
        MobDrawNative.VerticalSync=true;
        Move(12,47,230); Fixed(0,0);
        Near(Y(mob),165,"grounded vertical lerp");
        Near(mob.lastSprY,159,"grounded vertical ease");
        Near(Magnitude(OffsetState()),24,"grounded vertical carrier");
        Assert(OffsetState().seq==0,"vertical sync lerp warped");
    }

    private static void BossRoutes()
    {
        foreach (bool ease in new[]{true,false})
        foreach (string arm in new[]{"free","radius","attack"})
        foreach (double alpha in new[]{.72,1.0})
        foreach (double error in new[]{20.0,70.0,72.0})
        {
            Setup(false); WarmAt(); MobDrawNative.Boss=true;
            MobDrawNative.InterpolationAlpha=alpha;
            mob.easeSpritePos=ease;
            bool armed = arm!="free";
            double c=error*Math.Max(.82,alpha), e=ease?6:0;
            if (arm=="radius") HeroAt(47+c+300,100);
            if (arm=="attack") Attack(true);
            double count=Counter("BossArmedOverflowCount");
            Move(12,47+error,100); Fixed(0,0);
            if (error>=72)
            {
                Assert(OffsetState().seq>0 && Magnitude(OffsetState())==0 && Presented()==(119,100),"boss hard placement");
                continue;
            }
            Near(X(mob),47+c,"boss collider alpha");
            Near(X(mob)-mob.lastSprX,e,"boss ease");
            Near(Magnitude(OffsetState()),Math.Min(c-e,armed?6-e:24),"boss carrier");
            Assert(OffsetState().seq==0,"lerped boss became warp");
            if (armed) Near(Counter("BossArmedOverflowCount")-count,1,"boss-only overflow counter");
        }
        Setup(true); WarmAt(47,134); MobDrawNative.Boss=true;
        Move(12,47,100); Fixed(0,0);
        Assert(Y(mob)<100 && OffsetState().seq==0,"boss floor lift warped or was omitted");
        Near(OffsetState().y,42,"boss floor cap");
    }

    private static void SkillHits()
    {
        foreach (string skill in new[]{"OldSkill","OldMobSkill","MobSkill"})
        {
            Setup(false); WarmAt(); ForceOffset(mob,-24,0); Presented();
            Attack(true);
            now=Ms(50); Raw(); before();
            try
            {
                double count=Counter("SkillSpends");
                Action original=() =>
                {
                    Near(Magnitude(OffsetState()),0,skill+" carrier before orig");
                    Near(Step(MobDrawNative.Submit(mob.spr),(47,100)),0,skill+" vertex before orig");
                };
                if (skill=="OldSkill")
                    Call(ms,"Hook_OldSkill_execute",receiver,(Hook_OldSkill.orig_execute)((_,_)=>original()),NewOldSkill(mob),null);
                else if (skill=="OldMobSkill")
                {
                    var old=Blank<OldMobSkill>(); old.owner=mob;
                    Call(ms,"Hook_OldMobSkill_execute",receiver,(Hook_OldMobSkill.orig_execute)((_,_)=>original()),old,null);
                }
                else
                    Call(ms,"Hook_MobSkill_execute",receiver,(Hook_MobSkill.orig_execute)((_,_)=>original()),NewSkill(mob),null);
                Near(Counter("SkillSpends")-count,1,skill+" spend count");
                Near(Counter("SkillSpendMaxPx"),15.75,skill+" max spent after 50 ms");
            }
            finally { after(); }
        }
    }

    private static OldSkill NewOldSkill(Mob enemy) { var skill=Blank<OldSkill>(); skill.owner=enemy; return skill; }
    private static MobSkill NewSkill(Mob enemy) { var skill=Blank<MobSkill>(); skill.owner=enemy; return skill; }

    private static void EaseSlots()
    {
        foreach (var (scale,shift) in new[]{(1.0,0.0),(1.0,7.0),(2.0,0.0)})
        {
            Setup(false);
            MobDrawNative.SetSlots(mob,scale,shift);
            mob.setPosPixel(47,100);
            State(10,47,100); Fixed(0,0); Presented();
            Assert(EaseState(mob)=="Pending","first slot sample");
            Mob? identity = null;
            if (scale!=1)
            {
                identity=Blank<Mob>();
                identity.easeSpritePos=identity.visible=identity.isOnScreen=true;
                identity.life=identity.maxLife=100;
                identity._level=level;
                identity.spr=Blank<HSprite>();
                identity.spr.visible=true;
                identity.setPosPixel(47,100);
                Map("clientMobTargets")[identity]=Map("clientMobTargets")[mob];
                Map("IdToMob")[4]=identity; Map("MobToId")[identity]=4;
                Accept(identity,4,10);
                RunFixed(identity,0,0); RunFixed(identity,0,0);
                Assert(EaseState(identity)=="Ok","independent mob did not validate");
            }
            var mismatches=Counter("EaseSpaceMismatches");
            Move(11,67,100); Fixed(0,0);
            Assert(EaseState(mob)==(scale==1?"Ok":"Off"),"second slot sample");
            Near(Counter("EaseSpaceMismatches")-mismatches,scale==1?0:1,"per-binding slot mismatch");
            Near(Magnitude(OffsetState()),scale==1?4:10,"slot fallback overflow");
            Move(12,X(mob)+19,100); Fixed(19,0);
            Near(mob.lastSprX,scale==1?57+shift:76*2,"slot restoration");
            if (identity!=null)
            {
                MobDrawNative.NativeStep(identity,-19,0);
                RunFixed(identity,19,0);
                Near(identity.lastSprX,28,"independent mob still restores ease after slot mismatch");
            }
        }
        Setup(false); WarmAt();
        Assert(EaseState(mob)=="Ok","another binding did not validate after mismatch");
        Setup(false,Blank<dc.en.mob.BoilerRoom>()); WarmAt();
        State(12,77,100,anim:Blink); Fixed(0,0);
        Near(mob.lastSprX,77,"BoilerRoom UI keeps setter field");
        Near(Magnitude(OffsetState()),24,"BoilerRoom shader fallback");
    }

    private static void RemovedAdapter()
    {
        WithTintSwitch(null,null,() =>
        {
            Setup(false); WarmAt(); InvokeRender(static()=>{});
            RemoveFrameAdapter();
            Assert(MobDrawNative.Render==null,"HookHub did not remove the frame adapter");
            now=Ms(251);
            State(12,77,100,anim:Blink); Fixed(0,0);
            Assert(Pending()==null,"expired adapter still queued a carrier");
            Near(Magnitude(OffsetState()),0,"carrier with stale bracket");
            Near(mob.lastSprX,71,"native easing alive with stale bracket");
            Call(drawType!,"Reset",null);
            Assert(Pending()==null,"reset retained queue");
        });
    }

    private static void FreeFloorCarry()
    {
        int[] falls = [2,3,4,5,4];
        foreach (bool boss in new[]{false,true})
        foreach (int below in new[]{20,34})
        foreach (int fps in new[]{30,60,144})
        {
            Setup(true); WarmAt(47,100+below);
            MobDrawNative.Boss = boss;
            HeroAt(3000,100);
            double free = Counter("FreeOverflowCount"), lifts = Counter("FloorLifts");
            Move(12,47,100);
            double time = 0, deadline = double.PositiveInfinity, previousY = 0, maxStep = 0;
            int tick = 0;
            for (int i=1; time<deadline; i++)
            {
                double frameTime = Math.Min(1000.0*i/fps,deadline), dt = (frameTime-time)/1000;
                long previousDraw = now;
                Advance(frameTime,ref time,() =>
                {
                    RunFixed(mob,0,tick>0 && tick<=falls.Length ? falls[tick-1] : 0);
                    tick++;
                });
                Presented();
                if (tick==0) continue;
                // SpriteUpdate rounds the raw pivot. Evaluate the same submitted Y before that rounding.
                double y = mob.lastSprY + (Y(mob)-mob.lastSprY)*level.accu*.5 + OffsetState().y;
                if (double.IsPositiveInfinity(deadline)) deadline = time+255;
                else
                {
                    double step = Math.Abs(y-previousY);
                    double bound = 6*Math.Min(1,30*dt) + 165*(now-previousDraw)/(double)System.Diagnostics.Stopwatch.Frequency;
                    Assert(step<=bound+.00001,
                        $"boss={boss} below={below} fps={fps} tick={tick} step={step:F3} bound={bound:F3}");
                    maxStep = Math.Max(maxStep,step);
                }
                previousY = y;
            }
            Near(OffsetState().y,0,"free carrier at 255 ms");
            Near(Counter("FloorLifts")-lifts,1,"free floor lift");
            Near(Counter("FreeOverflowCount")-free,0,"free overflow after lift");
            Console.WriteLine(FormattableString.Invariant(
                $"FLOOR29 boss={boss} below={below} fps={fps} maxPostLiftStep={maxStep:F3} carrierAt255ms=0"));
        }
    }

    private static void LilStaphySlots()
    {
        Setup(false, Blank<dc.en.mob.S_LilStaphy>());
        // Two stationary headY samples followed by bodyAnimatedY, which ignores the foot.
        MobDrawNative.SetSlots(mob,1,0,shiftY:-10);
        WarmAt();
        MobDrawNative.SetSlots(mob,1,0,scaleY:0,shiftY:70);
        Move(12,47,300); Fixed(0,0);
        Near(Y(mob),200,"pet collider catch-up");
        Near(mob.lastSprY,70,"pet animated target stays in the native easing field");
        Near(Raw().y,70,"pet animated native pivot");
        Near(OffsetState().y,-24,"pet carrier budget");
    }

    private static void GroundedBlinkLanding()
    {
        int[] falls = [0,0,2,3,4,5,4];
        foreach (bool armed in new[]{true,false})
        foreach (int distance in new[]{30,80})
        foreach (int fps in new[]{30,60,144})
        {
            Setup(true); WarmAt();
            if (armed) HeroAt(120,100);
            bool warp = distance==80;
            double x = 47+distance, time = 0, maxGap = 0;
            double warps = Counter("Warps");
            if (warp) { ForceOffset(mob,-12,-9); Presented(); }
            State(12,x,100,anim:Blink); Fixed(0,0);
            Near(Y(mob),82,"safe-landing collider");
            Near(X(mob),x,"blink collider destination");
            var first = Presented();
            Near(first.y,100,$"first grounded blink at host floor (armed={armed}, warp={warp})");
            if (warp) Near(first.x,x,"warp discarded the preceding carrier");
            Near(Counter("Warps")-warps,warp?1:0,"grounded warp count");
            int tick = 0;
            for (int i=1; i<=Math.Ceiling(fps*.4); i++)
            {
                Advance(1000.0*i/fps,ref time,() =>
                {
                    if (!warp && tick==0)
                    {
                        x += 26;
                        State(13,x,100,anim:Blink);
                        RunFixed(mob,13,0); // 13 px actual correction while still above the floor.
                    }
                    else RunFixed(mob,0,tick<falls.Length ? falls[tick] : 0);
                    tick++;
                });
                var p = Presented();
                maxGap = Math.Max(maxGap,Math.Abs(p.y-100));
                Assert(maxGap<=1.00001,$"grounded blink left the floor: armed={armed} warp={warp} fps={fps} y={p.y:F3}");
            }
            Near(Magnitude(OffsetState()),0,"grounded blink settled");
            Near(Y(mob),100,"native landing collider");
            Near(X(mob),x,"final blink collider");
            Near(Counter("Warps")-warps,warp?1:0,"final grounded warp count");
            Console.WriteLine(FormattableString.Invariant(
                $"LAND31 armed={armed} warp={warp} fps={fps} firstY={first.y:F3} maxFloorGap={maxGap:F3}"));
        }
    }

    private static void WarpStamps()
    {
        Setup(false); WarmAt();
        State(12,347,100,anim:Blink); Fixed(0,0);
        long first = OffsetState().seq;
        var old = DrawBinding();
        Accept(mob,4,12);
        Assert(!ReferenceEquals(old,DrawBinding()),"same Mob did not receive a new sync-id binding");
        long rebindOnly = OffsetState().seq;
        old = DrawBinding();
        M("DetachTrackedMobForTemporaryUnregisterLocked",mob);
        State(13,647,100,anim:Blink); Fixed(0,0);
        Assert(!ReferenceEquals(old,DrawBinding()),"same Mob did not receive a new binding");
        long rebound = OffsetState().seq;

        Setup(false); WarmAt();
        State(12,347,100,anim:Blink); Fixed(0,0);
        long nextMob = OffsetState().seq;
        bool nullSafe;
        try { nullSafe = !readOffset!(null,out var x,out var y,out var seq) && (x,y,seq)==(0,0,0); }
        catch (ArgumentNullException) { nullSafe = false; }
        Console.WriteLine($"WARP32 first={first} rebindOnly={rebindOnly} rebound={rebound} nextMob={nextMob} nullSafe={nullSafe}");
        Assert(first>0 && rebindOnly==first && rebound>first && nextMob>rebound && nullSafe,"warp stamp order or null read");
    }

    private static void PrintCounters()
    {
        if (readCounters?.Invoke(null,null) is not {} snapshot) return;
        foreach (var field in snapshot.GetType().GetFields(Any))
            Console.WriteLine($"COUNTER {field.Name}={Convert.ToString(field.GetValue(snapshot), CultureInfo.InvariantCulture)}");
    }
}
