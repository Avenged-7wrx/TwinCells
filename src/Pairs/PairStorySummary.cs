using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Buffers.Binary;
using TwinCells.Story;

namespace TwinCells.Pairs;

// Immutable fold of a confirmed prefix. The generation that first confirmed an
// occurrence retains its exact receipt. A cold tip also carries the participant's
// lifetime viewing counts (including skip vs watch), ownership and campaign effects.
internal sealed record PairStoryView(StoryRoute Route, int Step, long Started, long Watched, long Skipped);
internal sealed record PairStoryReward(StoryRoute Route, StoryItem Item, long Earned, long Owned);
internal sealed record PairStoryCounter(int Field, int Input, int Result);
// The authority and the local witness each retain one wire window. A link
// stores an ID discriminator and its full SHA-256 predecessor. The successor
// (the next predecessor or the folded tip) authenticates the complete fact.
internal sealed record PairStoryReplay(byte[] Links, long ReservationRevision,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] byte[]? Visits=null)
{
    internal const int Width=40, Limit=2*StoryWire.Window;
    internal const int VisitBytes=256;
    internal static byte[] Key(StoryEventId id) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(id));

    // At the highest offered revision an unrelated visit can start again at
    // action 1. A clear bit proves absence even on a PC with only the tip.
    // A hit is never a receipt: only the hash chain or the voted archive can
    // acknowledge an occurrence.
    internal static bool VisitSeen(byte[] visits,StoryEventId id,bool record)
    {
        var key=Key(id with {Source=0,Action=0,Kind=0,Step=0});
        for (int i=0;i<4;i++)
        {
            int bit=BinaryPrimitives.ReadUInt16LittleEndian(key.AsSpan(2*i))%(VisitBytes*8);
            byte mask=(byte)(1<<(bit%8));
            if (record) visits[bit/8]|=mask;
            else if ((visits[bit/8]&mask)==0) return false;
        }
        return true;
    }

    internal bool MayHaveReservation(StoryFact fact) => fact.Revision<ReservationRevision ||
        fact.Revision==ReservationRevision && (Visits==null || VisitSeen(Visits,fact.Id,false));
    internal StoryCursor? Find(StoryCursor tip,StoryFact fact)
    {
        var key=Key(fact.Id).AsSpan(0,8);
        for (int i=0;i<Links.Length;i+=Width)
        {
            if (!key.SequenceEqual(Links.AsSpan(i,8))) continue;
            long number=tip.Number-(Links.Length-i)/Width;
            var before=new StoryCursor(number,number==0 ? "" : Convert.ToHexStringLower(Links.AsSpan(i+8,32)));
            var after=PairStorySummary.Advance(before,fact);
            var expected=i+Width==Links.Length ? tip.Hash : Convert.ToHexStringLower(Links.AsSpan(i+Width+8,32));
            if (after.Hash==expected) return after;
            throw new IOException("Conflicting folded pair story event");
        }
        return null;
    }
}
internal sealed record PairStorySummary(StoryCursor Cursor, string Decisions, long RewardRevision,
    int Items, bool BossCellHead, string World, bool Terminal, PairStoryCounter[] Counters,
    PairStoryView[] Views, PairStoryReward[] Rewards,
    PairStoryReplay Replay)
{
    internal static readonly string EmptyDecisions = PairFiles.Hash("[]"u8.ToArray());
    private sealed record Decision(StoryEventId Id,long Revision,StorySource Offer,string Picker,long Request,StoryPhase Phase);
    private static string Link<T>(string prior,T value) =>
        PairFiles.Hash([..Convert.FromHexString(prior),..JsonSerializer.SerializeToUtf8Bytes(value)]);

    internal static StoryCursor Advance(StoryCursor cursor,StoryFact f) =>
        new(checked(cursor.Number+1),Link(cursor.Hash,f));
    internal static string Agree(string prior,StoryFact f) => f.Id.Kind is StoryKind.Step or StoryKind.Finished
        ? prior : Link(prior,new Decision(f.Id,f.Revision,f.Offer,f.Picker,f.Request,f.Phase));

    // Compose conditional assignments by their original native input. Zero and
    // null both match a zero preimage, but an explicit result of zero stays set.
    // Seven boolean counters and two byte counters bound the map to 526 entries.
    private static int? Field(StoryProgress p,int field) => field switch {
        0 => p.KingKilled, 1 => p.CollectorMet, 2 => p.CollectorKilled, 3 => p.GiantKilled,
        4 => p.KickedBackByBerserk, 5 => p.SewerCreature, 6 => p.TickPriest,
        7 => p.SawGiantDisapeared, 8 => p.CavernDoorOpened, _ => throw new InvalidDataException("Unknown story counter")
    };
    private static StoryProgress Set(StoryProgress p,int field,int value) => field switch {
        0 => p with {KingKilled=value}, 1 => p with {CollectorMet=value}, 2 => p with {CollectorKilled=value},
        3 => p with {GiantKilled=value}, 4 => p with {KickedBackByBerserk=value}, 5 => p with {SewerCreature=value},
        6 => p with {TickPriest=value}, 7 => p with {SawGiantDisapeared=value}, _ => p with {CavernDoorOpened=value}
    };

    internal StoryProgress Project(StoryProgress local,string world)
    {
        var result=local with {Items=local.Items|Items,BossCellHead=local.BossCellHead||BossCellHead};
        if (world==World)
            foreach (var c in Counters)
                if (Field(local,c.Field).GetValueOrDefault()==c.Input) result=Set(result,c.Field,c.Result);
        return result;
    }

    internal static PairStorySummary Fold(PairStorySummary? prior,ReadOnlySpan<StoryFact> facts,Action<string>? checkpoint=null)
    {
        var cursor=prior?.Cursor ?? StoryCursor.Empty;
        var decisions=prior?.Decisions ?? EmptyDecisions;
        long revision=prior?.RewardRevision ?? 0;
        int items=prior?.Items ?? 0;
        bool head=prior?.BossCellHead ?? false, terminal=prior?.Terminal ?? false;
        string world=prior?.World ?? "";
        var counters=new List<PairStoryCounter>(prior?.Counters ?? []);
        var views=(prior?.Views ?? []).ToDictionary(v=>(v.Route,v.Step));
        var rewards=(prior?.Rewards ?? []).ToDictionary(r=>(r.Route,r.Item));
        var previous=prior?.Replay.Links ?? [];
        // Until the first personal viewing there is only one recorded wire
        // lane. At that first witness its preceding authority window suffices.
        int old=previous.Length/PairStoryReplay.Width;
        int start=Math.Max(0,old+facts.Length-PairStoryReplay.Limit);
        if (views.Count==0)
        {
            int first=0;
            while (first<facts.Length && facts[first].Id.Kind is not (StoryKind.Step or StoryKind.Finished)) first++;
            start=Math.Max(start,old+first-StoryWire.Window);
        }
        int take=facts.Length-Math.Max(0,start-old);
        int keep=Math.Max(0,old-start)*PairStoryReplay.Width;
        var links=new byte[keep+take*PairStoryReplay.Width];
        previous.AsSpan(previous.Length-keep).CopyTo(links);
        long reservation=prior?.Replay.ReservationRevision ?? -1;
        byte[]? visits=prior?.Replay.Visits;
        int index=0;
        foreach (var f in facts)
        {
            if (f.Id.Kind is StoryKind.Permit or StoryKind.EpisodePrepare && f.Revision>=reservation)
            {
                if (f.Revision>reservation) { reservation=f.Revision; visits=new byte[PairStoryReplay.VisitBytes]; }
                else if (visits!=null && ReferenceEquals(visits,prior?.Replay?.Visits)) visits=(byte[])visits.Clone();
                if (visits!=null) PairStoryReplay.VisitSeen(visits,f.Id,true);
            }
            if (index>=facts.Length-take)
            {
                int at=keep+(index-facts.Length+take)*PairStoryReplay.Width;
                PairStoryReplay.Key(f.Id).AsSpan(0,8).CopyTo(links.AsSpan(at));
                if (cursor.Number!=0) Convert.FromHexString(cursor.Hash).CopyTo(links,at+8);
            }
            index++;
            if (checkpoint!=null && index==(facts.Length+1)/2) checkpoint("during-story-compaction");
            if (world!=f.Id.CoopId) { world=f.Id.CoopId; terminal=false; counters.Clear(); }
            cursor=Advance(cursor,f);
            decisions=Agree(decisions,f);
            if (f.Id.Kind==StoryKind.Commit)
            {
                revision=Math.Max(revision,f.Revision);
                if (StoryRoutes.Award(f.Offer.Route))
                {
                    var key=(f.Offer.Route,f.Offer.Item);
                    var reward=rewards.GetValueOrDefault(key) ?? new(key.Route,key.Item,0,0);
                    rewards[key]=f.Effects.Items!=0 ? reward with {Earned=checked(reward.Earned+1)}
                        : reward with {Owned=checked(reward.Owned+1)};
                }
            }
            items|=f.Effects.Items;
            head|=f.Effects.BossCellHead;
            terminal|=f.Terminal;
            for (int field=0;field<9;field++)
            {
                if (Field(f.Effects,field) is not int next) continue;
                int before=Field(f.Before,field).GetValueOrDefault();
                bool mapped=false;
                for(int i=0;i<counters.Count;i++)
                {
                    var c=counters[i];
                    if(c.Field!=field) continue;
                    mapped|=c.Input==before;
                    if(c.Result==before) counters[i]=c with {Result=next};
                }
                if (!mapped) counters.Add(new(field,before,next));
            }
            if (f.Id.Kind is StoryKind.Step or StoryKind.Finished)
            {
                var key=(f.Offer.Route,f.Id.Step);
                var v=views.GetValueOrDefault(key) ?? new(key.Route,key.Step,0,0,0);
                views[key]=f.Id.Kind==StoryKind.Step ? v with {Started=checked(v.Started+1)}
                    : f.Viewing==StoryReason.Watched ? v with {Watched=checked(v.Watched+1)}
                    : v with {Skipped=checked(v.Skipped+1)};
            }
        }
        return new(cursor,decisions,revision,items,head,world,terminal,
            counters.OrderBy(c=>c.Field).ThenBy(c=>c.Input).ToArray(),
            views.Values.OrderBy(v=>v.Route).ThenBy(v=>v.Step).ToArray(),
            rewards.Values.OrderBy(r=>r.Route).ThenBy(r=>r.Item).ToArray(),new(links,reservation,visits));
    }

    internal bool Same(PairStorySummary? other) => other!=null &&
        this == (other with {Counters=Counters,Views=Views,Rewards=Rewards,Replay=Replay}) &&
        Replay.ReservationRevision==other.Replay.ReservationRevision &&
        Replay.Links.AsSpan().SequenceEqual(other.Replay.Links) && Replay.Visits.AsSpan().SequenceEqual(other.Replay.Visits) &&
        Counters.SequenceEqual(other.Counters) && Views.SequenceEqual(other.Views) && Rewards.SequenceEqual(other.Rewards);

    internal void Validate()
    {
        if (Cursor is not {Number:>0} || !PairFiles.IsHash(Cursor.Hash) || !PairFiles.IsHash(Decisions) ||
            RewardRevision<0 || Items is <0 or >=(1<<13) || !Guid.TryParseExact(World,"N",out var id) || id==Guid.Empty ||
            Counters==null || Counters.Length>526 || Views==null || Rewards==null ||
            Rewards.Length>(int)StoryRoute.PrisonStartOrb*(int)StoryItem.BossRune5 ||
            Views.Length>Enum.GetValues<StoryRoute>().Length*6 ||
            Replay==null || Replay.Links==null || Replay.ReservationRevision < -1 ||
                (Replay.Visits!=null)!=(Replay.ReservationRevision>=0) || Replay.Visits!=null && Replay.Visits.Length!=PairStoryReplay.VisitBytes ||
                Replay.Links.Length==0 || Replay.Links.Length%PairStoryReplay.Width!=0 ||
                Replay.Links.Length/PairStoryReplay.Width>Math.Min(Cursor.Number,PairStoryReplay.Limit))
            throw new InvalidDataException("Invalid pair story summary");
        int prev=-1;
        foreach (var c in Counters)
        {
            if(c==null || c.Field is <0 or >8 || c.Input<0 || c.Result<0 ||
                Math.Max(c.Input,c.Result)>(c.Field is 5 or 6 ? 255 : 1) || c.Field*256+c.Input<=prev)
                throw new InvalidDataException("Invalid pair story counter summary");
            prev=c.Field*256+c.Input;
        }
        prev=-1;
        long remaining=Cursor.Number;
        foreach (var r in Rewards)
        {
            if (r==null || !StoryRoutes.Award(r.Route) || !StoryRoutes.Valid(new(r.Route,r.Item,"summary",0)) ||
                (int)r.Route*16+(int)r.Item<=prev || r.Earned<0 || r.Owned<0 ||
                r.Earned>remaining || r.Owned>remaining-r.Earned)
                throw new InvalidDataException("Invalid pair story reward summary");
            remaining-=r.Earned+r.Owned;
            prev=(int)r.Route*16+(int)r.Item;
        }
        prev=-1;
        foreach (var v in Views)
        {
            if(v==null || !Enum.IsDefined(v.Route) || (uint)v.Step>=(uint)StoryRoutes.Steps(v.Route).Length ||
                (int)v.Route*8+v.Step<=prev || v.Started<0 || v.Watched<0 || v.Skipped<0 ||
                v.Started>remaining || v.Watched>remaining-v.Started || v.Skipped>remaining-v.Started-v.Watched ||
                (v.Skipped!=0 && StoryRoutes.Steps(v.Route)[v.Step]!=StoryPhase.Credits))
                throw new InvalidDataException("Invalid pair story viewing summary");
            remaining-=v.Started+v.Watched+v.Skipped;
            prev=(int)v.Route*8+v.Step;
        }
    }
}
