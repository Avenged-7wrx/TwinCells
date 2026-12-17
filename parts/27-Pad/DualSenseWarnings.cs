// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using dc.en;
using dc.en.mob;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    internal bool Warnings => _output?.WarningHooks == true;
    private readonly OldMobSkill?[] _queuedReplays = new OldMobSkill?[32];
    private readonly (Mob? Source,long At)[] _warnings = new (Mob?,long)[3];
    private int _replays, _warning;
    private dc.String? _shotId, _strikeId;
    private OldMobSkill? _shot, _strike;
    private Mob? _archer, _runner;
    private bool _overflow;
    internal void ResetWarnings()
    {
        Array.Clear(_queuedReplays);
        Array.Clear(_warnings);
        _replays = _warning = 0;
        _shotId = _strikeId = null;
        _shot = _strike = null;
        _archer = _runner = null;
        _overflow = false;
    }

    // The pinned fixedUpdate clears queuedOldSkill *before* prepareOnOwnerTarget.
    // Carry a replay mark across this boundary. Fail closed on saturation.
    internal void QueuedWarning(OldMobSkill skill,bool replay)
    {
        for(int i=0;i<_replays;i++)
        {
            if (!ReferenceEquals(skill,_queuedReplays[i])) continue;
            if (!replay) RemoveMark(i);
            return;
        }
        if (!replay) return;
        if (_replays == _queuedReplays.Length) { _overflow = true; return; }
        _queuedReplays[_replays++] = skill;
    }
    private void RemoveMark(int index)
    {
        _queuedReplays[index] = _queuedReplays[--_replays];
        _queuedReplays[_replays] = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Mob? Aim(OldMobSkill skill,bool targeted)
    {
        if (_overflow || MobsSynchronization.IsHapticSkillReplay || _hero==null || _downed) return null;
        for(int i=0;i<_replays;i++)
        {
            if (!ReferenceEquals(skill,_queuedReplays[i])) continue;
            RemoveMark(i);
            return null;
        }
        // f@1623 and f@4978 set owner in the constructor. An exact
        // wrapper identifies the binding until ClearWorld. The id can be
        // rewritten by f@1502, so read it again, like target and charge.
        Mob? mob;
        if (ReferenceEquals(skill,_shot)) mob = _archer;
        else if (ReferenceEquals(skill,_strike)) mob = targeted ? _runner : null;
        else mob = BindWarning(skill,targeted);
        if (mob == null || !(skill.chargeMaxF > 0) || !Same(mob.aTarget,_hero)) return null;
        var id = skill.id;
        if (id == null) return null;
        bool shot = ReferenceEquals(skill,_shot);
        return ReferenceEquals(id,shot ? _shotId : _strikeId) || ConfirmWarningId(id,shot) ? mob : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Mob? BindWarning(OldMobSkill skill,bool targeted)
    {
        if (skill.owner is not Mob mob) return null;
        if (mob is Archer) { _shot = skill; return _archer = mob; }
        if (targeted && mob is Runner) { _strike = skill; return _runner = mob; }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ConfirmWarningId(dc.String id, bool shot)
    {
        // Match the exact, fixed-width UTF-16 names without constructing
        // a span, copying to scratch or reading a trailing code unit.
        if (id.length != (shot ? 5 : 2)) return false;
        nint data = id.bytes;
        if (data == 0) return false;
        const long shoo = 's' | (long)'h'<<16 | (long)'o'<<32 | (long)'o'<<48;
        if (shot ? Marshal.ReadInt64(data)!=shoo || Marshal.ReadInt16(data,8)!='t'
                 : Marshal.ReadInt32(data)!=('c' | 'c'<<16)) return false;
        if (shot) _shotId = id; else _strikeId = id;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Warn(Mob source,OldMobSkill skill)
    {
        if (!(skill.chargeF>0) || source.destroyed || !Same(source.aTarget,_hero) ||
            Witness(source, CatalogueCue.Warning, out float pan, out float gain) is not { Route:MotionRoute.Hd } m) return;
        long now = m.Now;
        ref var slot = ref _warnings[_warning];
        if (slot.Source!=null && now-slot.At<1000) return;
        // The oldest slot is already outside the one-second window.
        // Entries are chronological, so at most the two newer ones matter.
        int last = _warning == 0 ? 2 : _warning-1;
        ref var recent = ref _warnings[last];
        if (now-recent.At < 350)
        {
            ref var prior = ref _warnings[last == 0 ? 2 : last-1];
            if (ReferenceEquals(recent.Source,source) ||
                ReferenceEquals(prior.Source,source) && now-prior.At < 350) return;
        }
        slot = (source,now);
        if (++_warning == _warnings.Length) _warning = 0;
        m.Windup(pan,gain,now);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static OldMobSkill? s_aimed;

    private static void ObserveQueuedAttack(Hook_Mob.orig_queueAttack orig,Mob mob,OldMobSkill skill,bool area,int? data)
    {
        bool replay=MobsSynchronization.IsHapticSkillReplay;
        orig(mob,skill,area,data);
        if (mob is Archer or Runner && Active is { } f)
            try { f.QueuedWarning(skill,replay); } catch (Exception e) { f.Fault(e); }
    }

    private static bool AroundAimedAttack(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig,OldMobSkill self,bool? area,int? data)
    {
        ref var aiming=ref s_aimed;
        var before=aiming;
        aiming=self;
        try { return orig(self,area,data); } finally { aiming=before; }
    }

    private static bool AfterWindup(Hook_OldMobSkill.orig_prepare orig,OldMobSkill self,int? data)
    {
        var f=Active;
        Mob? source=null;
        try { source=f?.Aim(self,ReferenceEquals(self,s_aimed)); } catch (Exception e) { f?.Fault(e); }
        bool started=orig(self,data);
        if (started && source!=null)
            try { f!.Warn(source,self); } catch (Exception e) { f!.Fault(e); }
        return started;
    }
}
