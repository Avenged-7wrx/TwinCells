// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
namespace TwinCells.Modes.SharedLoot;

internal readonly record struct ModeProposal(int Revision, LootMode Mode, string RunId);

// The lobby owns one instance per session and serializes calls on its owner thread.
// The caller supplies capability, readiness, and consent from the current peer.
internal sealed class SessionRules(bool isHost)
{
    private bool _receivedProposal;
    private bool _withdrawn;
    private bool _inRun;

    internal ModeProposal Proposal { get; private set; } = new(0, LootMode.Ordinary, "");
    internal bool HasConsent { get; private set; }
    internal bool Frozen { get; private set; }
    internal bool NeedsConsent => !isHost && _receivedProposal && Negotiated && !HasConsent && !_withdrawn;

    private bool Negotiated => Proposal.Revision > 0;

    internal bool TrySelect(LootMode mode, string runId, bool runtimeReady)
    {
        if (!isHost || Frozen || !ValidMode(mode, runId) || mode == LootMode.SharedLoot && !runtimeReady)
            return false;

        if (mode == Proposal.Mode && runId == Proposal.RunId) return true;
        return Advance(mode, runId);
    }

    internal bool TryReceive(ModeProposal proposal, bool frozen)
    {
        if (isHost || !ValidMode(proposal.Mode, proposal.RunId) ||
            proposal.Revision < Proposal.Revision ||
            proposal.Mode == LootMode.SharedLoot && proposal.Revision == 0)
            return false;

        bool changed = proposal != Proposal;
        if (changed)
        {
            if (proposal.Revision == Proposal.Revision ||
                _inRun && (proposal.Mode != Proposal.Mode || proposal.RunId != Proposal.RunId))
                return false;

            Proposal = proposal;
            HasConsent = _withdrawn = false;
        }

        _receivedProposal = true;
        // A replay of the current proposal preserves a local launch claim.
        Frozen = frozen || _inRun || Frozen && !changed;
        // A frozen host keeps this proposal even if a withdrawal was in flight.
        if (frozen) _withdrawn = false;
        return true;
    }

    internal bool TryConsent(ModeProposal proposal, bool runtimeReady, bool connected, bool peerCapable)
    {
        if (!connected || !Negotiated || _withdrawn || proposal != Proposal || !isHost && !_receivedProposal ||
            Proposal.Mode == LootMode.SharedLoot && (!runtimeReady || !peerCapable))
            return false;

        HasConsent = true;
        return true;
    }

    internal bool TryWithdraw(ModeProposal proposal)
    {
        if (isHost || Frozen || !_receivedProposal || !Negotiated || proposal != Proposal) return false;
        HasConsent = false;
        _withdrawn = true;
        return true;
    }

    internal bool TryApplyWithdrawal(ModeProposal proposal, string nextRunId)
    {
        if (!isHost || Frozen || !Negotiated || proposal != Proposal || !ValidMode(Proposal.Mode, nextRunId) ||
            Proposal.Mode == LootMode.SharedLoot && Proposal.RunId == nextRunId)
            return false;

        return Advance(Proposal.Mode, nextRunId);
    }

    internal void ResetPeer()
    {
        HasConsent = false;
        _receivedProposal = false;
        _withdrawn = false;
    }

    internal bool CanLaunch(bool runtimeReady, bool connected, bool peerCapable)
    {
        if (Proposal.Mode == LootMode.Ordinary)
            return !connected || !Negotiated || HasConsent;

        return runtimeReady && connected && peerCapable && HasConsent;
    }

    internal bool TryFreeze(bool runtimeReady, bool connected, bool peerCapable)
    {
        if (!CanLaunch(runtimeReady, connected, peerCapable)) return false;
        Frozen = true;
        return true;
    }

    // SL3 reports actual local run entry even when a peer change has cleared launch consent.
    internal void MarkInRun()
    {
        _inRun = true;
        Frozen = true;
    }

    // SL3 calls this on return from a run. A Shared Loot host supplies a fresh run ID.
    // A client keeps its freeze until the host sends the next proposal.
    internal bool TryReturnToLobby(string nextRunId = "")
    {
        if (!_inRun) return false;
        if (isHost && Proposal.Mode == LootMode.SharedLoot &&
            (!RunIdentity.Valid(nextRunId) || nextRunId == Proposal.RunId || !Advance(Proposal.Mode, nextRunId)))
            return false;

        _inRun = false;
        if (isHost) Frozen = false;
        return true;
    }

    private bool Advance(LootMode mode, string runId)
    {
        if (Proposal.Revision == int.MaxValue) return false;
        Proposal = new ModeProposal(Proposal.Revision + 1, mode, runId);
        HasConsent = false;
        return true;
    }

    private static bool ValidMode(LootMode mode, string? runId) => mode switch
    {
        LootMode.Ordinary => runId == "",
        LootMode.SharedLoot => RunIdentity.Valid(runId),
        _ => false
    };
}
