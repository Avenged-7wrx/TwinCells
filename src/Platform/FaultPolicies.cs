// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The five fault policies of the Alpha2 parts (migration design 1.5; infra.md 1.5 and 3.2.1; batch B2). A FaultGate trips when,
// after counting a fault, its consecutive count reaches Consecutive or its total reaches Total. The values are those of
// the pack and the parts (VERIFIED in SRC, infra.md 1.5):
//   Standard   8 / 64   pack PartGate.cs:10-11, LobbyCore.FaultGate, OptFaultGate, BossOutroFaultGate,
//                       CoopBossTargetFaultGate, CoopBranchVisibilityRules.Gate, DeathSoundRules.FaultGate,
//                       NameplateFaultGate, PadFixGate, CoopTransitionGateRules.Gate, ComboFixRules.ShouldTrip
//   Diag       3 / 20   CoopDiagRules.cs:40, 165-178 (with FaultGate.FaultEdge: true once, at the trip)
//   PartyHud   1 / 1    CoopPartyHudRules.cs:231-237 (the first fault trips)
//   ReviveCost 3 / 16   CoopReviveCostRules.cs:49-50
//   Dialog     3 / -    DialogPresenceRules.cs:66-67 (3 consecutive, no total limit: Total = long.MaxValue)
// Decision (B2a, open item G-B2-1 of offline verification): a FaultGate takes a POLICY OBJECT, one of the static
// readonly fields below, not the two numbers. A converted gate site then reads one named, listed member
// (ldsfld FaultPolicies::<Policy>) instead of two integer constants, so G-PARITY's GATE class can pair each old gate type
// with exactly one policy by a reviewed row (B2c writes that member map), and no ldc constant rides along.
// Pure: tests/offline/platform/FaultGateTests.cs.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace TwinCells.Platform
{
    /// <summary>Trip thresholds of a fault gate. Immutable.</summary>
    public readonly struct FaultPolicy
    {
        public FaultPolicy(string name, int consecutive, long total)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("a fault policy has a name", nameof(name));
            if (consecutive < 1)
                throw new ArgumentOutOfRangeException(nameof(consecutive), consecutive, "at least 1");
            if (total < 1)
                throw new ArgumentOutOfRangeException(nameof(total), total, "at least 1");
            Name = name;
            Consecutive = consecutive;
            Total = total;
        }

        public string Name { get; }

        /// <summary>Consecutive faults (without an Ok in between) that trip the gate.</summary>
        public int Consecutive { get; }

        /// <summary>Total faults that trip the gate; long.MaxValue = no total limit.</summary>
        public long Total { get; }

        /// <summary>False for default(FaultPolicy) (no name, no thresholds).</summary>
        public bool IsValid => Name != null && Consecutive >= 1 && Total >= 1;

        /// <summary>The trip rule, applied after counting a fault: consecutive &gt;= Consecutive or total &gt;= Total.</summary>
        public bool ShouldTrip(int consecutive, long total) => consecutive >= Consecutive || total >= Total;

        public override string ToString() =>
            Name + " " + Consecutive.ToString(CultureInfo.InvariantCulture) + "/" +
            (Total == long.MaxValue ? "-" : Total.ToString(CultureInfo.InvariantCulture));
    }

    public static class FaultPolicies
    {
        public static readonly FaultPolicy Standard = new FaultPolicy("Standard", 8, 64);
        public static readonly FaultPolicy Diag = new FaultPolicy("Diag", 3, 20);
        public static readonly FaultPolicy PartyHud = new FaultPolicy("PartyHud", 1, 1);
        public static readonly FaultPolicy ReviveCost = new FaultPolicy("ReviveCost", 3, 16);
        public static readonly FaultPolicy Dialog = new FaultPolicy("Dialog", 3, long.MaxValue);

        /// <summary>The five policies, in the order above.</summary>
        public static IReadOnlyList<FaultPolicy> All { get; } = Array.AsReadOnly(new[] { Standard, Diag, PartyHud, ReviveCost, Dialog });
    }
}
