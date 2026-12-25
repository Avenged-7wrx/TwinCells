using dc;
using dc.en;
using dc.en.inter;
using dc.tool;
using ModCore.Utilities;
using System.Runtime.InteropServices;
using Game = dc.pr.Game;
using Level = dc.pr.Level;

namespace TwinCells.Modes.SharedLoot;

// Money that is no loot of an enemy or a chest: nuggets, gold piles, a camp fire, and gem items in walls, in cursed chests or
// simply on the floor. Both PCs have a copy of each, and the mirrored weapon of the partner breaks such things as well. The bank is
// one, so one copy pays and the other one goes. Where both play in one room the host's copy pays: his world is the one that is
// saved, and his ledger shares the coins. A guest alone in a room is paid by his own copy, as with chests.
internal sealed partial class NativeLoot
{
    // Paid: the copy of this PC has paid, the partner's must not. Not paid: the guest broke his copy, the host's one has to pay.
    internal Action<Level,string,bool>? FixtureGone;
    // This PC's copies that have paid. A partner who was not on the floor yet hears of them when he comes into the room.
    private readonly List<(Level Room,string Fixture)> spent = new();
    private bool following;
    // The guest has broken these where the host's copy pays. The host can still be loading the floor, or have just left the room. The
    // guest asks again when he comes in (TellSpent), until he hears that it has paid.
    private readonly List<(Level Room,LootFixture Fixture)> asked = new();
    // Nuggets that the guest has broken. Their coins come from the host and fly to him, as they would have done at once offline.
    private readonly List<(int X,int Y,long Until)> broken = new();
    private const int BrokenMs = 3000;
    // Every coin of a pile and every gem of a camp fire comes alone. The hits that are left tell one hit from the next.
    private (IntPtr Fixture,int Left) lastHit;

    private static bool IsCursed(string? producer) => producer is [LootFixture.Cursed,..];
    internal static string CursedSource(CursedChest chest) => FormattableString.Invariant($"{LootFixture.Cursed}{chest.cx}.{chest.cy}");
    private static string? PaidBy(string? producer) => ChestOf(producer) ?? (LootFixture.IsSource(producer) ? producer : null);

    // Around the native call that throws out the money.
    internal SharedLootRun.SharedSource Breaks(Entity fixture,char kind)
    {
        string place = Place(fixture,kind);
        // The room line of a host who walks out comes before his next epoch closes the loot world of the guest, as with chests (Opens).
        bool paid = host || HostElsewhere;
        int left = fixture is PileOfGold pile ? System.Math.Max(0,pile.life) : -1;
        if (!following && (left < 0 || lastHit != (fixture.HashlinkPointer,left)))
        {
            lastHit = (fixture.HashlinkPointer,left);
            string detail = left >= 0 ? "Q" + left.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            if (!paid && Game.Class.ME?.hero is { } me)
            {
                var by = fixture.lastAtkData?.source;
                bool mine = by?.HashlinkPointer == me.HashlinkPointer;
                // PileOfGold.drop #21179 only throws its coins around.
                if (mine && kind == LootFixture.Nugget)
                {
                    long now = Environment.TickCount64;
                    broken.RemoveAll(row => row.Until < now);
                    broken.Add((fixture.cx,fixture.cy,now+BrokenMs));
                }
                // A wall that he scratches open has no attack (HiddenBlock.onActivate #24079).
                if ((mine || by == null) && kind is LootFixture.Wall or LootFixture.Ground && FindsMore(me)) detail = "Q" + LootFixture.Better;
            }
            Gone(fixture._level,place + detail,paid);
        }
        // His loot world is still open. It would give way to the host's roll, and there is none.
        return new(this,!host && paid && !Free ? AloneKill : place);
    }
    private static dc.String? betterSecrets;
    private static bool FindsMore(Hero hero) => hero.inventory?.hasEquipedAffix(betterSecrets ??= "BetterSecrets".AsHaxeString()) == true;
    private static string Place(Entity fixture,char kind) => FormattableString.Invariant($"{kind}{fixture.cx}.{fixture.cy}");

    private void Gone(Level room,string fixture,bool paid)
    {
        if (paid) { if (spent.Count < LootLedger.MaxWorldEntries) spent.Add((room,fixture)); }
        else if (asked.Count < LootLedger.MaxWorldEntries && LootFixture.TryRead(fixture,out var mine)) asked.Add((room,mine));
        FixtureGone?.Invoke(room,fixture,paid);
    }
    internal void TellSpent(Level room)
    {
        foreach (var (level,fixture) in spent)
            if (level.HashlinkPointer == room.HashlinkPointer) FixtureGone?.Invoke(level,fixture,true);
        foreach (var (level,fixture) in asked)
            if (level.HashlinkPointer == room.HashlinkPointer) FixtureGone?.Invoke(level,fixture.Name,false);
    }

