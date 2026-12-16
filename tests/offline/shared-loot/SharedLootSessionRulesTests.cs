// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using TwinCells.Modes.SharedLoot;
using static TwinCells.Tests.Offline.SharedLootAssertions;

namespace TwinCells.Tests.Offline;

public static class SharedLootSessionRulesTests
{
    private const string Run = "abcdef0123456789abcdef0123456789";
    private const string OtherRun = "0123456789abcdef0123456789abcdef";

    private static SessionRules HostWithOffer()
    {
        var host = new SessionRules(isHost: true);
        Need(host.TrySelect(LootMode.SharedLoot, Run, runtimeReady: true));
        return host;
    }

    private static bool Consent(SessionRules session, ModeProposal proposal)
        => session.TryConsent(proposal, runtimeReady: true, connected: true, peerCapable: true);

    public static void TestOrdinaryDefaultNeedsNoConsent(TestContext t)
    {
        foreach (bool isHost in new[] { false, true })
        foreach (bool connected in new[] { false, true })
        {
            var session = new SessionRules(isHost);
            Need(session.Proposal == new ModeProposal(0, LootMode.Ordinary, "") && !session.NeedsConsent);
            Need(session.CanLaunch(runtimeReady: false, connected, peerCapable: false));
        }
    }

    public static void TestHostOwnsSelectionAndExactReplayKeepsRevision(TestContext t)
    {
        var host = new SessionRules(isHost: true);
        var client = new SessionRules(isHost: false);
        Need(!client.TrySelect(LootMode.SharedLoot, Run, true));
        Need(!host.TrySelect(LootMode.SharedLoot, Run, false));
        Need(!host.TrySelect(LootMode.SharedLoot, Run.ToUpperInvariant(), true));
        Need(!host.TrySelect((LootMode)2, Run, true));
        Need(host.Proposal.Revision == 0);
        Need(host.TrySelect(LootMode.SharedLoot, Run, true) && host.Proposal.Revision == 1);
        Need(Consent(host, host.Proposal) && host.TrySelect(LootMode.SharedLoot, Run, true));
        Need(host.Proposal.Revision == 1 && host.HasConsent);
    }

    public static void TestTypedOffersRejectMalformedModeRevisionAndRun(TestContext t)
    {
        var client = new SessionRules(isHost: false);
        foreach (var invalid in new[]
        {
            new ModeProposal(-1, LootMode.Ordinary, ""),
            new ModeProposal(0, LootMode.SharedLoot, Run),
            new ModeProposal(1, LootMode.Ordinary, Run),
            new ModeProposal(1, (LootMode)99, ""),
            new ModeProposal(1, LootMode.SharedLoot, ""),
            new ModeProposal(1, LootMode.SharedLoot, new string('g', 32)),
            new ModeProposal(1, LootMode.SharedLoot, Run + "0"),
            new ModeProposal(1, LootMode.SharedLoot, Run.ToUpperInvariant()),
            default
        })
            Need(!client.TryReceive(invalid, frozen: true));
        Need(client.Proposal.Revision == 0 && !client.Frozen && !client.NeedsConsent);
    }

    public static void TestSharedLootHostNeedsReadinessLinkCapabilityAndConsent(TestContext t)
    {
        var host = HostWithOffer();
        Need(!host.CanLaunch(true, true, true));
        Need(!host.TryConsent(host.Proposal, false, true, true));
        Need(!host.TryConsent(host.Proposal, true, false, true));
        Need(!host.TryConsent(host.Proposal, true, true, false));
        Need(Consent(host, host.Proposal) && host.CanLaunch(true, true, true));
        Need(!host.CanLaunch(false, true, true) && !host.CanLaunch(true, false, true) && !host.CanLaunch(true, true, false));
    }

    public static void TestClientOfferReceiptDoesNotConsent(TestContext t)
    {
        var client = new SessionRules(isHost: false);
        var offer = HostWithOffer().Proposal;
        Need(!Consent(client, offer));
        Need(client.TryReceive(offer, frozen: false) && client.NeedsConsent);
        Need(!client.CanLaunch(true, true, true) && !client.TryFreeze(true, true, true));
        Need(!client.TryConsent(offer, true, true, false));
        Need(Consent(client, offer) && client.CanLaunch(true, true, true) && !client.NeedsConsent);
    }

