namespace TwinCells.Pairs;

internal enum DeathReward { Item, Money, Cells }
internal sealed record DeathTickets(Guid Item, Guid Money, Guid Cells)
{
    internal static readonly DeathTickets Empty = new(Guid.Empty, Guid.Empty, Guid.Empty);
    internal Guid Get(DeathReward kind) => kind switch { DeathReward.Item => Item, DeathReward.Money => Money, _ => Cells };
    internal DeathTickets Put(DeathReward kind, Guid id) => kind switch {
        DeathReward.Item => this with { Item = id }, DeathReward.Money => this with { Money = id }, _ => this with { Cells = id }
    };
}

// A receipt moves with the world. The native actor carries the value, so pickup never
// dereferences the claimant's profile. An outstanding actor can be rebuilt after a data-only load.
internal sealed record WorldDrop(string Owner, Guid Ticket, DeathReward Kind, string? Item, int Amount,
    string Level, int Actor, bool Taken);

internal sealed class PairDrops
{
    private static readonly DeathReward[] Kinds = Enum.GetValues<DeathReward>();
    private readonly Dictionary<string,HeroRecord> observed = new(StringComparer.Ordinal);
    private readonly Dictionary<(string,DeathReward,Guid),WorldDrop> receipts = new();
    private readonly Dictionary<string,HeroRecord> confirmed = new(StringComparer.Ordinal);
    internal int? SharedStreak { get; private set; }

    internal void Adopt(PairRevision? revision, PairIdentity pair)
    {
        observed.Clear();
        confirmed.Clear();
        receipts.Clear();
        SharedStreak = null;
        if (revision == null) return;
        foreach (var drop in revision.Manifest.Drops ?? []) receipts.Add((drop.Owner,drop.Kind,drop.Ticket),drop);
        foreach (var id in new[]{pair.Local,pair.Peer})
        {
            var record = HeroRecord.Read(revision.Files[id.HeroFile],id);
            // Old v1 generations have no grant IDs. Both roles derive the same identity from the
            // immutable revision and owner before the first transfer into a v2 world.
            confirmed[id.Value] = Identify(record,revision.Hash);
            if (record.Fields is { } fields)
                SharedStreak = Math.Max(SharedStreak ?? int.MinValue,fields.Counters.MaxKillCount);
        }
    }

    internal void Published(PairRevision revision, PairIdentity pair)
    {
        foreach (var id in new[]{pair.Local,pair.Peer})
            confirmed[id.Value] = HeroRecord.Read(revision.Files[id.HeroFile],id);
        SharedStreak = revision.Manifest.HasRun
            ? confirmed.Values.Max(r=>r.Fields!.Counters.MaxKillCount) : null;
        if (!revision.Manifest.HasRun)
            foreach (var drop in revision.Manifest.Drops ?? [])
                receipts[(drop.Owner,drop.Kind,drop.Ticket)] = drop;
        // Once both owners have confirmed the checkpoint, a taken grant needs a
        // tombstone only while either live or confirmed owner can still report that ticket.
        foreach (var entry in receipts.Where(e=>e.Value.Taken).ToArray())
        {
            var d=entry.Value;
            if (observed.GetValueOrDefault(d.Owner)?.Tickets?.Get(d.Kind) != d.Ticket &&
                confirmed.GetValueOrDefault(d.Owner)?.Tickets?.Get(d.Kind) != d.Ticket)
                receipts.Remove(entry.Key);
        }
    }

    private static int Amount(PersonalProfile? p, DeathReward kind) => p == null ? 0 : kind switch {
        DeathReward.Item => string.IsNullOrEmpty(p.DeathItem) ? 0 : 1, DeathReward.Money => p.DeathMoney, _ => p.DeathCells
    };