    // Three hits of a Shovel throw 5000 gold in gem items out of the Shovel Knight's camp fire (ShovelCampFire.onDamage #15387). The
    // copy that is hit pays, its gems are shared like a gift, and the partner's copy loses the same hit. Each gem starts in the cell of
    // the fire, inside the hit. False: the mirrored Shovel of the partner has struck here. His own PC tells, so nothing falls and the
    // hit does not count.
    private bool Dug(ItemDrop gem,out bool fromFire)
    {
        fromFire = false;
        if (Source != null || draining != null || !LootEquipment.IsTreasure(gem.item) || FireAt(gem) is not { } fire) return true;
        fromFire = true;
        var hit = (fire.HashlinkPointer,System.Math.Max(0,fire.life));
        if (fire.lastAtkData?.source is { } by && by.HashlinkPointer != Game.Class.ME?.hero?.HashlinkPointer)
        {
            // Entity.applyAttackResult #852 has taken the life already, and reads it once more for the end (op220).
            if (lastHit != hit) lastHit = (fire.HashlinkPointer,++fire.life);
            return false;
        }
        if (lastHit == hit) return true;
        lastHit = hit;
        Gone(fire._level,FormattableString.Invariant($"{Place(fire,LootFixture.Fire)}Q{hit.Item2}"),true);
        return true;
    }
    private static ShovelCampFire? FireAt(ItemDrop gem)
    {
        var entities = gem._level.entities;
        for (int i = 0; i < entities.length; i++)
            if (entities.getDyn(i) is ShovelCampFire { destroyed:false } fire && fire.cx == gem.cx && fire.cy == gem.cy) return fire;
        return null;
    }

    // New gear or a gem item that nothing names, on the guest's PC: the gift of an NPC or a scene that he has for himself
    // (LoreManager.onDropLoot #4360, SlayTheSpireNeow.dropItem #26317), so nobody else publishes it. That is certain only at its birth, and
    // it does not depend on his loot world. An enemy and a chest name what they throw out. What a new floor (Level.finalizeCreation
    // #2321) or a save (Level.onReload #2352) brings along runs through init before the player has his first frame there (OnFloor).
    private bool IsGift(ItemDrop drop) => !host && Source == null && draining == null && !namelessFall &&
        drop._level.HashlinkPointer == visited?.HashlinkPointer && (drop.isNew || LootEquipment.IsTreasure(drop.item)) &&
        !Stock(drop) && !Pairs.PairNativeDrops.OwnsActor(drop);

    // A gem item that no common roll explains: out of a cursed chest or a camp fire. Only this PC has seen it, so it is not the
    // partner's as well. The host shares it, the guest offers it (OfferLeftovers). Then both see it and it pays once.
    private bool OwnTreasure(Entity e,ref string? producer)
    {
        if (e is not ItemDrop gem || !LootEquipment.IsTreasure(gem.item)) return false;
        bool cursed = IsCursed(producer);
        if (!cursed && producer != LocalOnly) return false;
        var key = (e.HashlinkPointer,e.__uid);
        if (IsPersonal(key) || occurrences.ContainsKey(key) || clientFloor.Contains(key) || stagedActors.Contains(key) ||
            Pairs.PairNativeDrops.OwnsActor(e)) return false;
        if (cursed)
        {
            if (emptied.Contains((e._level.HashlinkPointer,producer!))) { e.destroy(); return true; }
            Gone(e._level,producer!,true);
        }
        producer = null;
        if (host) return false;
        KeepOwn(gem);
        return true;
    }

    // A gem item that has lain in the room from the start, taken by a player whose partner has no shared id for his copy of it.
    // Both copies fall to the floor on their own, so only the item and its place, more or less, are the same.
    internal void TookTreasure(ItemDrop gem)
    {
        if (!host || !lending && !leftIds.ContainsKey((gem.HashlinkPointer,gem.__uid)))
            Gone(gem._level,new LootFixture(LootFixture.Gem,gem.cx,gem.cy,gem.item.getItemKind().ToString()).Name,true);
    }