    public static void TestConsentMatchesRevisionModeAndRun(TestContext t)
    {
        var host = HostWithOffer();
        var offer = host.Proposal;
        Need(!Consent(host, offer with { Revision = 0 }));
        Need(!Consent(host, offer with { Revision = 2 }));
        Need(!Consent(host, offer with { Mode = LootMode.Ordinary }));
        Need(!Consent(host, offer with { RunId = OtherRun }));
        Need(Consent(host, offer) && Consent(host, offer));
    }

    public static void TestNewOfferInvalidatesConsentAndRejectsStaleReplay(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        var first = host.Proposal;
        Need(client.TryReceive(first, false) && Consent(client, first));
        Need(client.TryReceive(first, false) && client.HasConsent);
        Need(!client.TryReceive(first with { RunId = OtherRun }, false));
        Need(host.TrySelect(LootMode.SharedLoot, OtherRun, true));
        Need(client.TryReceive(host.Proposal, false) && client.NeedsConsent && !client.HasConsent);
        Need(!client.TryReceive(first, false) && !Consent(client, first));
    }

    public static void TestSwitchBackToOrdinaryRequiresConsentOnLiveLink(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        Need(Consent(host, host.Proposal));
        Need(host.TrySelect(LootMode.Ordinary, "", false));
        Need(client.TryReceive(host.Proposal, false) && client.NeedsConsent);
        Need(!host.CanLaunch(false, true, false) && !client.CanLaunch(false, true, false));
        Need(host.CanLaunch(false, false, false));
        Need(host.TryConsent(host.Proposal, false, true, false) && client.TryConsent(host.Proposal, false, true, false));
        Need(host.CanLaunch(false, true, false) && client.CanLaunch(false, true, false));
    }

    public static void TestWithdrawalRotatesProposalAndRejectsDelayedConsent(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        var old = host.Proposal;
        Need(client.TryReceive(old, false) && Consent(client, old) && Consent(host, old));
        Need(client.TryWithdraw(old) && !client.CanLaunch(true, true, true));
        Need(client.TryReceive(old, false) && !Consent(client, old) && !client.NeedsConsent);
        Need(!host.TryApplyWithdrawal(old, Run) && host.HasConsent);
        Need(host.TryApplyWithdrawal(old, OtherRun) && host.Proposal.Revision == 2 && !host.HasConsent);
        Need(!host.TryApplyWithdrawal(old, Run) && !Consent(host, old));
        Need(client.TryReceive(host.Proposal, false) && client.NeedsConsent && Consent(client, host.Proposal));
    }

    public static void TestReturningToLobbyThawsAndAdvancesProposal(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        var offer = host.Proposal;
        Need(client.TryReceive(offer, false) && Consent(client, offer) && Consent(host, offer));
        Need(host.TryFreeze(true, true, true) && client.TryFreeze(true, true, true));
        Need(!host.TrySelect(LootMode.Ordinary, "", true) && !host.TryApplyWithdrawal(offer, OtherRun));
        Need(!client.TryWithdraw(offer) && !host.TryReturnToLobby(OtherRun));
        Need(client.TryReceive(offer, false) && client.Frozen && client.HasConsent);

        var lobbyClient = new SessionRules(isHost: false);
        Need(lobbyClient.TryReceive(offer, frozen: true));
        bool newerRevisionAccepted = lobbyClient.TryReceive(offer with { Revision = 2 }, frozen: false);

        host.MarkInRun();
        client.MarkInRun();
        Need(!host.TryReturnToLobby(Run) && host.Frozen && host.Proposal == offer);
        var next = new ModeProposal(2, LootMode.SharedLoot, OtherRun);
        bool hostReturned = host.TryReturnToLobby(OtherRun);
        bool clientReturned = client.TryReturnToLobby();
        bool nextRunAccepted = client.TryReceive(next, frozen: false);
        Need(newerRevisionAccepted && hostReturned && clientReturned && nextRunAccepted,
            $"lobby revision accepted={newerRevisionAccepted}, host returned={hostReturned}, client returned={clientReturned}, next run accepted={nextRunAccepted}");
        Need(lobbyClient.NeedsConsent && !lobbyClient.Frozen);
        Need(host.Proposal == next && !host.Frozen && !host.HasConsent && !host.TryReturnToLobby(Run));
        Need(client.Proposal == next && !client.Frozen && client.NeedsConsent);
        Need(!client.TryReceive(offer, frozen: true) && !Consent(client, offer) && !Consent(host, offer));
        Need(host.TrySelect(LootMode.Ordinary, "", true) && host.Proposal == new ModeProposal(3, LootMode.Ordinary, ""));
        Need(client.TryReceive(host.Proposal, host.Frozen) && client.NeedsConsent);
    }

