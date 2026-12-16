using System;
using System.Diagnostics;
using System.Reflection.Emit;
using dc.en;
using dc.libs.heaps.slib;
using dc.tool.skill;

public static partial class MobDrawChecks
{
    private const int CostMobs = 32;
    private static long fixedBaselineBytes;
    private static readonly Action beginDraw = ms.GetMethod("BeginMobDraw",Any)?.CreateDelegate<Action>() ?? (() => {});
    private static readonly Action endDraw = ms.GetMethod("EndMobDraw",Any)?.CreateDelegate<Action>() ?? (() => {});

    private static Mob[] PrepareCrowd()
    {
        Setup(false); WarmAt();
        var target = Map("clientMobTargets")[mob];
        var enemies = new Mob[CostMobs];
        for (int i=0;i<enemies.Length;i++)
        {
            var enemy = enemies[i] = i==0 ? mob : Blank<Mob>();
            enemy.life=enemy.maxLife=100;
            enemy.visible=enemy.isOnScreen=enemy.easeSpritePos=true;
            enemy._level=level;
            if (i!=0)
            {
                enemy.spr=Blank<HSprite>();
                enemy.spr.visible=true;
                enemy.spr.parent=mob.spr.parent;
            }
            enemy.setPosPixel(47,100);
            int id=3+i;
            Map("MobToId")[enemy]=id; Map("IdToMob")[id]=enemy;
            Map("clientMobTargets")[enemy]=target;
            Accept(enemy,id,11); Accept(enemy,id,11);
            RunFixed(enemy,0,0); RunFixed(enemy,0,0);
            enemy.spr.syncPos();
        }
        beginDraw(); endDraw();
        return enemies;
    }

    private static void BenchRender(string workload)
    {
        var enemies=PrepareCrowd();
        if (workload=="active")
        {
            foreach(var enemy in enemies)
            {
                if (settle != null) ForceOffset(enemy,-20,0);
                else if (drawType!.GetMethod("Capture",Any)!.GetParameters().Length != 0)
                    Call(drawType,"Capture",Binding(enemy),67.0,100.0,false);
                else
                {
                    enemy.setPosPixel(67,100);
                    enemy.spr.syncPos();
                }
            }
            beginDraw();
            try
            {
                foreach (var enemy in enemies)
                    Assert(MobDrawNative.Submit(enemy.spr).x!=enemy.spr.absX,"active benchmark has an unshifted body");
            }
            finally { endDraw(); }
        }
        bool evolve = workload=="native";
        long startVisits=(long)Counter("BeginVisits");
        long renderAllocations=0;
        int sweeps=0;
        long Sweep()
        {
            long elapsed=0, allocated=0;
            for (int i=0;i<4096;i++)
            {
                if (evolve)
                {
                    level.accu=(i&1);
                    if ((i&1)==0)
                        foreach (var enemy in enemies)
                        {
                            MobDrawNative.NativeStep(enemy,-19,0);
                            RunFixed(enemy,19,0);
                        }
                    foreach (var enemy in enemies) MobDrawNative.SpriteUpdate(enemy);
                }
                long bytes=GC.GetAllocatedBytesForCurrentThread(), start=Stopwatch.GetTimestamp();
                beginDraw(); endDraw();
                elapsed+=Stopwatch.GetTimestamp()-start;
                allocated+=GC.GetAllocatedBytesForCurrentThread()-bytes;
            }
            if (++sweeps>2) renderAllocations+=allocated;
            return elapsed;
        }
        var measurement=Measure(Sweep,4096);
        long visits=(long)Counter("BeginVisits")-startVisits;
        string reportedVisits=readCounters==null?"n/a":visits.ToString();
        Console.WriteLine(FormattableString.Invariant(
            $"COST render32 {workload} median_us={measurement.us:F3} max_us={measurement.max:F3} bracketBytes={renderAllocations} visits={reportedVisits} queued={Pending()!=null}"));
        Assert(renderAllocations==0,"render bracket allocated");
        if (workload!="active") Assert(visits==0 && Pending()==null,"idle/native bodies visited by render");
    }

    private static (double us,double max,long bytes) Measure(Func<long> sweep,int frames)
    {
        sweep(); sweep();
        var time=new double[7];
        long allocated=0;
        for (int i=0;i<time.Length;i++)
        {
            long bytes=GC.GetAllocatedBytesForCurrentThread();
            long ticks=sweep();
            allocated+=GC.GetAllocatedBytesForCurrentThread()-bytes;
            time[i]=ticks*1e6/Stopwatch.Frequency/frames;
        }
        Array.Sort(time);
        return (time[time.Length/2],time[^1],allocated);
    }