    // The guest broke his copy. This one pays for both, unless it has done so already. Not in a room that the host has left: a hidden
    // level has no minimap (Level.hide #2340), and HiddenBlock.onDie would draw its gem on the map of the other room.
    internal void PartnerBroke(Level room,LootFixture fixture)
    {
        if (!host || Game.Class.ME?.curLevel?.HashlinkPointer != room.HashlinkPointer ||
            emptied.Contains((room.HashlinkPointer,fixture.Source)) || Find(room,fixture) is not { } copy) return;
        NextFrame();
        try
        {
            if (copy is PileOfGold pile)
            {
                while (!pile.destroyed && pile.life > fixture.Left) PayPile(pile,pile.life-1);
                return;
            }
            // BetterSecrets makes the gem of a wall bigger. Native asks only the hero of this PC.
            if (fixture.Detail == LootFixture.Better && Game.Class.ME?.hero is { } me && !FindsMore(me))
            {
                if (copy is HiddenBlock wall) wall.levelUpLoot();
                else (copy as HiddenGroundBlock)?.levelUpLoot();
            }
            copy.kill();
        }
        // One nugget less is no reason to end Shared Loot.
        catch (Exception ex) { log("partner fixture failed: " + ex.GetType().Name); }
    }

    // PileOfGold.onDamage #21177: the last hit throws out 230 gold in 30 coins, every other one 90 in 10.
    private static void PayPile(PileOfGold pile,int left)
    {
        double angle = 0.6; // the default of dropLoot #21180
        pile.life = left;
        pile.dropLoot(left == 0 ? 230 : 90,left == 0 ? 30 : 10,ref angle);
        if (left != 0) return;
        pile.life = 1; // Entity.kill does nothing at 0
        pile.kill();
    }

    // The partner's copy has paid. This one breaks without a coin where the player stands, and is simply gone in any other room.
    internal void PartnerSpent(Level room,LootFixture fixture)
    {
        asked.RemoveAll(row => row.Room.HashlinkPointer == room.HashlinkPointer && row.Fixture.Kind == fixture.Kind &&
            Near(fixture,row.Fixture.X,row.Fixture.Y) && row.Fixture.Left >= fixture.Left);
        bool hit = fixture.HasHits && fixture.Left != 0;
        // The partner repeats himself when this player comes into a room. Another gem can have fallen on the same spot by then.
        if (!hit && (emptied.Count >= LootLedger.MaxWorldEntries ||
            !emptied.Add((room.HashlinkPointer,fixture.Kind == LootFixture.Gem ? fixture.Name : fixture.Source)))) return;
        if (Find(room,fixture) is not { } copy) return;
        bool here = Game.Class.ME?.curLevel?.HashlinkPointer == room.HashlinkPointer;
        following = true;
        try
        {
            NextFrame();
            switch (copy)
            {
                case PileOfGold or ShovelCampFire when hit: copy.life = System.Math.Min(copy.life,fixture.Left); break;
                case CursedChest chest: TakeGems(chest.contents); break;
                case not ItemDrop when here: copy.kill(); break;
                case HiddenBlock wall: wall.item = null!; ShowBroken(wall); break;
                case HiddenGroundBlock ground: ground.item = null!; ShowBroken(ground); break;
                default:
                    copy.destroy();
                    room.savedEntities?.remove(copy); // see PartnerTook
                    break;
            }
        }
        catch (Exception ex) { log("partner fixture failed: " + ex.GetType().Name); }
        finally { following = false; }
    }

    // What HiddenBlock.onDie #24084 and HiddenGroundBlock.onDie #24102 leave behind, without their noise. A wall without an item must not
    // have a life left: both read the kind of the item without a look, and that ends the game. At life 0 nothing hits it
    // (Entity.applyAttackResult #852 op0..3) and nothing kills it (Entity.kill #846). A save keeps both.
    private static void ShowBroken(Entity wall)
    {
        wall.life = 0;
        if (wall.outlineShader?.color__ is { } outline) outline.w = 0;
        if (wall.spr is not { destroyed:false, lib.groups: { } groups } sprite) return;
        var name = "override_wallSecretBroken".AsHaxeString();
        if (!groups.exists(name) && !groups.exists(name = "wallSecretBroken".AsHaxeString())) return;
        int frame = 0;
        bool stop = false;
        sprite.set(null!,name,ref frame,ref stop); // null keeps the sprite's own sheet
        wall._level.scroller?.addChildAt(sprite,dc.Const.Class.DP_ROOM_MAIN);
    }

    private static void TakeGems(dc.hl.types.ArrayObj? contents)
    {
        for (int i = (contents?.length ?? 0) - 1; i >= 0; i--)
            if (contents!.getDyn(i) is InventItem item && LootEquipment.IsTreasure(item)) contents.remove(item);
    }

    // A cursed chest hangs on a chain until it is opened, and a gem lies where it has fallen.
    private static bool Near(LootFixture fixture,int x,int y) => System.Math.Abs(x-fixture.X) <= (fixture.Kind == LootFixture.Gem ? 1 : 0) &&
        System.Math.Abs(y-fixture.Y) <= (fixture.Kind is LootFixture.Gem or LootFixture.Cursed ? 12 : 1);