    public static void TestWithdrawnClientCanConsentAgainAfterReconnect(TestContext t)
    {
        foreach (bool frozenHost in new[] { false, true })
        {
            var host = HostWithOffer();
            var client = new SessionRules(isHost: false);
            var offer = host.Proposal;
            Need(client.TryReceive(offer, false) && Consent(client, offer) && Consent(host, offer));
            Need(client.TryWithdraw(offer));
            if (frozenHost)
            {
                Need(host.TryFreeze(true, true, true) && !host.TryApplyWithdrawal(offer, OtherRun));
                Need(client.TryReceive(offer, frozen: true) && client.NeedsConsent,
                    "the host froze the proposal before applying the withdrawal");
            }

            host.ResetPeer();
            client.ResetPeer();
            Need(!client.NeedsConsent && !Consent(client, offer));
            Need(client.TryReceive(offer, host.Frozen) && client.NeedsConsent,
                $"replayed proposal needs fresh consent with host frozen={frozenHost}");
            Need(client.Frozen == frozenHost && Consent(client, offer) && Consent(host, offer));
            Need(client.CanLaunch(true, true, true) && host.CanLaunch(true, true, true));
        }
    }

    public static void TestMarkInRunPinsModeAndRunAfterLosingLaunchConsent(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        var offer = host.Proposal;
        Need(client.TryReceive(offer, false) && Consent(client, offer) && Consent(host, offer));
        host.ResetPeer();
        client.ResetPeer();
        Need(!host.TryFreeze(true, true, true) && !client.TryFreeze(true, true, true));

        host.MarkInRun();
        client.MarkInRun();
        bool hostChanged = host.TrySelect(LootMode.Ordinary, "", true);
        bool clientChanged = client.TryReceive(new ModeProposal(2, LootMode.SharedLoot, OtherRun), false);
        Need(!hostChanged && !clientChanged && host.Frozen && client.Frozen,
            $"in-run host mode change accepted={hostChanged}, client run change accepted={clientChanged}");
        Need(!host.TryApplyWithdrawal(offer, OtherRun));
        Need(!client.TryReceive(new ModeProposal(2, LootMode.Ordinary, ""), false));
        Need(client.TryReceive(offer, false) && !client.TryWithdraw(offer));
        Need(client.TryReceive(offer with { Revision = 2 }, false) && client.Frozen && client.NeedsConsent);
        Need(client.Proposal.Mode == offer.Mode && client.Proposal.RunId == offer.RunId);
    }

    public static void TestFrozenReconnectNeedsFreshConsentForTheSameOffer(TestContext t)
    {
        var host = HostWithOffer();
        var client = new SessionRules(isHost: false);
        var offer = host.Proposal;
        Need(Consent(host, offer) && host.TryFreeze(true, true, true));
        Need(client.TryReceive(offer, true) && client.Frozen && client.NeedsConsent);
        Need(Consent(client, offer));
        host.ResetPeer();
        client.ResetPeer();
        Need(!host.CanLaunch(true, true, true) && !client.CanLaunch(true, true, true));
        Need(!Consent(client, offer) && client.Frozen);
        Need(client.TryReceive(offer, true) && Consent(client, offer) && Consent(host, offer));
        Need(host.CanLaunch(true, true, true) && client.CanLaunch(true, true, true));
    }

    public static void TestMaximumRevisionCannotBeReplacedByWrappedValue(TestContext t)
    {
        var client = new SessionRules(isHost: false);
        var offer = new ModeProposal(int.MaxValue, LootMode.SharedLoot, Run);
        Need(client.TryReceive(offer, false) && Consent(client, offer));
        Need(!client.TryReceive(offer with { Revision = int.MinValue }, false));
        Need(client.Proposal == offer && client.HasConsent);
    }
}