    internal HeroRecord Identify(HeroRecord record, string? legacyRevision = null)
    {
        observed.TryGetValue(record.Player,out var last);
        var ids = DeathTickets.Empty;
        foreach (var kind in Kinds)
        {
            var amount = Amount(record.Profile,kind);
            if (amount <= 0) continue;
            var id = record.Tickets?.Get(kind) ?? Guid.Empty;
            if (id == Guid.Empty && Amount(last?.Profile,kind) == amount &&
                (kind != DeathReward.Item || last?.Profile?.DeathItem == record.Profile!.DeathItem))
                id = last?.Tickets?.Get(kind) ?? Guid.Empty;
            if (id == Guid.Empty)
                id = legacyRevision == null ? Guid.NewGuid() : new Guid(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(legacyRevision + record.Player + kind)).AsSpan(0,16));
            ids = ids.Put(kind,id);
        }
        var result = record with { Tickets = ids == DeathTickets.Empty ? null : ids };
        observed[record.Player] = result;
        return result;
    }

    internal static HeroRecord ClearIssued(HeroRecord record, IEnumerable<WorldDrop> drops)
    {
        if (record.Profile == null || record.Tickets == null) return record;
        var p = record.Profile;
        var ids = record.Tickets;
        foreach (var drop in drops)
        {
            if (drop.Owner != record.Player || ids.Get(drop.Kind) != drop.Ticket) continue;
            p = drop.Kind switch { DeathReward.Item => p with { DeathItem=null },
                DeathReward.Money => p with { DeathMoney=0 }, _ => p with { DeathCells=0 } };
            ids = ids.Put(drop.Kind,Guid.Empty);
        }
        return record with { Profile=p,Tickets=ids==DeathTickets.Empty ? null : ids };
    }

    internal WorldDrop[] Snapshot() => receipts.Values.OrderBy(d=>d.Owner,StringComparer.Ordinal)
        .ThenBy(d=>d.Kind).ThenBy(d=>d.Ticket).ToArray();

    // The guest never saves a world image. Keep the unclaimed value and its original
    // ticket in the guest's personal record until pickup. A load can then rebuild it
    // without putting a guest actor UID in the host's world.
    internal HeroRecord Pending(HeroRecord record)
    {
        if (record.Profile is not { } p) return record;
        var ids = record.Tickets ?? DeathTickets.Empty;
        foreach (var drop in receipts.Values)
        {
            if (drop.Taken || drop.Owner != record.Player || Amount(p,drop.Kind) != 0) continue;
            p = drop.Kind switch { DeathReward.Item => p with { DeathItem=drop.Item },
                DeathReward.Money => p with { DeathMoney=drop.Amount }, _ => p with { DeathCells=drop.Amount } };
            ids = ids.Put(drop.Kind,drop.Ticket);
        }
        return p == record.Profile ? record : record with { Profile=p, Tickets=ids };
    }

    // Imported receipts, including legacy grants for either owner, belong to the
    // host's image. The guest binds only its own still-unissued profile tickets.
    internal void GuestWorld() => receipts.Clear();

    internal void NewWorld(bool restart = false)
    {
        if (restart)
        {
            // A second restart may still be reading the very same HEAD. The live
            // receipts know what has been taken since then. Do not replay that HEAD.
            confirmed.Clear();
            observed.Clear();
            foreach (var e in receipts.Where(e=>e.Value.Taken).ToArray()) receipts.Remove(e.Key);
        }
        foreach (var e in receipts.ToArray()) receipts[e.Key]=e.Value with { Level="", Actor=0 };
    }

    internal void Take(string level, int actor, bool exchanged)
    {
        foreach (var entry in receipts)
            if (!entry.Value.Taken && entry.Value.Level == level && entry.Value.Actor == actor)
            {
                receipts[entry.Key] = entry.Value with { Taken=true, Actor=exchanged ? 0 : actor };
                return;
            }
    }

    // HashLink can restore only the low half of a nonvolatile XMM register. Keep the
    // ticket in the record until native creation returns, even when Place is inlined.
    // PairSession holds the placing guard through publication. A failed spawn leaves
    // the old receipt (or no receipt) for retry, without undoing earlier placements.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WorldDrop Bind(WorldDrop drop, string level, Func<WorldDrop,int> materialize)
    {
        var actor = materialize(drop);
        var placed = drop with { Level=level, Actor=actor };
        receipts[(placed.Owner,placed.Kind,placed.Ticket)] = placed;
        return placed;
    }

    internal HeroRecord Deliver(PlayerId local, PlayerId? peer, HeroRecord live, string level,
        Func<WorldDrop,int> materialize)
    {
        live = Identify(live);
        foreach (var drop in receipts.Values.ToArray())
        {
            if (drop.Taken || (drop.Level != level && drop.Level.Length != 0)) continue;
            Bind(drop,level,materialize);
        }
        void Place(HeroRecord source)
        {
            foreach (var kind in Kinds)
            {
                var ticket = source.Tickets?.Get(kind) ?? Guid.Empty;
                if (ticket == Guid.Empty || receipts.ContainsKey((source.Player,kind,ticket))) continue;
                var drop = new WorldDrop(source.Player,ticket,kind,kind==DeathReward.Item ? source.Profile!.DeathItem : null,
                    Amount(source.Profile,kind),level,0,false);
                var placed = Bind(drop,level,materialize);
                if (confirmed.TryGetValue(source.Player,out var owner))
                    confirmed[source.Player]=ClearIssued(owner,[placed]);
            }
        }
        if (confirmed.TryGetValue(local.Value,out var own)) Place(own);
        if (peer is { } partner && confirmed.TryGetValue(partner.Value,out var other)) Place(other);
        Place(live);
        return ClearIssued(live,receipts.Values);
    }
}