    private Entity? Find(Level room,LootFixture fixture)
    {
        Entity? found = null;
        int nearest = int.MaxValue;
        var entities = room.entities;
        for (int i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity { destroyed:false } e || !IsCopy(e,fixture) || !Near(fixture,e.cx,e.cy)) continue;
            int far = System.Math.Abs(e.cx-fixture.X)*100 + System.Math.Abs(e.cy-fixture.Y);
            if (far >= nearest) continue;
            nearest = far;
            found = e;
        }
        return found;
    }

    private bool IsCopy(Entity e,LootFixture fixture) => fixture.Kind switch
    {
        LootFixture.Nugget => e is GoldNugget,
        LootFixture.Wall => e is HiddenBlock wall && LootEquipment.IsTreasure(wall.item),
        LootFixture.Ground => e is HiddenGroundBlock ground && LootEquipment.IsTreasure(ground.item),
        LootFixture.Pile => e is PileOfGold,
        LootFixture.Fire => e is ShovelCampFire,
        LootFixture.Cursed => e is CursedChest,
        LootFixture.Gem => e is ItemDrop drop && LootEquipment.IsTreasure(drop.item) && drop.item.getItemKind().ToString() == fixture.Detail &&
            !occurrences.ContainsKey((e.HashlinkPointer,e.__uid)) && !leftIds.ContainsKey((e.HashlinkPointer,e.__uid)) && !IsOwn(e),
        _ => false
    };

    // A secret wall leaves its cell solid and hidden (1 and 128) when it breaks. An item that is born in such a cell is invisible and out of
    // reach (ItemDrop #10072 op862 and op945, canBeActivated #10049) until the wall takes it out of that rule (HiddenBlock.onDie #24084
    // op443, HiddenGroundBlock.onDie #24102 op275). Nobody does that for a copy. So the cell is no hidden one while the copy is born. Later
    // an item asks again only if it was hidden then (#10058 op144).
    private readonly ref struct SecretCell
    {
        private readonly Level level;
        private readonly LootSpawn spawn;
        private readonly IntPtr cell;
        private readonly int flags;

        internal SecretCell(Level level,LootSpawn spawn)
        {
            const int Hidden = 128, Secret = Hidden | 1;
            (this.level,this.spawn) = (level,spawn);
            if (spawn.Kind is not (SliceKind.Equipment or SliceKind.Treasure)) return;
            try
            {
                if (level.map is not { collisions: { } cells } map || spawn.X < 0 || spawn.X >= map.wid || spawn.Y < 0) return;
                IntPtr first = cells.bytes;
                long index = (long)spawn.Y*map.wid + spawn.X;
                if (first == 0 || index >= cells.length) return;
                first += (nint)index*sizeof(int);
                int now = Marshal.ReadInt32(first);
                if ((now & Secret) != Secret) return;
                (cell,flags) = (first,now);
                Marshal.WriteInt32(first,now & ~Hidden);
            }
            catch (Exception) { /* a level that is going away has no walls */ }
        }

        // Where the wall lays its own item down (op434 to 496).
        internal void Place(Entity actor)
        {
            if (cell == 0) return;
            var entities = level.entities;
            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not HiddenBlock { destroyed:false } wall || wall.cx != spawn.X || wall.cy != spawn.Y) continue;
                actor.xr = wall.dir == 1 ? 0.6 : 0.4;
                actor.yr = 1;
                actor.cancelVelocities();
                return;
            }
        }

        public void Dispose() { if (cell != 0) Marshal.WriteInt32(cell,flags); }
    }

    // Level.updatedDelayedLoots #2385 op225..296 gives a reward its little jump after the factory. The host's rewards appear on the
    // guest without that caller, so give it to them here. Never use the native random numbers for it.
    private void Drop(Loot loot,LootSpawn spawn)
    {
        bool cell = spawn.Kind == SliceKind.Cell;
        long now = Environment.TickCount64;
        if (!cell && broken.Exists(row => row.X == spawn.X && System.Math.Abs(row.Y-spawn.Y) <= 1 && row.Until >= now) &&
            Game.Class.ME?.hero is { } hero)
        {
            // GoldNugget.onDie #24051 op91..107: a short delay, then straight to the hero who broke it.
            loot.lockFor(0.05 + Random.Shared.NextDouble()*0.2);
            loot.allocateTo(hero);
            return;
        }
        double side = Random.Shared.Next(2)*2-1;
        if (!cell)
        {
            loot.xr = Random.Shared.NextDouble();
            loot.yr = Random.Shared.NextDouble();
        }
        loot.dx = side * Random.Shared.NextDouble() * (cell ? 0.1 : 0.4);
        loot.dy = cell ? -(0.3 + Random.Shared.NextDouble()*0.5) : -(0.2 + Random.Shared.NextDouble()*0.8);
    }
}
