// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Portions of this file are copied from DeadCellsMultiplayerMod 0.5.1, commit 57af5cf:
//   LegacyValidator  <- server/server.NetNode.Handshake.cs, NetNode.TryValidateHandshakeLine
//   IsTransient      <- SteamP2P/SteamConnect.cs, SteamConnect.IsTransientJoinWorkerError
// Those portions: MIT License, Copyright (c) 2025 Alexey. The full notice is in legacy/LICENSE and in LICENSE
// ("Code derived from DeadCellsMultiplayerMod"); it applies to the copied portions as to the code under legacy/.
//
// Handshake and Steam lobby compatibility (project plan sections 5.6 and 6). LegacyValidator below is a line-for-line copy of
// the 57af5cf NetNode.TryValidateHandshakeLine (legacy/server/server.NetNode.Handshake.cs), parameterised by the local
// protocol and build, so both directions of every pairing are replayed: 0.5.1 (19, "0.8.91"), Alpha2 (19, base build
// plus "+TwinCells-Alpha2..." which its own chain strips before this validator) and Twin Cells (100, Product.Build).
using System;
using System.Globalization;
using TwinCells.Compat;
using TwinCells.Identity;

namespace TwinCells.Tests.Offline
{
    public static class CompatTests
    {
        private const string Alpha2Build = "0.8.91+TwinCells-Alpha2+csf1.3a+csfcine1+csfelev1+csfelev2";
        private const string Alpha2Hello = "HELLO|19|" + Alpha2Build;
        private const string Alpha2Welcome = "WELCOME|19|" + Alpha2Build;
        private const string BaseHello = "HELLO|19|0.8.91";
        private const string BaseWelcome = "WELCOME|19|0.8.91";

