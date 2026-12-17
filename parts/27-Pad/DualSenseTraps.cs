// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.en.ltrap;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    // At most four recent visible candidates from native updates. Never
    // enumerate entities or step a trap from the gamepad sampler.
    private struct Hazard
    {
        internal LevelTrap? Source;
        internal long Next, Observed;
        internal int Epoch;
        internal bool Inside;
        internal double X,Y,Radius;
    }
    private readonly Hazard[] _hazards = new Hazard[4];
    private long _nextHazard;
    private int _hazardIndex;

    internal void ForgetTraps()
    {
        Array.Clear(_hazards);
        _nextHazard = 0;
    }

    private int TrapSlot(LevelTrap source, int epoch)
    {
        int oldest = 0;
        for (int i=0;i<_hazards.Length;i++)
        {
            ref var candidate = ref _hazards[i];
            if (candidate.Epoch != epoch || candidate.Source == null) { oldest=i;break; }
            if (ReferenceEquals(source,candidate.Source)) return i;
            if (candidate.Observed < _hazards[oldest].Observed) oldest=i;
        }
        _hazards[oldest] = new() {Source=source,Epoch=epoch};
        return oldest;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private MotionSession? TrapOwner(LevelTrap trap)
    {
        if (_hero == null || _invHalfWidth <= 0 || !trap.isOnScreen ||
            Candidate(_hero,CatalogueCue.Trap) is not { Route: MotionRoute.Hd } m ||
            !Same(trap._level,_level) || trap.destroyed) return null;
        return m;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private StompContact NearTrap(MotionSession m, ref Hazard slot, double x, double y, bool entry, long now)
    {
        double dx=x-_heroX, dy=y-_heroY;
        double distance=dx*dx+dy*dy;
        if (!(distance<=72*72 && Math.Abs(dy)<=48))
        {
            if (distance>=96*96 || Math.Abs(dy)>72) slot.Inside=false;
            return default;
        }
        if (entry && slot.Inside) return default;
        slot.Inside=true;
        if (now<slot.Next || _movementOptions?.gamepadRumble!=true || _hero!.life<=0) return default;
        CheckMovementConnection();
        if (m.Epoch!=slot.Epoch || _output?.ActionSession(CatalogueCue.Trap)!=m) return default;
        double q=1-Math.Sqrt(distance)/96;
        return new(){Owner=m,Epoch=slot.Epoch,X=x,Pan=(float)Math.Clamp(dx*_invHalfWidth,-1,1),Gain=(float)(q*q)};
    }

    internal void TrapTrigger(LevelTrap trap, ref StompContact result)
    {
        if (TrapOwner(trap) is not { } m) return;
        double x=(trap.cx+trap.xr)*24, y=(trap.cy+trap.yr)*24;
        if (Math.Abs(x-_heroX)>72 || Math.Abs(y-_heroY)>48) return;
        int index=TrapSlot(trap,m.Epoch);
        ref var slot=ref _hazards[index];
        slot.Observed=m.Now;
        result=NearTrap(m,ref slot,x,y,false,slot.Observed);
        result.Index=index;
    }

    internal void TrapFinished(LevelTrap trap,in StompContact p)
    {
        if (p.Owner is not { } m || m.Epoch!=p.Epoch) return;
        ref var slot=ref _hazards[p.Index];
        if (!ReferenceEquals(slot.Source,trap)) return;
        long now=trap is Shooter ? slot.Observed : m.Now;
        slot.Next=now+400;
        if (!p.Requested) m.Action(CatalogueCue.Trap,p.Pan,p.Gain,stamp:now,expectedEpoch:p.Epoch);
        else if (p.Event!=null)
            QueueSound(p.Event,p.Sound!,m,null,0,p.Pan,p.Gain,SoundFamily.Trap,CatalogueCue.Trap,p.Epoch);
    }

    internal void ObserveTrap(LevelTrap trap)
    {
        if (TrapOwner(trap) is not { } m) return;
        double radius=trap is Spikes ? 0 : trap.radius;
        double x=(trap.cx+trap.xr)*24, y=(trap.cy+trap.yr)*24;
        if (Math.Abs(x-_heroX)>radius+120 || Math.Abs(y-_heroY)>radius+120) return;
        int index=TrapSlot(trap,m.Epoch);
        ref var slot=ref _hazards[index];
        long now=m.Now;
        if (now-slot.Observed>150) slot.Inside=false;
        slot.Observed=now;
        slot.X=x;
        slot.Y=radius>0 ? y-trap.hei*.5 : y;
        slot.Radius=radius;
    }

    internal void ScanTraps(MotionSession m,long now)
    {
        if (_hazards[0].Source==null || now<_nextHazard) return;
        _nextHazard=now+50;
        int choice=-1;
        double nearest=double.MaxValue;
        for(int i=0;i<_hazards.Length;i++)
        {
            int index=(_hazardIndex+i)&3;
            ref var slot=ref _hazards[index];
            if(slot.Source==null || slot.Epoch!=m.Epoch || now-slot.Observed>120 ||
                slot.Source is Shooter) continue;
            double x=slot.X-_heroX, y=slot.Y-_heroY;
            double gap=Math.Abs(Math.Sqrt(x*x+y*y)-slot.Radius);
            if(gap<nearest){nearest=gap;choice=index;}
        }
        if(choice<0)return;
        _hazardIndex=(choice+1)&3;
        ref var p=ref _hazards[choice];
        if(p.Source is not { } source || TrapOwner(source)!=m)return;
        double dx=0,dy=0;
        if(source is Spikes spikes)
        {
            if(!spikes.natural || spikes.inGround)return;
        }
        else
        {
            double angle=source is RotatingAxes axes ? axes.ang : ((RotatingBall)source).ang;
            var (sin,cos)=Math.SinCos(angle);
            dx=cos*p.Radius;dy=sin*p.Radius;
            if(source is RotatingAxes && (_heroX-p.X)*dx+(_heroY-p.Y)*dy<0){dx=-dx;dy=-dy;}
        }
        var near=NearTrap(m,ref p,p.X+dx,p.Y+dy,true,now);
        if(near.Owner!=null){near.Index=choice;TrapFinished(source,in near);}
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static DualSenseFeedback.StompContact s_trap;

    private static void AroundSpikes(Hook_Spikes.orig_goOut orig,Spikes self,bool instant,Ref<bool> ignoreOnOut)
    {
        ref var contact=ref s_trap;
        var outer=contact;
        contact=default;
        var f=Active;
        try
        {
            if(f!=null && !instant)
                try { if(self.inGround)f.TrapTrigger(self,ref contact); }
                catch(Exception e){f.Fault(e);}
            orig(self,instant,ignoreOnOut);
            if(contact.Owner!=null && f!=null)
                try { if(!self.inGround)f.TrapFinished(self,in contact); }
                catch(Exception e){f.Fault(e);}
        }
        finally { contact=outer; }
    }

    private static void AroundTrapShot(Hook_Shooter.orig_trigger orig,Shooter self)
    {
        ref var contact=ref s_trap;
        var outer=contact;
        contact=default;
        var f=Active;
        double cooldown=0;
        dc.tool.skill.OldSkill? skill=null;
        try
        {
            if(f!=null)
                try { f.TrapTrigger(self,ref contact); if(contact.Owner!=null)cooldown=(skill=self.sk).coolDownF; }
                catch(Exception e){contact=default;f.Fault(e);}
            orig(self);
            if(contact.Owner!=null && f!=null)
                try { if(contact.Requested || skill!.coolDownF>cooldown)f.TrapFinished(self,in contact); }
                catch(Exception e){f.Fault(e);}
        }
        finally { contact=outer; }
    }

    private static void AfterAxes(Hook_RotatingAxes.orig_fixedUpdate orig,RotatingAxes self)
    {
        orig(self);
        if(Active is { } f)
            try { f.ObserveTrap(self); }
            catch(Exception e){f.Fault(e);}
    }

    private static void AfterBall(Hook_RotatingBall.orig_fixedUpdate orig,RotatingBall self)
    {
        orig(self);
        if(Active is { } f)
            try { f.ObserveTrap(self); }
            catch(Exception e){f.Fault(e);}
    }

    private static void AfterFixedSpikes(Hook_Spikes.orig_fixedUpdate orig,Spikes self)
    {
        orig(self);
        if(Active is { } f)
            try { if(self.natural && !self.inGround)f.ObserveTrap(self); }
            catch(Exception e){f.Fault(e);}
    }
}