    private static void BenchSettle()
    {
        var enemies=PrepareCrowd();
        var bindings=Array.ConvertAll(enemies,enemy=>Binding(enemy)!);
        var method=new DynamicMethod("ZeroCorrection",typeof(void),new[]{typeof(object)},typeof(MobDrawChecks),true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass,drawType!);
        if (settle != null)
        {
            var step=il.DeclareLocal(drawType!.GetNestedType("Step",Any)!);
            il.Emit(OpCodes.Ldloca_S,step);
            il.Emit(OpCodes.Initobj,step.LocalType);
            il.Emit(OpCodes.Ldloca_S,step);
            il.Emit(OpCodes.Call,settle);
        }
        else
        {
            var capture=drawType!.GetMethod("Capture",Any)!;
            if (capture.GetParameters().Length!=0)
            {
                il.Emit(OpCodes.Ldc_R8,47.0); il.Emit(OpCodes.Ldc_R8,100.0); il.Emit(OpCodes.Ldc_I4_0);
            }
            il.Emit(OpCodes.Call,capture);
        }
        il.Emit(OpCodes.Ret);
        var call=method.CreateDelegate<Action<object>>();
        long Sweep()
        {
            long start=Stopwatch.GetTimestamp();
            for (int frame=0;frame<4096;frame++)
                foreach (var binding in bindings) call(binding);
            return Stopwatch.GetTimestamp()-start;
        }
        var result=Measure(Sweep,4096);
        Console.WriteLine(FormattableString.Invariant(
            $"COST fixed32 {(settle==null?"Capture":"Settle")} median_us={result.us:F3} max_us={result.max:F3} bytes={result.bytes}"));
        Assert(result.bytes==0, "capture/settle allocated");
    }

    private static void BenchFixedHook()
    {
        var enemies=PrepareCrowd();
        long Sweep()
        {
            long start=Stopwatch.GetTimestamp();
            for (int step=0;step<4096;step++)
                foreach (var enemy in enemies) RunFixed(enemy,0,0);
            return Stopwatch.GetTimestamp()-start;
        }
        var result=Measure(Sweep,4096);
        Console.WriteLine(FormattableString.Invariant(
            $"COST fixed32 fullHook median_us={result.us:F3} max_us={result.max:F3} bytes={result.bytes}"));
    }

    private static void FixedSweep(Mob[] enemies)
    {
        for (int i=0;i<2048;i++)
        {
            now+=Stopwatch.Frequency/60;
            level.ftime++;
            foreach (var enemy in enemies) StressFixed(enemy);
            EndStressFrame(enemies);
        }
    }

    private static void StressFixed(Mob enemy)
    {
        // Restore native foot to 7, so this step's alpha correction is 20 px.
        MobDrawNative.NativeStep(enemy,7-X(enemy),0);
        RunFixed(enemy,0,0);
        MobDrawNative.SpriteUpdate(enemy);
        enemy.spr.syncPos();
    }

    private static void EndStressFrame(Mob[] enemies)
    {
        for (int id=0;id<2;id++)
        {
            // Two zero-correction steps consume the latch before the next overflow.
            var enemy=enemies[id];
            MobDrawNative.NativeStep(enemy,47-X(enemy),0);
            RunFixed(enemy,0,0); RunFixed(enemy,0,0);
        }
    }

    private static void Allocations()
    {
        var enemies=PrepareCrowd();
        var accept=drawType!.GetMethod("Accept",Any)!.CreateDelegate<Action<Mob,int,int,double,int>>();
        var contact=ms.GetMethod("Hook_Mob_contactAttack",Any)!.CreateDelegate<Action<Hook_Mob.orig_contactAttack,Mob,dc.Entity>>(receiver);
        var execute=ms.GetMethod("Hook_OldSkill_execute",Any)!.CreateDelegate<Action<Hook_OldSkill.orig_execute,OldSkill,double?>>(receiver);
        Hook_Mob.orig_contactAttack contactOrig=static (_,_)=>{};
        Hook_OldSkill.orig_execute skillOrig=static (_,_)=>{};
        var skill=NewOldSkill(enemies[1]);
        HeroAt(1000,100);

        void Sweep()
        {
            for (int i=0;i<2048;i++)
            {
                now+=Stopwatch.Frequency/60;
                level.ftime++;
                for (int id=0;id<enemies.Length;id++)
                {
                    var enemy=enemies[id];
                    accept(enemy,7,id+3,11,100);
                    StressFixed(enemy);
                }
                beginDraw();
                foreach (var enemy in enemies) _=MobDrawNative.Submit(enemy.spr);
                contact(contactOrig,enemies[0],target);
                execute(skillOrig,skill,null);
                endDraw();
                EndStressFrame(enemies);
            }
        }
        Sweep(); Sweep();
        double visits=Counter("BeginVisits"), spends=Counter("ContactSpends")+Counter("SkillSpends");
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        Sweep();
        long allocated=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Console.WriteLine($"COST full32 cycles=2048 bytes={allocated} baselineBytes={fixedBaselineBytes} extraBytes={allocated-fixedBaselineBytes} visits={Counter("BeginVisits")-visits}");
        Near(Counter("BeginVisits")-visits,32*2048,"32 active carriers per render");
        Near(Counter("ContactSpends")+Counter("SkillSpends")-spends,2*2048,"backstop paths exercised");
        Assert(allocated==fixedBaselineBytes,$"warmed full pipeline allocated {allocated-fixedBaselineBytes} extra bytes");
    }

    public static void RunCost()
    {
        Initialize();
        foreach (var workload in new[]{"stationary","native","active"})
            try { BenchRender(workload); }
            catch (Exception ex) { Console.WriteLine($"COST diagnostic {workload}: {ex.GetBaseException().Message}"); }
        BenchSettle();
        BenchFixedHook();
    }

    public static void RunFixedBaseline()
    {
        Initialize();
        var enemies=PrepareCrowd();
        FixedSweep(enemies); FixedSweep(enemies);
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        FixedSweep(enemies);
        Console.WriteLine($"FIXED BASELINE cycles=2048 bytes={GC.GetAllocatedBytesForCurrentThread()-bytes}");
    }
}