        private static bool LegacyValidator(string line, string expectedTag, int localProtocol, string localBuild,
            out int remoteProtocol, out string remoteBuild, out string failure)
        {
            remoteProtocol = 0;
            remoteBuild = "unknown";
            failure = string.Empty;
            if (string.IsNullOrWhiteSpace(line)) { failure = "empty handshake"; return false; }
            var parts = line.Split('|');
            if (parts.Length != 3 || !string.Equals(parts[0], expectedTag, StringComparison.OrdinalIgnoreCase))
            { failure = "legacy or malformed handshake"; return false; }
            remoteBuild = string.IsNullOrWhiteSpace(parts[2]) ? "unknown" : parts[2].Trim();
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out remoteProtocol))
            { failure = "invalid protocol number"; return false; }
            if (remoteProtocol != localProtocol)
            { failure = $"protocol {remoteProtocol} is incompatible with {localProtocol}"; return false; }
            if (!string.Equals(remoteBuild, localBuild, StringComparison.OrdinalIgnoreCase))
            { failure = $"build {remoteBuild} does not match {localBuild}"; return false; }
            return true;
        }

        // Twin Cells side: the legacy validator with the Twin Cells constants, then NotifyProtocolMismatch's classification.
        private static PeerKind OurSide(string line, string tag)
        {
            if (LegacyValidator(line, tag, Product.Protocol, Product.Build, out var p, out var b, out _))
                return PeerKind.Same;
            return PeerCompat.Classify(p, b);
        }

        public static void TestOurOwnLines(TestContext ctx)
        {
            TestContext.Equal("HELLO|100|TwinCells-0.3.0-alpha.0", PeerCompat.HelloLine, "first line");
            TestContext.Equal("WELCOME|100|TwinCells-0.3.0-alpha.0", PeerCompat.WelcomeLine, "welcome line");
            TestContext.Equal(PeerKind.Same, OurSide(PeerCompat.HelloLine, "HELLO"), "our HELLO accepted by us");
            TestContext.Equal(PeerKind.Same, OurSide(PeerCompat.WelcomeLine, "WELCOME"), "our WELCOME accepted by us");
            TestContext.Equal(PeerKind.Same, PeerCompat.ClassifyLine(PeerCompat.HelloLine, "HELLO"), "ClassifyLine own");
            TestContext.Equal(PeerKind.OtherTwinCellsBuild, OurSide("HELLO|100|TwinCells-0.3.0-alpha.1", "HELLO"), "other alpha build refused (exact build match until M6)");
        }

        public static void TestAlpha2AndBaseLinesAreRefusedWithOurText(TestContext ctx)
        {
            // Twin Cells client receives the WELCOME of an Alpha2 / 0.5.1 host; Twin Cells host receives their HELLO.
            TestContext.Equal(PeerKind.Alpha2, OurSide(Alpha2Welcome, "WELCOME"), "Alpha2 WELCOME");
            TestContext.Equal(PeerKind.Alpha2, OurSide(Alpha2Hello, "HELLO"), "Alpha2 HELLO");
            TestContext.Equal(PeerKind.OriginalMod, OurSide(BaseWelcome, "WELCOME"), "0.5.1 WELCOME");
            TestContext.Equal(PeerKind.OriginalMod, OurSide(BaseHello, "HELLO"), "0.5.1 HELLO");
            TestContext.Equal(PeerKind.Alpha2, PeerCompat.Classify(0, "0.8.91+TwinCells-Alpha2[dccoop-cap2]"), "Alpha2 CAP reject");
            TestContext.Equal(PeerKind.Alpha2, PeerCompat.Classify(0, "[dccoop-cap2]"), "Alpha2 CAP reject without token");
            TestContext.Equal(PeerKind.Unknown, OurSide("HELLO|x|0.8.91", "HELLO"), "non-numeric protocol");
            TestContext.Equal(PeerKind.Unknown, OurSide("HELLO|19|a|b", "HELLO"), "four fields");
            TestContext.Equal(PeerKind.OriginalMod, PeerCompat.Classify(19, "0.8.91+TwinCells-Alpha2x"), "longer token is not the Alpha2 token");
            TestContext.Equal(PeerKind.OriginalMod, PeerCompat.Classify(19, "0.8.91+TwinCells-Alpha2+TwinCells-Alpha2"), "repeated token is not the Alpha2 token");

            const string ru = "Партнёр использует Twin Cells Alpha2 или исходный мод. Обоим игрокам нужна Twin Cells 0.3 (Alpha3).";
            const string en = "The partner has Twin Cells Alpha2 or the original mod. Both players need Twin Cells 0.3 (Alpha3).";
            foreach (var kind in new[] { PeerKind.Alpha2, PeerKind.OriginalMod, PeerKind.LegacyLobby })
            {
                TestContext.Equal(ru, PeerCompat.Body(kind, true), "RU refusal text for " + kind);
                TestContext.Equal(en, PeerCompat.Body(kind, false), "EN refusal text for " + kind);
            }
        }

        public static void TestOlderPeersRefuseOurLines(TestContext ctx)
        {
            // 0.5.1 validator (19, "0.8.91") against our lines: refused on the protocol number.
            TestContext.True(!LegacyValidator(PeerCompat.HelloLine, "HELLO", 19, "0.8.91", out _, out _, out var f1), "0.5.1 host refuses our HELLO");
            TestContext.Equal("protocol 100 is incompatible with 19", f1, "0.5.1 failure text");
            TestContext.True(!LegacyValidator(PeerCompat.WelcomeLine, "WELCOME", 19, "0.8.91", out _, out _, out _), "0.5.1 client refuses our WELCOME");
            // Alpha2: its first prefix strips the one +TwinCells-Alpha2 token; our line has none, so its last prefix refuses
            // (LobbyVersionRules.Decide(Absent) = Refuse) before the base validator runs; the base validator would refuse too.
            TestContext.True(!PeerCompat.HasAlpha2Token(Product.Build), "our build field carries no Alpha2 token");
            TestContext.True(!LegacyValidator(PeerCompat.HelloLine, "HELLO", 19, "0.8.91", out _, out _, out _), "Alpha2 base validator refuses too");
        }

        public static void TestRecordableWelcome(TestContext ctx)
        {
            // Review R2-1: the client keeps the first WELCOME for the disconnect-path backstop.
            TestContext.True(PeerCompat.IsRecordableWelcome(Alpha2Welcome), "Alpha2 WELCOME kept");
            TestContext.True(PeerCompat.IsRecordableWelcome(BaseWelcome), "0.5.1 WELCOME kept");
            TestContext.True(PeerCompat.IsRecordableWelcome(PeerCompat.WelcomeLine), "own WELCOME kept (then validated: compatible, no popup)");
            TestContext.True(PeerCompat.IsRecordableWelcome("welcome|100|TwinCells-0.3.0-alpha.1"), "tag case-insensitive, another build kept");
            TestContext.True(!PeerCompat.IsRecordableWelcome("WELCOME|0|0.8.91+TwinCells-Alpha2[dccoop-cap2]"), "CAP reject is never evidence");
            TestContext.True(!PeerCompat.IsRecordableWelcome(BaseHello), "HELLO is not a WELCOME");
            TestContext.True(!PeerCompat.IsRecordableWelcome("ID|2"), "other lines ignored");
            TestContext.True(!PeerCompat.IsRecordableWelcome("WELCOME|19|" + new string('x', 600)), "over 512 characters");
            TestContext.True(!PeerCompat.IsRecordableWelcome("WELCOME|19|0.8.91é"), "non-ASCII");
            TestContext.True(!PeerCompat.IsRecordableWelcome(null), "null");
            // What the backstop then shows: the same classification as the normal path.
            TestContext.Equal(PeerKind.Alpha2, OurSide(Alpha2Welcome, "WELCOME"), "kept Alpha2 WELCOME classified as Alpha2");
            TestContext.Equal(PeerKind.OtherTwinCellsBuild, OurSide("WELCOME|100|TwinCells-0.3.0-alpha.1", "WELCOME"), "kept other-build WELCOME refused too (protocol 100)");
        }

        public static void TestLanguageChoice(TestContext ctx)
        {
            TestContext.True(PeerCompat.IsRussianLanguageId("ru"), "ru");
            TestContext.True(PeerCompat.IsRussianLanguageId("RU"), "RU");
            TestContext.True(PeerCompat.IsRussianLanguageId("ru:2612345"), "workshop ru");
            TestContext.True(!PeerCompat.IsRussianLanguageId("en"), "en");
            TestContext.True(!PeerCompat.IsRussianLanguageId("fr"), "fr");
            TestContext.True(!PeerCompat.IsRussianLanguageId(null), "null");
            TestContext.True(!PeerCompat.IsRussianLanguageId(""), "empty");
        }

        // SteamConnect.IsTransientJoinWorkerError (57af5cf), copied: a refusal must not be retried as transient.
        private static bool IsTransient(string error) =>
            error.IndexOf("host data is unavailable", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("data request failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("callback timeout", StringComparison.OrdinalIgnoreCase) >= 0;

        public static void TestSteamLobbyDecisions(TestContext ctx)
        {
            var b = Product.Build;
            // 0.5.1 / Alpha2 lobby: legacy keys only.
            var v = PeerCompat.DecideLobby("DeadCellsMultiplayerMod", "19", "0.8.91", null, null, "1", out var e);
            TestContext.Equal(LobbyVerdict.RefuseLegacy, v, "legacy lobby refused");
            TestContext.True(PeerCompat.TryParseLobbyRefusal(e, out var kind) && kind == PeerKind.LegacyLobby, "legacy refusal recognised: " + e);
            TestContext.True(!IsTransient(e), "legacy refusal is not a transient worker error");
            TestContext.Equal(PeerCompat.LegacyPeerEn, PeerCompat.Body(kind, false), "legacy lobby text");
            // Our own lobby.
            TestContext.Equal(LobbyVerdict.Ok, PeerCompat.DecideLobby("TwinCells", "100", b, "100", b, "1", out e), "own lobby");
            TestContext.Equal("", e, "no error for own lobby");
            // Our lobby while tc_* still propagate, and any lobby while the legacy keys propagate.
            TestContext.Equal(LobbyVerdict.Wait, PeerCompat.DecideLobby("TwinCells", "100", b, "", "", "1", out _), "own lobby, tc_* not yet visible");
            TestContext.Equal(LobbyVerdict.Wait, PeerCompat.DecideLobby("", "", "", "", "", "", out _), "nothing visible yet");
            TestContext.Equal(LobbyVerdict.Wait, PeerCompat.DecideLobby("SomethingElse", "19", "", null, null, null, out _), "legacy keys incomplete (unknown marker)");
            // Review R2-4: the base mod's marker without tc_proto is refused at once, also for a pre-v0.4.3 lobby that has
            // no protocol/build keys at all.
            TestContext.Equal(LobbyVerdict.RefuseLegacy, PeerCompat.DecideLobby("DeadCellsMultiplayerMod", "19", "", null, null, null, out e), "legacy marker, keys incomplete");
            TestContext.Equal(LobbyVerdict.RefuseLegacy, PeerCompat.DecideLobby("DeadCellsMultiplayerMod", "", "", "", "", "", out e), "pre-v0.4.3 lobby (marker only)");
            TestContext.True(PeerCompat.TryParseLobbyRefusal(e, out kind) && kind == PeerKind.LegacyLobby && !IsTransient(e), "pre-v0.4.3 refusal recognised, not transient");
            var codeRefusal = PeerCompat.LegacyLobbyCodeRefusal("ABCD12");
            TestContext.True(PeerCompat.TryParseLobbyRefusal(codeRefusal, out kind) && kind == PeerKind.LegacyLobby && !IsTransient(codeRefusal), "lobby-code refusal recognised: " + codeRefusal);
            // Another Twin Cells protocol or build.
            TestContext.Equal(LobbyVerdict.RefuseOtherBuild, PeerCompat.DecideLobby("TwinCells", "101", "TwinCells-0.4.0", "101", "TwinCells-0.4.0", "1", out e), "other tc_proto");
            TestContext.True(PeerCompat.TryParseLobbyRefusal(e, out kind) && kind == PeerKind.OtherTwinCellsBuild, "other-build refusal recognised");
            TestContext.Equal(LobbyVerdict.RefuseOtherBuild, PeerCompat.DecideLobby("TwinCells", "100", "TwinCells-0.3.0-alpha.1", "100", "TwinCells-0.3.0-alpha.1", "1", out _), "other build, same proto");
            TestContext.Equal(LobbyVerdict.RefuseOtherBuild, PeerCompat.DecideLobby("TwinCells", "100", b, "100", "x", "1", out _), "tc_build differs");
            // Foreign marker with a tc_proto, and a full lobby.
            TestContext.Equal(LobbyVerdict.RefuseForeign, PeerCompat.DecideLobby("SomethingElse", "100", b, "100", b, "1", out _), "foreign marker");
            TestContext.Equal(LobbyVerdict.RefuseNotJoinable, PeerCompat.DecideLobby("TwinCells", "100", b, "100", b, "0", out e), "not joinable");
            TestContext.True(!PeerCompat.TryParseLobbyRefusal(e, out _), "not-joinable error keeps the legacy text");
            TestContext.True(!PeerCompat.TryParseLobbyRefusal("Steam lobby data request failed", out _), "ordinary errors are not refusals");
        }

        public static void TestLobbyKeys(TestContext ctx)
        {
            TestContext.Equal("dccm_protocol", PeerCompat.LobbyProtocolKey, "legacy protocol key");
            TestContext.Equal("dccm_build", PeerCompat.LobbyBuildKey, "legacy build key");
            TestContext.Equal("tc_proto", PeerCompat.LobbyTcProtoKey, "tc_proto key");
            TestContext.Equal("tc_build", PeerCompat.LobbyTcBuildKey, "tc_build key");
            TestContext.Equal("100", PeerCompat.ProtocolText, "protocol text");
            TestContext.Equal("TwinCells", PeerCompat.LobbyMarkerValue, "dccm_mod value");
        }
    }
}
