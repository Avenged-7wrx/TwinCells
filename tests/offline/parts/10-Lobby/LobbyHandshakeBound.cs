// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.LobbyHandshake (M1 batch B8b; tests-matrix 1.2 row 10: "bound, rewritten for the M1 chain (M0b
// protocol-100 refusal + the CSF handshake prefixes), against TwinCells.dll"; the later row Lobby.handshake moved in). It
// replaces the Alpha2 driver CoopLobby/Test-HandshakeChain.ps1, which ran the VERSION chain (LobbyVersion's prefixes with
// CoopSyncFixes' validators, through the real HarmonyX 2.16.1, on dummy NetNode stand-ins). VERSION is not compiled in M1
// (D-M1-13): the M1 chain is TwinCells.dll's own handshake (legacy NetNode.BuildHelloLine/BuildWelcomeLine and
// TryValidateHandshakeLine, requiring the current protocol and exact build), CoopSyncFixes' four validators and advertisers
// (part 19, ported in B10; until then the copies below, the bodies of the SRC part, CoopSyncFixes.Join.cs,
// .CinematicPresentation.cs and .ElevatorProtocol.cs, as Alpha2's driver copied them, with CoopSyncFixes' Harmony id, priorities and
// registration order), part 10's CAP (module 10, installed through ModuleHost.InstallForTest; its First prefix on
// LobbySession.NotifyProtocolMismatch turns a CAP reject into the "Lobby is full" popup) and M0b's refusal classification
// (TwinCells.Compat.PeerCompat.Classify of the values the validator reports, the text NotifyProtocolMismatch shows).
// One mode, chain: the real legacy methods patched with the real HarmonyX in the child's default context. Each row sends one
// line (built by the patched TwinCells advertisers for a TwinCells peer, or the exact frozen C / Alpha2 / Alpha1 / 0.5.1 / CAP-reject
// line) to the patched validator and checks accepted, the reported protocol, build and failure, and the UI outcome (Accepted;
// LobbyFull when the receiving client's CAP prefix takes the line, LobbyCapRules.IsRejectBuild; otherwise
// Refused:<PeerCompat kind>). The expected values are derived from the rules by hand (each row's comment). Then the chain's
// shape: the CoopSyncFixes prefixes in HarmonyX's order (First cinematic, elevators, RIDE strip; Normal capability) and CAP's
// prefix the only one on NotifyProtocolMismatch (VERSION's V5 prefix is gone), at Priority.First. Every patch is undone.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TwinCells.Compat;
using TwinCells.Identity;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    /// <summary>Copies of the CoopSyncFixes validator and advertiser bodies (SRC CoopSyncFixes.Join.cs:42-66,
    /// CoopSyncFixes.CinematicPresentation.cs:50-79, CoopSyncFixes.ElevatorProtocol.cs:185-228; Alpha2's
    /// Test-HandshakeChain.ps1 CsfPatches), the out parameters as there.</summary>
    public static class HandshakeCsfCopies
    {
        public static void AdvertiseCapability(ref string __result) => __result = __result.TrimEnd('\r', '\n') + "+csf1.3a" + "\n";
        public static void AdvertiseCine(ref string __result) { __result = __result.TrimEnd('\r', '\n') + "+csfcine1" + "\n"; }
        public static void AdvertiseElevators(ref string __result) { __result = __result.TrimEnd('\r', '\n') + "+csfelev1" + "\n"; }
        public static void AdvertiseRide(ref string __result) { __result = (__result ?? "").TrimEnd('\r', '\n') + "+csfelev2" + "\n"; }

        public static bool RequireCapability(ref string line, out int remoteProtocol, out string remoteBuild, out string failure, ref bool __result)
        {
            const string Capability = "+csf1.3a";
            remoteProtocol = 0; remoteBuild = "unknown"; failure = string.Empty;
            var parts = (line ?? string.Empty).TrimEnd('\r', '\n').Split('|');
            if (parts.Length != 3 || !parts[2].EndsWith(Capability, StringComparison.Ordinal)) { __result = false; failure = "Both players require CoopSyncFixes 1.3.0 integration candidate"; if (parts.Length >= 3) remoteBuild = parts[2]; return false; }
            parts[2] = parts[2].Substring(0, parts[2].Length - Capability.Length); line = string.Join("|", parts); return true;
        }

        public static bool RequireCinematicPresentation(ref string line, out int remoteProtocol, out string remoteBuild, out string failure, ref bool __result)
        {
            const string CineCapability = "+csfcine1";
            remoteProtocol = 0; remoteBuild = "unknown"; failure = "";
            var parts = (line ?? "").TrimEnd('\r', '\n').Split('|');
            var build = parts.Length == 3 ? parts[2] : ""; var at = build.IndexOf(CineCapability, StringComparison.Ordinal);
            if (at < 0 || build.IndexOf(CineCapability, at + CineCapability.Length, StringComparison.Ordinal) >= 0 || at + CineCapability.Length < build.Length && build[at + CineCapability.Length] != '+') { __result = false; failure = "Both players require the cinematic presentation capability"; return false; }
            parts[2] = build.Remove(at, CineCapability.Length); line = string.Join("|", parts); return true;
        }

        public static bool RequireElevators(ref string line, out int remoteProtocol, out string remoteBuild, out string failure, ref bool __result)
        {
            const string ElevatorCapability = "+csfelev1";
            remoteProtocol = 0; remoteBuild = "unknown"; failure = "";
            var clean = (line ?? "").TrimEnd('\r', '\n');
            var parts = clean.Split('|'); int at = parts.Length == 3 ? parts[2].IndexOf(ElevatorCapability, StringComparison.Ordinal) : -1;
            if (at < 0 || parts[2].IndexOf(ElevatorCapability, at + ElevatorCapability.Length, StringComparison.Ordinal) >= 0 || at + ElevatorCapability.Length < parts[2].Length && parts[2][at + ElevatorCapability.Length] != '+') { __result = false; failure = "Both peers require the explicit experimental elevator protocol"; return false; }
            parts[2] = parts[2].Remove(at, ElevatorCapability.Length); line = string.Join("|", parts); return true;
        }

        public static void StripElevatorRideToken(ref string line)
        {
            const string Token = "+csfelev2";
            var parts = (line ?? "").TrimEnd('\r', '\n').Split('|'); if (parts.Length != 3) return;
            var b = parts[2]; int at = b.IndexOf(Token, StringComparison.Ordinal);
            if (at < 0 || at + Token.Length < b.Length && b[at + Token.Length] != '+' || b.IndexOf(Token, at + Token.Length, StringComparison.Ordinal) >= 0) return;
            parts[2] = b.Remove(at, Token.Length); line = string.Join("|", parts);
        }
    }

    public static class LobbyHandshakeBound
    {
        private const string Csf = "local.deadcells.syncfixes.1";
        private const string CapOwner = "CoopLobby.Cap.20261110";
        private const BindingFlags Statics = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        private const string CsfJoin = "Both players require CoopSyncFixes 1.3.0 integration candidate";

        private static HarmonyMethod M(string name, int priority) => new HarmonyMethod(typeof(HandshakeCsfCopies).GetMethod(name)) { priority = priority };

        /// <summary>CoopSyncFixes' registrations in its install order (Join, cinematic, elevators, RIDE), on TwinCells.dll's own
        /// NetNode (Alpha2's driver: CsfPatches with these owners and priorities).</summary>
        private static void PatchCsf(MethodBase validate, MethodBase hello, MethodBase welcome)
        {
            var h = new Harmony(Csf);
            foreach (var b in new[] { hello, welcome }) h.Patch(b, postfix: M(nameof(HandshakeCsfCopies.AdvertiseCapability), Priority.Normal));
            h.Patch(validate, prefix: M(nameof(HandshakeCsfCopies.RequireCapability), Priority.Normal));
            foreach (var b in new[] { hello, welcome }) h.Patch(b, postfix: M(nameof(HandshakeCsfCopies.AdvertiseCine), Priority.Last));
            h.Patch(validate, prefix: M(nameof(HandshakeCsfCopies.RequireCinematicPresentation), Priority.First));
            foreach (var b in new[] { hello, welcome }) h.Patch(b, postfix: M(nameof(HandshakeCsfCopies.AdvertiseElevators), Priority.Last));
            h.Patch(validate, prefix: M(nameof(HandshakeCsfCopies.RequireElevators), Priority.First));
            h.Patch(validate, prefix: M(nameof(HandshakeCsfCopies.StripElevatorRideToken), Priority.First));
            foreach (var b in new[] { hello, welcome }) h.Patch(b, postfix: M(nameof(HandshakeCsfCopies.AdvertiseRide), Priority.Last));
        }

        private sealed class Outcome
        {
            public bool Accepted; public int Protocol; public string Build = ""; public string Failure = ""; public string Ui = "";
            public override string ToString() => (Accepted ? "accepted" : "refused") + " p=" + Protocol.ToString(CultureInfo.InvariantCulture) + " b=" + Build + " f=" + Failure + " ui=" + Ui;
        }

        private static Outcome Validate(MethodBase validate, string line, string tag)
        {
            var args = new object?[] { line, tag, null, null, null };
            bool ok;
            try { ok = (bool)validate.Invoke(null, args)!; }
            catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
            var o = new Outcome { Accepted = ok, Protocol = (int)args[2]!, Build = (string?)args[3] ?? "", Failure = (string?)args[4] ?? "" };
            bool client = tag == "WELCOME";
            // the UI outcome: the client's CAP prefix on NotifyProtocolMismatch takes its own reject (LobbyCapClient.cs:27-40),
            // otherwise M0b's refusal text of the PeerCompat kind (LobbySession.NotifyProtocolMismatch, RunLaunchFlow.Compat.cs)
            o.Ui = ok ? "Accepted" : client && global::LobbyCapRules.IsRejectBuild(o.Protocol, o.Build) ? "LobbyFull" : "Refused:" + PeerCompat.Classify(o.Protocol, o.Build);
            return o;
        }

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            if (settings["Mode"] != "chain")
                throw new ArgumentException("unknown mode " + settings["Mode"]);
            var net = typeof(NetNode);
            var validate = net.GetMethod("TryValidateHandshakeLine", Statics)!;
            var hello = net.GetMethod("BuildHelloLine", Statics)!;
            var welcome = net.GetMethod("BuildWelcomeLine", Statics)!;
            var mismatch = typeof(DeadCellsMultiplayerMod.LobbySession).GetMethod("NotifyProtocolMismatch", Statics)!;
            bool installed = false;
            try
            {
                run.Check("legacy-handshake-resolves", validate != null && hello != null && welcome != null && mismatch != null, "NetNode.TryValidateHandshakeLine, BuildHelloLine, BuildWelcomeLine and LobbySession.NotifyProtocolMismatch");
                // part 10 first (module row 10 before CoopSyncFixes' row 19): its CAP prefix on NotifyProtocolMismatch
                BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.Lobby);
                installed = true;
                run.One("m1-module-line", "^CoopLobby 0\\.1\\.0-candidate installed in \\d+ ms: harmony=9 transpilers=0 hooks=0 adopted=0$");
                PatchCsf(validate!, hello!, welcome!);
                var prefixes = Harmony.GetPatchInfo(validate!)?.Prefixes.OrderByDescending(p => p.priority).ThenBy(p => p.index).Select(p => p.owner + "/" + p.PatchMethod.Name + "/" + p.priority.ToString(CultureInfo.InvariantCulture)).ToList() ?? new List<string>();
                run.Check("csf-prefix-order", prefixes.SequenceEqual(new[] { Csf + "/RequireCinematicPresentation/800", Csf + "/RequireElevators/800", Csf + "/StripElevatorRideToken/800", Csf + "/RequireCapability/400" }),
                          string.Join(", ", prefixes));
                var mm = Harmony.GetPatchInfo(mismatch!)?.Prefixes.ToList() ?? new List<Patch>();
                run.Check("cap-only-mismatch-prefix", mm.Count == 1 && mm[0].owner == CapOwner && mm[0].priority == Priority.First,
                          "NotifyProtocolMismatch prefixes: " + string.Join(", ", mm.Select(p => p.owner + "/" + p.priority.ToString(CultureInfo.InvariantCulture))) + " (VERSION's prefix is gone, D-M1-13)");
                string ours = (string)hello!.Invoke(null, null)!, oursW = (string)welcome!.Invoke(null, null)!;
                string tokens = "+csf1.3a+csfcine1+csfelev1+csfelev2";
                run.Check("advertised-hello", ours == "HELLO|" + Product.Protocol.ToString(CultureInfo.InvariantCulture) + "|" + Product.Build + tokens + "\n", ours.TrimEnd('\n'));
                run.Check("advertised-welcome", oursW == "WELCOME|" + Product.Protocol.ToString(CultureInfo.InvariantCulture) + "|" + Product.Build + tokens + "\n", oursW.TrimEnd('\n'));
                string protocol = Product.Protocol.ToString(CultureInfo.InvariantCulture);
                string a2 = "0.8.91+TwinCells-Alpha2";
                var rows = new (string Name, string Tag, string Line, bool Accepted, int Protocol, string Build, string Failure, string Ui)[]
                {
                    // a TwinCells peer of this build with CoopSyncFixes: the four tokens are stripped, protocol and build match
                    ("tc-same-hello", "HELLO", ours, true, Product.Protocol, Product.Build, "", "Accepted"),
                    ("tc-same-welcome", "WELCOME", oursW, true, Product.Protocol, Product.Build, "", "Accepted"),
                    // the same build without CoopSyncFixes: every CSF prefix refuses; Join's runs last (Normal) and its out values stand
                    ("tc-no-csf-hello", "HELLO", "HELLO|" + protocol + "|" + Product.Build + "\n", false, 0, Product.Build, CsfJoin, "Refused:Unknown"),
                    // another Twin Cells build with CoopSyncFixes: the base validator refuses on the build (M0b), kind OtherTwinCellsBuild
                    ("tc-other-hello", "HELLO", "HELLO|" + protocol + "|TwinCells-0.0.1" + tokens + "\n", false, Product.Protocol, "TwinCells-0.0.1", "build TwinCells-0.0.1 does not match " + Product.Build, "Refused:OtherTwinCellsBuild"),
                    ("tc-other-welcome", "WELCOME", "WELCOME|" + protocol + "|TwinCells-0.0.1" + tokens + "\n", false, Product.Protocol, "TwinCells-0.0.1", "build TwinCells-0.0.1 does not match " + Product.Build, "Refused:OtherTwinCellsBuild"),
                    // Frozen C carries the same capabilities but protocol 100. Its HELLO and WELCOME must both be refused.
                    ("frozen-c-hello", "HELLO", "HELLO|100|TwinCells-0.3.0-alpha.0" + tokens + "\n", false, 100, "TwinCells-0.3.0-alpha.0", "protocol 100 is incompatible with " + protocol, "Refused:OtherTwinCellsBuild"),
                    ("frozen-c-welcome", "WELCOME", "WELCOME|100|TwinCells-0.3.0-alpha.0" + tokens + "\n", false, 100, "TwinCells-0.3.0-alpha.0", "protocol 100 is incompatible with " + protocol, "Refused:OtherTwinCellsBuild"),
                    // Alpha2 (VERSION's token first, then the CSF tokens): CSF passes, the base validator refuses protocol 19, kind Alpha2
                    ("alpha2-hello", "HELLO", "HELLO|19|" + a2 + tokens + "\n", false, 19, a2, "protocol 19 is incompatible with " + protocol, "Refused:Alpha2"),
                    ("alpha2-welcome", "WELCOME", "WELCOME|19|" + a2 + tokens + "\n", false, 19, a2, "protocol 19 is incompatible with " + protocol, "Refused:Alpha2"),
                    // Alpha1 (CoopSyncFixes without RIDE): CSF passes, protocol 19 without the Alpha2 token, kind OriginalMod
                    ("alpha1-hello", "HELLO", "HELLO|19|0.8.91+csf1.3a+csfcine1+csfelev1\n", false, 19, "0.8.91", "protocol 19 is incompatible with " + protocol, "Refused:OriginalMod"),
                    // 0.5.1 (no CoopSyncFixes): CSF refuses first and reports protocol 0, so M0b's classifier sees kind Unknown (the
                    // M0b build without CSF reports protocol 19, kind OriginalMod: a text difference CSF brings back in B10)
                    ("base051-hello", "HELLO", "HELLO|19|0.8.91\n", false, 0, "0.8.91", CsfJoin, "Refused:Unknown"),
                    // a CAP reject from a full Twin Cells host (LobbyCapRules.RejectLine of our WELCOME) and from a full Alpha2 host:
                    // CSF strips its tokens, the base validator refuses protocol 0, the client's CAP prefix shows "Lobby is full"
                    ("tc-cap-reject", "WELCOME", global::LobbyCapRules.RejectLine(oursW), false, 0, RejectBuild(global::LobbyCapRules.RejectLine(oursW)), "protocol 0 is incompatible with " + protocol, "LobbyFull"),
                    ("alpha2-cap-reject", "WELCOME", global::LobbyCapRules.RejectLine("WELCOME|19|" + a2 + tokens + "\n"), false, 0, RejectBuild(global::LobbyCapRules.RejectLine("WELCOME|19|" + a2 + tokens + "\n")), "protocol 0 is incompatible with " + protocol, "LobbyFull"),
                };
                foreach (var r in rows)
                {
                    var o = Validate(validate!, r.Line, r.Tag);
                    bool ok = o.Accepted == r.Accepted && o.Protocol == r.Protocol && o.Ui == r.Ui && (r.Accepted || (o.Build == r.Build && o.Failure == r.Failure));
                    run.Check("row:" + r.Name, ok, "got " + o + "; expected " + (r.Accepted ? "accepted" : "refused") + " p=" + r.Protocol.ToString(CultureInfo.InvariantCulture) + " b=" + r.Build + " f=" + r.Failure + " ui=" + r.Ui);
                }
            }
            finally
            {
                BoundKit.Unpatch(Csf);
                if (installed)
                {
                    var rb = HookHub.Rollback(ModuleId.Lobby);
                    run.Check("m1-rollback", rb.Complete && rb.Steps == rb.Done && rb.Steps >= 9, rb.Text);
                }
                run.Check("m1-nothing-left", !BoundKit.Patched(validate!) && !BoundKit.Patched(hello!) && !BoundKit.Patched(welcome!) && !BoundKit.Patched(mismatch!),
                          "patches left on the handshake methods or NotifyProtocolMismatch");
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }

        /// <summary>The build field the base validator reports for a CAP reject line once CoopSyncFixes stripped its tokens: the
        /// reason with the tokens CSF's validators do not remove (the Alpha2 token stays).</summary>
        private static string RejectBuild(string rejectLine)
        {
            var b = rejectLine.TrimEnd('\r', '\n').Split('|')[2];
            foreach (var t in new[] { "+csfcine1", "+csfelev1", "+csfelev2" })
            {
                int at = b.IndexOf(t, StringComparison.Ordinal);
                if (at >= 0) b = b.Remove(at, t.Length);
            }
            return b.EndsWith("+csf1.3a", StringComparison.Ordinal) ? b.Substring(0, b.Length - "+csf1.3a".Length) : b;
        }
    }
}
