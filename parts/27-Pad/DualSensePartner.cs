// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics;
using dc.en;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using TwinCells.Platform.Haptics;

internal sealed partial class DualSenseFeedback
{
    internal bool ObservePartners => _output?.CoopEnabled == true;
    private NetNode? _partnerNet;
    private long _partnerGeneration, _seenAt, _liveSince, _received;
    private int _partnerId, _partnerEpoch;
    private ModEntry.RemoteDownedState? _waiting;
    private MotionSession? _listener;
    // Keep trigger-only shutdown independent of co-op types. _partnerId
    // becomes nonzero before any down edge can hold a typed corpse record.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ForgetPartner()
    {
        _partnerNet = null;
        _listener = null;
        _waiting = null;
        _partnerId = 0;
        _seenAt = _liveSince = 0;
    }

    // Only the already rendered, living peer can arm a later edge. A fresh
    // shell or a new connection starts with no history, even on the same map.
    internal void PartnerView(NetNode net,int id,bool live)
    {
        if (Faulted || !live || net != _movementNet || !net.IsAlive || net.RestartPending ||
            id <= 0 || net.id <= 0 || id == net.id || _downed || _hero == null)
        {
            _liveSince = _seenAt = 0;
            return;
        }
        long generation = net.LootRestartGeneration;
        long now = Stopwatch.GetTimestamp();
        if (generation < 0 || _partnerNet != net || id != _partnerId || generation != _partnerGeneration ||
            now-_seenAt > Stopwatch.Frequency || _liveSince == 0)
        {
            _partnerNet = net;
            _partnerId = id;
            _partnerGeneration = generation;
            _liveSince = now;
            _waiting = null;
        }
        _seenAt = now;
    }

    internal void PartnerEdge(NetNode net,int id,ModEntry.RemoteDownedState? body)
    {
        long live = _liveSince, last = _seenAt;
        _liveSince = _seenAt = 0;
        _waiting = null;
        if (body == null || Faulted || net != _partnerNet || id != _partnerId || id != body.UserId ||
            live == 0 || net != _movementNet || net.RestartPending || _partnerGeneration < 0 ||
            _partnerGeneration != net.LootRestartGeneration || !net.IsAlive ||
            body.ReceivedAtTicks-live < Stopwatch.Frequency/5 || body.ReceivedAtTicks-last > Stopwatch.Frequency ||
            _hero == null || !LocalFeedbackActor(_hero) || _output?.ActionCandidate(CatalogueCue.Partner) is not { } m) return;
        _listener = m;
        _partnerEpoch = m.Epoch;
        _waiting = body;
        _received = body.ReceivedAtTicks;
    }

    // Use the corpse filter's computed comparison. Do not query ZROOM,
    // enumerate avatars or advance the visibility hysteresis here.
    internal void PartnerRoom(NetNode net,ModEntry.RemoteDownedState body,bool same)
    {
        if (_waiting == null || !ReferenceEquals(_waiting,body)) return;
        _waiting = null;
        if (!same || Faulted || _listener is not { } m || net != _partnerNet || net != ModEntry._net ||
            _received != body.ReceivedAtTicks || (ulong)(Stopwatch.GetTimestamp()-_received) > (ulong)Stopwatch.Frequency/2 ||
            !net.IsAlive || net.RestartPending || net.LootRestartGeneration != _partnerGeneration ||
            !double.IsFinite(body.X) || !double.IsFinite(body.Y)) return;
        try
        {
            if (Current(m,_partnerEpoch,CatalogueCue.Partner))
                m.Action(CatalogueCue.Partner,DoorPan(body.X),1,expectedEpoch:_partnerEpoch);
        }
        catch (Exception e) { Fault(e); }
    }

    // ReviveLocalPlayer is called only on the accepted request. On HD this
    // voice owns the entire rising sequence, including the former row 30.
    private bool Rescued(Hero hero,NetNode net)
    {
        if (_output?.CoopEnabled != true || net != ModEntry._net || !net.IsAlive ||
            net.RestartPending || net.id <= 0 || hero.life <= 0 || !LocalFeedbackActor(hero) ||
            InteractionSync.InRemoteHapticAction || _movementOptions?.gamepadRumble!=true) return true;
        if (_output.ActionSession(CatalogueCue.Rescued) is not { } m) return true;
        if (m.Route == MotionRoute.Motors) return false;
        _vibration.Reset();
        m.Action(CatalogueCue.Rescued,0,1);
        return true;
    }
}
