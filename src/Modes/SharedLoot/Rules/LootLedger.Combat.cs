// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace TwinCells.Modes.SharedLoot;

// Pure optional escrow only. No native combat hook or budget distribution policy is enabled here.
// Funds remain in the displayed shared balance while being unavailable to a second competing spender.
internal sealed partial class LootLedger
{
    public sealed class CombatBudget
    {
        public int Member { get; set; }
        public int Outstanding { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public int Balance { get; set; }
        public int Unheld { get; set; }
        public long Authorized { get; set; }
        public long Spent { get; set; }
        public long Returned { get; set; }
        public long WalletRevision { get; set; }
        public bool Quarantined { get; set; }
        public bool Recalling { get; set; }
    }

    public sealed class CombatCheckpoint
    {
        public int Schema { get; set; } = 1;
        public long[] Authorized { get; set; } = null!;
        public long[] Spent { get; set; } = null!;
        public long[] Returned { get; set; } = null!;
    }

    readonly long[] CombatAuthorized = new long[3], CombatSpent = new long[3], CombatReturned = new long[3];
    readonly bool[] CombatQuarantined = new bool[3];
    bool CombatRecalling;
    int CombatOutstandingCore(int member) => (int)(CombatAuthorized[member] - CombatSpent[member] - CombatReturned[member]);
    int CombatHeldCore() => CombatOutstandingCore(1) + CombatOutstandingCore(2);
    bool CombatCleanCore() => !CombatRecalling && !CombatQuarantined[1] && !CombatQuarantined[2] && CombatHeldCore() == 0;
    CombatBudget CombatBudgetCore(int member) => new CombatBudget
    {
        Member = member,
        Authorized = CombatAuthorized[member],
        Spent = CombatSpent[member],
        Returned = CombatReturned[member],
        Outstanding = CombatOutstandingCore(member),
        Quarantined = CombatQuarantined[member],
        Recalling = CombatRecalling,
        Balance = Balance,
        WalletRevision = WalletRevision,
        Unheld = Balance - HeldMoney - CombatHeldCore()
    };
    public int UnheldMoney
    {
        get
        {
            lock (Gate)
                return Balance - HeldMoney - CombatHeldCore();
        }
    }

    public CombatBudget GetCombatBudget(int member)
    {
        lock (Gate)
        {
            if (member < 1 || member > 2)
                throw new ArgumentOutOfRangeException(nameof(member));
            return CombatBudgetCore(member);
        }
    }

    public bool TryGrantCombat(int member, long expectedAuthorized, int amount, [NotNullWhen(true)] out CombatBudget? result)
    {
        lock (Gate)
        {
            result = null;
            if (member < 1 || member > 2 || World < 1 || CombatRecalling || CombatQuarantined[member] || amount <= 0 || amount > MaxMoney || expectedAuthorized < 0 || expectedAuthorized != CombatAuthorized[member] || CombatAuthorized[member] > long.MaxValue - amount || amount > Balance - HeldMoney - CombatHeldCore())
                return false;
            CombatAuthorized[member] += amount;
            result = CombatBudgetCore(member);
            return true;
        }
    }

    bool ReportCombatCore(int member, long spent)
    {
        if (member < 1 || member > 2 || spent < 0 || spent > CombatAuthorized[member] - CombatReturned[member])
            return false;
        if (spent <= CombatSpent[member])
            return true; // a delayed cumulative report cannot debit twice or rewind
        long delta = spent - CombatSpent[member];
        if (delta > CombatOutstandingCore(member) || delta > Balance || WalletRevision == long.MaxValue)
            return false;
        Balance -= (int)delta;
        CombatSpent[member] = spent;
        WalletRevision++;
        if (CombatOutstandingCore(member) == 0)
            CombatQuarantined[member] = false;
        return true;
    }

    public bool TryReportCombat(int member, long spent, [NotNullWhen(true)] out CombatBudget? result)
    {
        lock (Gate)
        {
            result = null;
            if (!ReportCombatCore(member, spent))
                return false;
            result = CombatBudgetCore(member);
            return true;
        }
    }

    public void BeginCombatRecall()
    {
        lock (Gate)
            CombatRecalling = true;
    }

    public bool CombatRecallReady
    {
        get
        {
            lock (Gate)
                return CombatRecalling && CombatHeldCore() == 0 && !CombatQuarantined[1] && !CombatQuarantined[2];
        }
    }

    public bool TryReturnCombat(int member, long expectedAuthorized, long finalSpent, [NotNullWhen(true)] out CombatBudget? result)
    {
        lock (Gate)
        {
            result = null;
            // Returning unused money is a native stop fence, not a guessed timeout. The peer must have
            // stopped spending this exact complete grant and report its final cumulative debit first.
            if (member < 1 || member > 2 || !CombatRecalling || expectedAuthorized != CombatAuthorized[member] || finalSpent < CombatSpent[member] || !ReportCombatCore(member, finalSpent))
                return false;
            CombatReturned[member] = CombatAuthorized[member] - CombatSpent[member];
            CombatQuarantined[member] = false;
            result = CombatBudgetCore(member);
            return true;
        }
    }

    public bool EndCombatRecall()
    {
        lock (Gate)
        {
            if (!CombatRecalling || CombatHeldCore() != 0 || CombatQuarantined[1] || CombatQuarantined[2])
                return false;
            CombatRecalling = false;
            return true;
        }
    }

    public void QuarantineCombat(int member)
    {
        lock (Gate)
        {
            if (member < 1 || member > 2)
                throw new ArgumentOutOfRangeException(nameof(member));
            if (CombatOutstandingCore(member) > 0)
                CombatQuarantined[member] = true;
        }
    }

    bool CaptureCombatCore([NotNullWhen(true)] out CombatCheckpoint? state)
    {
        state = null;
        if (!CombatCleanCore())
            return false;
        state = new CombatCheckpoint
        {
            Authorized = (long[])CombatAuthorized.Clone(),
            Spent = (long[])CombatSpent.Clone(),
            Returned = (long[])CombatReturned.Clone()
        };
        return true;
    }

    bool RestoreCombatCore(CombatCheckpoint? state)
    {
        if (state == null || state.Schema != 1 || state.Authorized == null || state.Spent == null || state.Returned == null || state.Authorized.Length != 3 || state.Spent.Length != 3 || state.Returned.Length != 3 || state.Authorized[0] != 0 || state.Spent[0] != 0 || state.Returned[0] != 0)
            return false;
        for (int i = 1; i <= 2; i++)
            if (state.Authorized[i] < 0 || state.Spent[i] < 0 || state.Returned[i] < 0 || state.Spent[i] > state.Authorized[i] || state.Returned[i] != state.Authorized[i] - state.Spent[i])
                return false; // no unconfirmed live budget can be recreated by a save
        Array.Copy(state.Authorized, CombatAuthorized, 3);
        Array.Copy(state.Spent, CombatSpent, 3);
        Array.Copy(state.Returned, CombatReturned, 3);
        return true;
    }
}
