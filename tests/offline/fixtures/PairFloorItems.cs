using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using dc.tool;
using dc.tool._Cooldown;
using dc.tool.hero;
using DeadCellsMultiplayerMod;
using TwinCells.Difficulty;
using TwinCells.Pairs;
using GhostKing = DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing;
using File = System.IO.File;
using Level = dc.pr.Level;
using Path = System.IO.Path;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

// NET13 SAVEFIX. Save and Quit was refused as soon as the host carried an item that had lain on this floor since it was made.
// The generator keeps every item it has made in a record of the floor, and the actor that lies there is built from that same
// item, not from a copy. Hero.pickItem #2008 moves that same item into the inventory. So these rows never put an item into a
// hand: a stand-in of the generator fills the records, stand-ins of Level.finalizeCreation #2321 build the actors from them,
// and the hero takes the item from the actor. Store, projection, guard, both loads and the second save are the shipped ones.
public static partial class PairNativeFixture
{
    static ArrayObj Row(params object[] entries) { var list = VmList(); foreach (var e in entries) list.push(e); return list; }
    static object[] Entries(ArrayObj list) => list == null ? Array.Empty<object>() : Enumerable.Range(0, list.length).Select(list.getDyn).ToArray();
    // One value of a native enum: its class and its parameters.
    static T Case<T>(params object[] values) where T : HaxeEnum
    {
        var made = Blank<T>();
        for (int i = 0; i < values.Length; i++) Set(made, values[i], "Param" + i);
        return made;
    }
    static T Record<T>(params (string Name, object Value)[] slots) where T : class
    {
        var made = Blank<T>();
        foreach (var (name, value) in slots) Set(made, value, name);
        return made;
    }
    static InventItem Gear<T>(string kind, int level, int ammo, params string[] affixes) where T : InventItemKind
    {
        var item = Blank<InventItem>();
        Set(item, Case<T>(Text(kind)), "kind");
        item._itemLevel = level; item.ammo = ammo; item.posID = -1;
        Set(item, Row(affixes.Select(Text).ToArray<object>()), "affixes");
        Set(item, Row(Text("Locked" + kind)), "inactiveAffixes");
        return item;
    }
    static string KindOf(InventItem item) => Get<dc.String>(Get<InventItemKind>(item, "kind"), "Param0").ToString();
    static string Words(ArrayObj list) => string.Join("+", Entries(list).Select(x => x.ToString()));
    // Everything a player can see of an item, and its two companions by name. posID is the slot.
    static string Show(InventItem i) => i == null ? "-" :
        $"{Get<InventItemKind>(i, "kind").GetType().Name}:{KindOf(i)} lv{i._itemLevel} ammo{i.ammo} slot{i.posID} [{Words(Get<ArrayObj>(i, "affixes"))}|{Words(Get<ArrayObj>(i, "inactiveAffixes"))}]" +
        $" pair={(i.pairedItem == null ? "-" : KindOf(i.pairedItem))} alt={(i.altItem == null ? "-" : KindOf(i.altItem))}";
    static string Hands(Game game) => string.Join("\n", Entries(game.hero.inventory.items).Cast<InventItem>().Select(Show));
    static Level[] Rooms(Game game) => Entries(game.subLevels).Cast<Level>().ToArray();

    // The objects of a floor that name an item, walked through the lists and enum values between them.
    static IEnumerable<(HaxeObject Owner, InventItem Item)> Named(HaxeObject owner)
    {
        IEnumerable<InventItem> Inside(object value) => value switch
        {
            InventItem item => new[] { item },
            ArrayObj list => Entries(list).SelectMany(Inside),
            HaxeEnum or HaxeVirtual or dc.haxe.ds.StringMap => Slots(value).SelectMany(s => Inside(s.Value)),
            _ => Array.Empty<InventItem>()
        };
        return Slots(owner).SelectMany(s => Inside(s.Value)).Select(item => (owner, item));
    }
    static IEnumerable<HaxeObject> Actors(Game game) => Rooms(game).SelectMany(l => Entries(l.savedEntities)).Cast<HaxeObject>().Where(e => e is not Hero);
    static IEnumerable<HaxeObject> Records(Game game) => Rooms(game).SelectMany(l => Entries(l.map.rooms).Cast<Room>().SelectMany(r =>
            new HaxeObject[] { r, Get<MerchantData>(r, "merchant") }.Concat(Entries(Get<ArrayObj>(r, "mobs")).Cast<HaxeObject>()))
        .Concat(Entries(Get<ArrayObj>(l, "loreManagers")).Cast<HaxeObject>())).Where(o => o != null);
    static string Floor(IEnumerable<HaxeObject> owners) => string.Join("\n", owners.SelectMany(Named)
        .Select(n => n.Owner.GetType().Name + " " + Show(n.Item)).Order(StringComparer.Ordinal));
    // The items in the hand that are the very objects of the floor's records.
    static string Ties(Game game) => string.Join(",", Records(game).SelectMany(Named).Select(n => n.Item)
        .Where(i => Entries(game.hero.inventory.items).Any(h => ReferenceEquals(h, i))).Select(KindOf).Order(StringComparer.Ordinal));
    // The passive powers of the hero's skills, and every power that his floor runs.
    static dc.PassivePower[] Passive(Game game) => Entries(Get<ArrayObj>(game.hero.activeSkillsManager, "passivePowers")).OfType<dc.PassivePower>().ToArray();
    static dc.Power[] Running(Game game) => Rooms(game).SelectMany(l => Entries(Get<ArrayObj>(l, "powers"))).Cast<dc.Power>().ToArray();
    static string Powers(Game game) => string.Join("\n", Passive(game).Select(p => $"{p.GetType().Name} of {Show(p.item)} wait=" +
        string.Join("+", Entries(Get<ArrayObj>(Get<Cooldown>(p, "cd"), "cdList")).Select(t => Get<double>(t, "frames")))));
    static string Buffs(Game game) => string.Join(",", Running(game).Where(p => p is not dc.PassivePower).Select(p => p.GetType().Name));

    // One player's world: the main map and a room behind a Z door, with the same records in both players' games.
    sealed class ItemFloor
    {
        internal readonly Game Game;
        internal readonly Room Room, SideRoom;
        internal readonly Level Side;
        internal Hero Hero => Game.hero;

        internal ItemFloor(int marker)
        {
            Game = Player(marker);
            Populated(Game, "PrisonStart", 9);
            Room = Add(Game.curLevel);
            Side = Blank<Level>();
            Side.game = Game; Side.__uid = 4000 + marker;
            Side.map = Blank<LevelMap>(); Side.map.id = Text("PrisonStart"); Side.map.seed = 77;
            Side.entities = Row(); Side.savedEntities = Side.entities;
            SideRoom = Add(Side);
            Game.subLevels = Row(Game.curLevel, Side);
            Set(Game.curLevel, Row(), "powers"); Set(Side, Row(), "powers");
            Hero.activeSkillsManager = Record<HeroActiveSkillsManager>(("hero", Hero), ("activeSkills", Row()), ("passivePowers", Row((object)null)));
            // What he brought from the floor before. No record of this floor names it.
            Hero.inventory.items = Row(Gear<InventItemKind.Weapon>("BroadSword" + marker, 3, 0, "Kept"));
            ((InventItem)Hero.inventory.items.getDyn(0)).posID = 0;
            Lay(Gear<InventItemKind.Weapon>("StartBow", 1, 18, "StartItem"));
            Lay(Gear<InventItemKind.Active>("Left", 2, 0, "Untouched"));
        }

        static Room Add(Level level)
        {
            var room = Blank<Room>();
            Set(room, level.map, "map"); Set(room, Row(), "loots"); Set(room, Row(), "mobs"); Set(room, Row(), "secretLevels");
            level.map.rooms = Row(room);
            return room;
        }
        internal T Stand<T>(T actor, Level level = null) where T : dc.Entity
        {
            level ??= Game.curLevel;
            actor._level = level; actor.__uid = actor.lastUniqId = 5000 + actor.HashlinkPointer.ToInt32();
            level.entities.push(actor);
            return actor;
        }
        internal ItemDrop Drop(InventItem item, Level level = null)
        { var drop = Blank<ItemDrop>(); Set(drop, item, "item"); return Stand(drop, level); }
        // Level.attachRoomLoots #2368 op 73..169: FreeItem(cx, cy, item, altar) hands its item to the actor.
        internal ItemDrop Lay(InventItem item, bool side = false)
        {
            Get<ArrayObj>(side ? SideRoom : Room, "loots").push(Case<RoomLoot.FreeItem>(8, 5, item, false));
            return Drop(item, side ? Side : null);
        }
        internal void Loot(RoomLoot record) => Get<ArrayObj>(Room, "loots").push(record);
        // Entity.destroy, then Level.unregisterEntity #2358.
        internal void Gone(dc.Entity actor) => actor._level.entities.remove(actor);

        // ItemDrop.onActivate #10050 -> Hero.pickItem #2008 -> closure #18933: the same item goes into the inventory.
        internal InventItem Take(ItemDrop drop, int slot = 1)
        {
            PairNativeDrops.ActivateItem((d, hero, _) => { Hold(Get<InventItem>(d, "item"), slot); Gone(d); }, drop, Hero, false);
            return Get<InventItem>(drop, "item");
        }
        internal InventItem Hold(InventItem item, int slot = 1) { item.posID = slot; Hero.inventory.items.push(item); return item; }
        // Hero.dropAndUpdateItem #2000 returns the same item, and a new drop is built from it.
        internal ItemDrop Swap(InventItem old) { Hero.inventory.items.remove(old); old.posID = -1; return Drop(old); }
        // HeroActiveSkillsManager.onEquippedItemsUpdated #4594 op 133..149 for a skill with the tag PassivePower: $PassivePower.create #4620.
        // $Power.__constructor__ #4318 puts the power into the list of the level (op 15) and gives it timers of its own (op 32..36).
        internal void Equip<T>(InventItem skill) where T : dc.PassivePower
        {
            var wait = Record<CdInst>(("k", 257949696), ("frames", 30.5));
            var power = Record<T>(("owner", Hero), ("item", skill), ("cd", Record<Cooldown>(("cdList", Row(wait)))));
            Get<ArrayObj>(Game.curLevel, "powers").push(power);
            Get<ArrayObj>(Hero.activeSkillsManager, "passivePowers").push(power);
        }
        ItemDrop Lying(string kind) => Entries(Game.curLevel.entities).OfType<ItemDrop>().First(d => KindOf(Get<InventItem>(d, "item")) == kind);
        internal ItemDrop StartBow => Lying("StartBow");
        internal ItemDrop LeftOne => Lying("Left");
    }

    // Every way in which the generator hands an item to a player, and what he can do with it afterwards.
    static readonly (string Name, Action<ItemFloor> Take)[] FloorSources =
    {
        ("start-weapon", f => { var bow = f.Take(f.StartBow); bow.ammo = 11; }),
        ("floor-skill", f => f.Take(f.Lay(Gear<InventItemKind.Active>("DoubleCrossbow", 4, 2, "Burn", "Ice")), 2)),
        ("altar", f =>
        {
            var item = Gear<InventItemKind.Weapon>("Rapier", 5, 0, "Crit");
            f.Loot(Case<RoomLoot.FreeItem>(20, 5, item, true));
            var altar = f.Stand(Blank<ItemAltar>()); Set(altar, item, "item");
            f.Hold(item); f.Gone(altar); // ItemAltar.onActivate #16515 op 161
        }),
        ("treasure-chest", f => Open<TreasureChest>(f, false, "ChestSpear")),
        ("cursed-chest", f => Open<CursedChest>(f, true, "CursedAxe")),
        ("secret-wall", f =>
        {
            var item = Gear<InventItemKind.Active>("WallBomb", 3, 0);
            f.Loot(Case<RoomLoot.HiddenBlock>(3, 4, 2, item));
            var wall = f.Stand(Blank<HiddenBlock>()); Set(wall, item, "item");
            Set<InventItem>(wall, null, "item"); f.Take(f.Drop(item), 2); // HiddenBlock.onDie #24084 op 376..715
        }),
        ("legendary-altar", f =>
        {
            var item = Gear<InventItemKind.Weapon>("Lantern", 7, 0, "Legendary");
            f.Loot(Case<RoomLoot.LegendaryAltar>(item, 30, 5));
            var altar = f.Stand(Blank<LegendaryAltar>()); Set(altar, item, "item");
            f.Hold(item); Set<InventItem>(altar, null, "item"); // LegendaryAltar.onActivate #18915 op 174
        }),
        ("known-blueprint", f =>
        {
            var item = Gear<InventItemKind.Weapon>("Whip", 3, 0);
            f.Loot(Case<RoomLoot.FreeBlueprint>(6, 5, Text("Whip"), item)); // #2368 op 547..553
            f.Take(f.Drop(item));
        }),
        ("shop", f =>
        {
            InventItem bought = Gear<InventItemKind.Weapon>("ShopHammer", 4, 0, "Bought"), other = Gear<InventItemKind.Weapon>("ShopDagger", 4, 0);
            // Level.attachMerchants #2369 op 62..110: one booth for each entry, and the entry stays.
            object Entry(InventItem i) => Record<virtual_cat_i_oldCat_p_>(("i", i), ("p", 500));
            var stock = Record<MerchantData>(("items", Row(Entry(bought), Entry(other))));
            Set(f.Room, stock, "merchant");
            var booths = new[] { bought, other }.Select(i => { var b = f.Stand(Blank<ShopBooth>()); Set(b, i, "item"); return b; }).ToArray();
            f.Hold(bought); f.Gone(booths[0]); // ShopBooth.onActivate #18851 op 118
        }),
        ("boss-weapon", f => Kill(f, Gear<InventItemKind.Weapon>("BossScythe", 6, 0, "Boss"), 1)),
        ("elite-amulet", f => Kill(f, Gear<InventItemKind.Talisman>("Talisman", 6, 0, "MoreLife", "Speed"), -1)),
        ("lore-object", f =>
        {
            var item = Gear<InventItemKind.Weapon>("KnightSword", 2, 0);
            f.Loot(Case<RoomLoot.LoreEventExaminableDrop>(item, Text("corpse")));
            f.Take(f.Drop(item)); // LoreManager.onDropLoot #4360 op 57..70
        }),
        ("lore-scene", f =>
        {
            var item = Gear<InventItemKind.Active>("SceneTrap", 2, 0);
            var lore = Blank<LoreManager>(); Set(lore, f.Room, "r"); Set(lore, f.Game.curLevel, "level");
            Set(lore, Record<dc.haxe.ds.StringMap>(("corpse", Row(Case<LoreEvent.LE_InvItem>(item)))), "allEvents");
            Set(f.Game.curLevel, Row(lore), "loreManagers");
            f.Take(f.Drop(item), 2); // #32581 op 14
        }),
        ("side-room", f => f.Take(f.Lay(Gear<InventItemKind.Weapon>("SideRoomPan", 4, 0, "Behind a door"), side: true))),
        ("secret-level", f =>
        {
            var item = Gear<InventItemKind.Weapon>("SecretRoomClaw", 4, 0);
            // Level.generateSecretExit #2370 op 1318, Game.genSecretLevel #652 op 80: it goes into the chest of that level.
            Get<ArrayObj>(f.Room, "secretLevels").push(item);
            Set(f.Stand(Blank<TreasureChest>(), f.Side), Row(), "contents");
            f.Take(f.Drop(item, f.Side));
        }),
        ("rift-reward", f =>
        {
            var item = Gear<InventItemKind.Weapon>("RiftBlade", 5, 0, "Challenge");
            f.Gone(f.Lay(item, side: true));
            f.Take(f.Drop(item)); // ChallengeManager.success #3278 op 49..54
        }),
        ("dropped-and-taken-again", f =>
        {
            var bow = f.Take(f.StartBow);
            var other = f.Take(f.Lay(Gear<InventItemKind.Weapon>("Swapped", 2, 0)));
            var back = f.Swap(bow);
            bow = f.Take(back); f.Swap(other); // the bow is held again, the other one lies there again
        }),
        ("backpack", f => { f.Take(f.StartBow); f.Take(f.Lay(Gear<InventItemKind.Weapon>("BackpackAxe", 4, 0, "Stowed")), 3); }),
        ("dual-weapon", f =>
        {
            var main = f.Lay(Gear<InventItemKind.Weapon>("DualMain", 4, 0, "Twin"));
            // Hero.pickItem op 1365..1368: the second half is a copy, and each half names the other one.
            var item = f.Take(main, 0); var half = Gear<InventItemKind.Weapon>("DualHalf", 4, 0, "Twin");
            item.pairedItem = half; half.pairedItem = item; f.Hold(half);
            f.Hero.inventory.items.remove(f.Hero.inventory.items.getDyn(0));
        }),
        ("other-form", f =>
        {
            // SnakeSwordWeapon.swapWeapon #35816: the form in the hand is a copy that only the item of the record names.
            var item = f.Take(f.Lay(Gear<InventItemKind.Weapon>("SnakeSword", 4, 0, "Long"))); var form = Gear<InventItemKind.Weapon>("SnakeSwordAlt", 4, 0, "Long");
            item.altItem = form; f.Hero.inventory.items.remove(item); f.Hold(form);
        }),
        ("vampirism", f => f.Equip<dc.pow.LeechBuff>(f.Take(f.Lay(Gear<InventItemKind.Active>("LeechBuff", 4, 0, "Longer")), 2))),
        ("diverse-deck", f =>
        {
            f.Equip<dc.pow.DiverseDeckWatcher>(f.Take(f.Lay(Gear<InventItemKind.Active>("DiverseDeckWatcher", 4, 0)), 2));
            // An ordinary power of a skill runs in the level only. The save keeps it, as before.
            Get<ArrayObj>(f.Game.curLevel, "powers").push(Record<dc.pow.IceArmor>(("owner", f.Hero), ("cd", Blank<Cooldown>())));
        }),
        ("everything-at-once", f => { foreach (var (name, take) in FloorSources) if (name is not ("dropped-and-taken-again" or "backpack" or "left-on-the-floor" or "everything-at-once")) take(f); }),
        ("left-on-the-floor", f => { var bow = f.Take(f.StartBow); f.Swap(bow); }),
    };

    // Chest(items, trapped) #2368 op 740..924: the chest gets every item of the record. onCooldownEnd #9521 and #9550 let them out.
    static void Open<T>(ItemFloor f, bool trapped, string taken) where T : dc.Entity
    {
        InventItem first = Gear<InventItemKind.Weapon>(taken, 5, 0, "Chest"), second = Gear<InventItemKind.Active>(taken + "Skill", 5, 1), inside = Gear<InventItemKind.Weapon>(taken + "Inside", 5, 0);
        f.Loot(Case<RoomLoot.Chest>(Row(first, second, inside), trapped));
        var chest = f.Stand(Blank<T>());
        Set(chest, Row(inside), "contents"); // two have come out so far
        var drop = f.Drop(first); f.Drop(second);
        f.Take(drop);
    }
    // Level.attachMob #2366 op 123..164: the enemy gets the very enum value of the room's record. dropMobLoots #2383 queues it
    // and updatedDelayedLoots #2385 op 32..97 builds the drop from its item.
    static void Kill(ItemFloor f, InventItem item, int slot)
    {
        var loot = Case<dc.LootType.InvItem>(item);
        Get<ArrayObj>(f.Room, "mobs").push(Record<dc.level.Mob>(("loots", Row(loot)), ("elite", slot < 0), ("boss", slot > 0)));
        var enemy = f.Stand(Blank<dc.en.mob.Zombie>()); Set(enemy, Row(loot), "loots");
        f.Gone(enemy);
        f.Take(f.Drop(Get<InventItem>(loot, "Param0")), slot);
    }

    static Action<PairSession, dc.User> floorSave;
    static PairSession FloorSeat(PlayerId own, PlayerId other, bool host, string revision, string folder)
    {
        PairMode.Leave(); PairMode.Request();
        var session = PairMode.Bind(folder, new(own, other), host);
        if (revision != null) { session.Reconcile(revision); if (session.Revision != revision) throw new Exception("lost revision"); session.BeginContinue(); }
        return session;
    }
    // What an older build has written into the world, put in as the native reader returns it.
    static Action<Game> oldWorld;
    static Game FloorLoad(PairSession session)
    {
        var user = PairNativeIO.TryLoad(() => PairNativeIO.ReadSave(x => { var read = ParseFile(x, true); oldWorld?.Invoke(read.mainGame); return read; },
            Blob(session.Content(PairStore.World))));
        var game = nativeGame = user.mainGame;
        PairNativeIO.RestoreReady(game, game.hero);
        return game;
    }

    // Ordinary run: each player has the same floor in his own game and takes his own copy. The save has one floor, the host's. These
    // rows hold what follows from that when the two did not take the same: see the limit in the design decisions.
    static readonly (string Name, Action<ItemFloor> Host, Action<ItemFloor> Guest, Func<string, string, bool> State)[] OneSided =
    {
        ("only-the-host-took", f => f.Take(f.StartBow), _ => { },
            (hands, floor) => !hands.Contains("StartBow") && !floor.Contains("StartBow")), // the guest's copy is gone
        ("only-the-guest-took", _ => { }, f => f.Take(f.StartBow),
            (hands, floor) => hands.Contains("StartBow") && floor.Contains("StartBow")), // he can take it once more
        ("each-took-another", f => f.Take(f.StartBow), f => f.Take(f.LeftOne),
            (hands, floor) => hands.Contains("Left") && floor.Contains("Left") && !floor.Contains("StartBow")),
        ("only-the-host-has-vampirism", f => f.Equip<dc.pow.LeechBuff>(f.Take(f.LeftOne)), _ => { }, (hands, _) => !hands.Contains("Left")),
        ("only-the-guest-has-vampirism", _ => { }, f => f.Equip<dc.pow.LeechBuff>(f.Take(f.LeftOne)), (hands, _) => hands.Contains("Left")),
    };

    static void FloorContinue(int mode, string source, Action<ItemFloor> take, Action<ItemFloor> guestTakes = null, Func<string, string, bool> state = null)
    {
        void Must(bool ok, string what) { if (!ok) throw new Exception(what); }
        string folder = Path.Combine(root, "floor-" + mode + "-" + source);
        var a = PlayerId.Lan(Guid.NewGuid()); var b = PlayerId.Lan(Guid.NewGuid()); var world = Guid.NewGuid().ToString("N");
        var session = FloorSeat(a, b, true, null, folder);
        session.AcceptPlay("-", world, false, mode == 1 ? 17 : 0);
        CoopDifficultyHooks.Session.EndRun("fixture"); CoopDifficultyHooks.Session.BeginRun(CoopDifficulty.Normal, mode, "new");

        ItemFloor host = new(2), guest = new(5);
        nativeGame = guest.Game; (guestTakes ?? take)(guest);
        foreach (var item in Entries(guest.Hero.inventory.items).Cast<InventItem>()) item.ammo += 4;
        nativeGame = host.Game; take(host);
        // In mode 1 only the save is Shared Loot's: the game's own pickup, which the gate leaves to every item that is not shared (GateExclusions
        // of SharedLootGateway). An item that is shared is granted: TxPickerFloorContinueHost and TxPickerChestContinueHost of
        // SharedLootTransactions end in ContinueGranted below.
        var run = mode == 1 ? SmokeRun(world) : null;
        string hands = Hands(host.Game), guestHands = Hands(guest.Game), floor = Floor(Actors(host.Game)), records = Floor(Records(host.Game));
        string ties = Ties(host.Game), powers = Powers(host.Game), guestPowers = Powers(guest.Game), buffs = Buffs(host.Game);
        Must(state?.Invoke(guestHands, floor) != false, "the row does not show its case");

        int bank = 640;
        void Save(PairSession pair, Game game, PlayerId peer, HeroRecord partner)
        {
            if (mode == 1) FreezeSmoke(run, partner.Encode(), bank);
            floorSave(pair, game.user);
            Must(pair.HasPending, "no save");
            pair.ConfirmPeer(peer, world, 4, 17, pair.PendingChallenge.Value, partner.Encode());
            pair.Flush();
        }
        // On the host's seat the item in the hand and the item in the record of the floor are one object where they were one before, as in
        // the game's own save. The guest has his own. No actor names an item that is held.
        void Compare(Game game, string expected, string passive, string seat)
        {
            Must(Hands(game) == expected, $"{seat} hands\n{Hands(game)}\nexpected\n{expected}");
            Must(Floor(Actors(game)) == floor, $"{seat} floor\n{Floor(Actors(game))}\nexpected\n{floor}");
            Must(Floor(Records(game)) == records, $"{seat} records\n{Floor(Records(game))}\nexpected\n{records}");
            var held = Entries(game.hero.inventory.items).Cast<InventItem>().ToArray();
            Must(held.Distinct<InventItem>(ReferenceEqualityComparer.Instance).Count() == held.Length, seat + " holds an item twice");
            foreach (var actor in Actors(game).SelectMany(Named)) Must(!held.Contains(actor.Item), $"{seat} {KindOf(actor.Item)} is held and lies on the floor");
            Must(Ties(game) == (seat.StartsWith("host") ? ties : ""), $"{seat} hand and record are one in [{Ties(game)}], before [{ties}]");
            Must(Powers(game) == passive, $"{seat} passive powers\n{Powers(game)}\nexpected\n{passive}");
            var own = Passive(game); var running = Running(game).OfType<dc.PassivePower>().ToArray();
            Must(own.All(p => ReferenceEquals(p.owner, game.hero) && held.Contains(p.item)), seat + " has a power without its skill");
            // Only the list of the level gives a power its frames, and Level.onReload #2352 op 65..81 makes its timers usable again.
            Must(running.Length == own.Length && own.All(p => running.Any(r => ReferenceEquals(r, p))),
                $"{seat} the floor runs [{string.Join(",", running.Select(p => KindOf(p.item)))}], the hero has [{string.Join(",", own.Select(p => KindOf(p.item)))}]");
            Must(Buffs(game) == buffs, $"{seat} running powers {Buffs(game)} expected {buffs}");
            foreach (var item in held)
                if (item.pairedItem is { } half) Must(held.Contains(half) && half.pairedItem == item, seat + " lost the other half");
        }

        var partner = NativeHero.Capture(b, guest.Game);
        Save(session, host.Game, b, partner);
        Must(Hands(host.Game) == hands && Floor(Actors(host.Game)) == floor && Powers(host.Game) == powers && Buffs(host.Game) == buffs, "the save changed the running world");
        string first = session.Revision;
        var stored = HeroRecord.Read(session.Store.Head.Files[a.HeroFile], a);
        if (ties != "")
            Must(stored.Format == 1 && stored.Fields.Body.Anchors.Any(x => x.Kind == "component" && x.Type == typeof(InventItem).FullName),
                "the body does not refer to the item of the floor in the way that Beta 1.2 reads");

        // Host continues, plays on, saves again and continues again.
        for (int round = 1; round <= 2; round++)
        {
            session = FloorSeat(a, b, true, session.Revision, folder);
            var game = FloorLoad(session);
            Compare(game, hands, powers, "host round " + round);
            Must(game.hero.cells == 22 && game.data.money == (mode == 1 ? bank : 200), "host money or cells");
            if (round == 2) break;
            session.SetWorld(world);
            Save(session, game, b, partner);
            Must(session.Store.Head.Manifest.Generation == 2, "the next save after Continue is not there");
        }
        string second = session.Revision;
        // The guest loads the host's floor with his own body. Afterwards he hosts the same save, and saves and continues it himself.
        foreach (bool host2 in new[] { false, true })
        {
            session = FloorSeat(b, a, host2, second, folder);
            var game = FloorLoad(session);
            Compare(game, guestHands, guestPowers, "guest" + (host2 ? " as host" : ""));
            Must(game.hero.cells == 55 && game.data.money == (mode == 1 ? bank : 500), "guest money or cells");
        }
        // The first host is the guest now, so his body brings his own items like every guest's.
        session = FloorSeat(a, b, false, second, folder);
        var visitor = NativeHero.Capture(a, FloorLoad(session));
        session = FloorSeat(b, a, true, second, folder);
        var hosted = FloorLoad(session);
        session.SetWorld(world);
        Save(session, hosted, a, visitor);
        Must(session.Store.Head.Manifest.Generation == 3, "the save of the guest as host is not there");
        string third = session.Revision;
        session = FloorSeat(b, a, true, third, folder);
        Compare(FloorLoad(session), guestHands, guestPowers, "guest as host, his own save");
        session = FloorSeat(a, b, false, third, folder);
        Compare(FloorLoad(session), hands, powers, "first host as guest");
        if (first == second) throw new Exception("one generation only");
    }

    // The world never names a private object. The save says which object it was and in which one, and the pair keeps its last save.
    static void FloorRefusals(SmokeLog log)
    {
        string folder = Path.Combine(root, "refusals");
        var a = PlayerId.Lan(Guid.NewGuid()); var b = PlayerId.Lan(Guid.NewGuid()); var world = Guid.NewGuid().ToString("N");
        var session = FloorSeat(a, b, true, null, folder); session.SetWorld(world);
        var host = new ItemFloor(2); nativeGame = host.Game;
        var other = new ItemFloor(5); var partnerHero = other.Hero;
        var partner = NativeHero.Capture(b, other.Game);
        var ghost = host.Stand(Blank<GhostKing>());
        var shown = Gear<InventItemKind.Weapon>("PartnerWeapon", 1, 0);
        ghost.inventory = Record<Inventory>(("items", Row(shown))); ghost.cd = Blank<Cooldown>();
        var zombie = Entries(host.Game.curLevel.entities).OfType<dc.en.mob.Zombie>().First();
        var wait = Blank<CdInst>();
        host.Hero.cd = Record<Cooldown>(("cdList", Row(wait)));
        var rune = Blank<dc.tool.mainSkills.Homunculus>();
        Set(host.Hero.mainSkillsManager, Row(rune), "skills");
        ModEntry.clients[0] = ghost;
        floorSave(session, host.Game.user); // the control: with these objects unnamed the world is saved
        session.ConfirmPeer(b, world, 4, 17, session.PendingChallenge.Value, partner.Encode()); session.Flush();
        string head = session.Revision;
        host.Take(host.StartBow);
        // Name an object from another one while a real save writes this world.
        void Inject(HaxeObject owner, HaxeObject named)
        {
            smokeWriter = (_, _) => NativeHeroBody.Known((s, _) => NativeHeroBody.Known((s2, _) => NativeHeroBody.Known(
                (s3, v) => NativeHeroBody.Reference((_, _) => throw new Exception("written"), s3, v), s2, named.ToVirtual<Serializable>()),
                s, owner.ToVirtual<Serializable>()), null, host.Game.ToVirtual<Serializable>());
            smokeSave(smokeWriter, host.Game.user, false);
        }
        var rows = new (string Name, HaxeObject Owner, HaxeObject Named, string Reason)[]
        {
            ("inventory", host.Room, host.Hero.inventory, "private hero component"),
            ("cooldowns", zombie, host.Hero.cd, "private hero component"),
            ("healing", zombie, (HaxeObject)host.Hero.mainSkillsManager.blackBoards.getDyn(0), "private hero component"),
            ("skills", zombie, host.Hero.mainSkillsManager, "private hero component"),
            ("skill", zombie, rune, "private hero component"),
            ("cooldowns-in-a-power", Blank<dc.pow.IceArmor>(), host.Hero.cd, "private hero component"),
            ("wait-in-a-foreign-cooldown", Blank<Cooldown>(), wait, "private hero component"),
            ("held-item-in-a-foreign-inventory", Blank<Inventory>(), (InventItem)host.Hero.inventory.items.getDyn(1), "private hero component"),
            ("partner", host.Room, ghost, "Partner replica"),
            ("partner-inventory", host.Room, ghost.inventory, "Partner replica"),
            ("partner-cooldowns", zombie, ghost.cd, "Partner replica"),
            ("partner-item-in-a-room", host.Room, shown, "Partner replica"),
            ("partner-item-in-a-drop", host.Drop(Gear<InventItemKind.Weapon>("Witness", 1, 0)), shown, "Partner replica"),
        };
        string floor = Floor(Actors(host.Game)), hands = Hands(host.Game);
        void Refused(string name, HaxeObject owner, HaxeObject named, string reason, Action save) => FloorRow("refused-" + name, () =>
        {
            int before = log.Lines.Count;
            LobbySession.ClearStorageNotice();
            save();
            var line = log.Lines.Skip(before).SingleOrDefault(x => x.Contains("[SaveGuard]") && x.Contains("refused: ")) ?? "";
            if (!line.Contains(reason)) throw new Exception("not refused: " + string.Join(" / ", log.Lines.Skip(before)));
            if (!line.Contains($"{named.GetType().FullName} uid=") || !line.Contains(" in " + owner.GetType().FullName)) throw new Exception("the log does not name the object: " + line);
            if (session.Revision != head || session.HasPending || Floor(Actors(host.Game)) != floor || Hands(host.Game) != hands)
                throw new Exception("a refused save changed the pair's save or the running world");
        });
        try
        {
            foreach (var (name, owner, named, reason) in rows) Refused(name, owner, named, reason, () => Inject(owner, named));
            // The body of the hero is written before the world, and it may not lead to the partner or to another floor either.
            void Body(string name, HaxeObject owner, string field, HaxeObject named, string reason) => Refused("body-" + name, owner, named, reason, () =>
            {
                var kept = Get<object>(owner, field);
                Set<object>(owner, named, field);
                int first = log.Lines.Count;
                try { smokeSave((_, _) => throw new Exception("written"), host.Game.user, false); }
                finally { Set(owner, kept, field); }
                if (!NativeHeroBody.TraceRefusals) return;
                var path = log.Lines.Skip(first).Single(x => x.Contains("[PAIR][RefTrace]")); // COOP_PROBE=1
                Console.WriteLine(path);
                if (!path.Contains("path=hero(") || !path.Contains("." + field + "(") || path.Contains("<unresolved>")) throw new Exception("no way to the object: " + path);
            });
            Body("partner", host.Hero.mainSkillsManager, "hero", ghost, "Foreign hero world");
            Body("team-of-another-floor", host.Hero, "_team", Blank<Team>(), "Unbound pair team");
            Refused("second-hero", host.Room, partnerHero, "Foreign native hero", () =>
            {
                smokeWriter = (_, _) => NativeHeroBody.Known((s, _) => NativeHeroBody.Known((s2, _) => NativeHeroBody.Known(
                    (_, _) => NativeProjection.WriteHero((_, _) => throw new Exception("written"), partnerHero, null), s2, partnerHero.ToVirtual<Serializable>()),
                    s, host.Room.ToVirtual<Serializable>()), null, host.Game.ToVirtual<Serializable>());
                smokeSave(smokeWriter, host.Game.user, false);
            });
            FloorRow("saved-again-after-a-refusal", () =>
            {
                floorSave(session, host.Game.user);
                session.ConfirmPeer(b, world, 4, 17, session.PendingChallenge.Value, partner.Encode()); session.Flush();
                if (session.Store.Head.Manifest.Generation != 2) throw new Exception("no save after a refusal");
            });
        }
        finally { ModEntry.clients[0] = null; }
    }

    // One save of a world with the partner's replica in it, and the world that the host finds after a Continue.
    static void FloorSaves(string name, Action<ItemFloor, GhostKing> prepare, Action<ItemFloor> running, Action<Game> loaded)
    {
        string folder = Path.Combine(root, name);
        var a = PlayerId.Lan(Guid.NewGuid()); var b = PlayerId.Lan(Guid.NewGuid()); var world = Guid.NewGuid().ToString("N");
        var session = FloorSeat(a, b, true, null, folder); session.SetWorld(world);
        var host = new ItemFloor(2); nativeGame = host.Game;
        var partner = NativeHero.Capture(b, new ItemFloor(5).Game);
        var ghost = host.Stand(Blank<GhostKing>());
        ghost.inventory = Record<Inventory>(("items", Row(Gear<InventItemKind.Weapon>("PartnerBow", 1, 17)))); ghost.cd = Blank<Cooldown>();
        ModEntry.clients[0] = ghost;
        try
        {
            prepare(host, ghost);
            floorSave(session, host.Game.user);
            running(host);
            session.ConfirmPeer(b, world, 4, 17, session.PendingChallenge.Value, partner.Encode()); session.Flush();
            session = FloorSeat(a, b, true, session.Revision, folder);
            loaded(FloorLoad(session));
        }
        finally { ModEntry.clients[0] = null; }
    }

    // The body that lies for a downed player: DownedBodies puts one on both floors of a game, as HeroDeadCorpse.init leaves it.
    static dc.en.HeroDeadCorpse[] DownedBodies(Game game)
    {
        dc.en.HeroDeadCorpse Lay(Level level)
        {
            var body = Blank<dc.en.HeroDeadCorpse>();
            Set(body, game.hero, "from"); body._level = level; body.__uid = body.lastUniqId = 7000 + body.HashlinkPointer.ToInt32();
            level.savedEntities.push(body);
            return body;
        }
        var bodies = Rooms(game).Select(Lay).ToArray();
        Get<ArrayObj>(game.curLevel.teamHero, "members").push(bodies[0]);
        return bodies;
    }
    static int BodiesIn(Game game) => Actors(game).OfType<dc.en.HeroDeadCorpse>().Count() +
        Entries(Get<ArrayObj>(game.curLevel.teamHero, "members")).OfType<dc.en.HeroDeadCorpse>().Count();

    static bool StartGame(Hook_Game.orig_init __0, Game __1) { __0(__1); return false; }

    static void FloorVisitors()
    {
        void Must(bool ok, string what) { if (!ok) throw new Exception(what); }
        // A player lies there while the pair is saved, or his body stayed on the floor after he was raised.
        FloorRow("downed-body-stays-out", () =>
        {
            int living = 0;
            try
            {
                FloorSaves("downed-body-stays-out", (f, _) =>
                {
                    DownedBodies(f.Game); living = Actors(f.Game).Count() - BodiesIn(f.Game);
                    Set(Entries(f.Game.curLevel.entities).OfType<dc.en.mob.Zombie>().First(), Actors(f.Game).OfType<dc.en.HeroDeadCorpse>().First(), "aTarget");
                },
                f => Must(BodiesIn(f.Game) == 3, "the save changed the running world"),
                game =>
                {
                    Must(BodiesIn(game) == 0, "bodies after Continue: " + BodiesIn(game));
                    Must(Get<object>(Actors(game).OfType<dc.en.mob.Zombie>().First(), "aTarget") is Hero, "an enemy still names the body");
                    Must(Actors(game).Any(), "the floor is empty");
                });
            }
            finally { FloorClean(); }
        });
        // A save of Beta 1.2 holds them. The native reader hands over the world with the bodies in it.
        FloorRow("downed-body-of-an-older-save", () =>
        {
            int before = 0, bodies = 0;
            try
            {
                oldWorld = game => { before = Actors(game).Count(); DownedBodies(game); bodies = BodiesIn(game); };
                FloorSaves("downed-body-of-an-older-save", (_, _) => { }, _ => { }, game =>
                {
                    Must(bodies == 3, "the row does not show its case");
                    Must(BodiesIn(game) == 0, "bodies after Continue: " + BodiesIn(game));
                    Must(Actors(game).Count() == before, "Continue lost something else");
                });
            }
            finally { oldWorld = null; FloorClean(); }
        });
        // Manual slots: the game's own reader, without ReadSave. The bodies must be gone when Game.init runs.
        FloorRow("downed-body-in-an-ordinary-slot", () =>
        {
            var game = new ItemFloor(2).Game; int before = Actors(game).Count(), left = -1;
            DownedBodies(game); int bodies = BodiesIn(game);
            Stub(typeof(TwinCells.UI.WorldScenes), "Init", nameof(StartGame));
            Blank<ModEntry>().Hook_gameinit(_ => left = BodiesIn(game), game);
            Must(bodies == 3, "the row does not show its case");
            Must(left == 0, "bodies when the game starts: " + left);
            Must(Actors(game).Count() == before, "the slot lost something else");
        });
        void Continued(string name, Action<ItemFloor, GhostKing> prepare, Action<ItemFloor> running, Action<Game> loaded) =>
            FloorRow(name, () => { try { FloorSaves(name, prepare, running, loaded); } finally { FloorClean(); } });
        // The replica shoots with the game's own bow. Bullet.shootFromWeapon #1741 op 285 names its item, and an arrow that hits an enemy or a wall
        // stays there as an Ammo with that item (#1770). The Tombstone puts up its stone, the Gold Digger its shock wave.
        Continued("partner-arrows-stay-out", (f, ghost) =>
        {
            var bow = (InventItem)ghost.inventory.items.getDyn(0);
            var zombie = Entries(f.Game.curLevel.entities).OfType<dc.en.mob.Zombie>().First();
            var arrow = f.Stand(Blank<dc.en.loot.Ammo>()); Set(arrow, bow, "item"); Set(arrow, zombie, "snappedEnt");
            Set(f.Stand(Blank<dc.en.bu.SharkAmmo>()), bow, "item");
            var stone = f.Stand(Blank<dc.en.TombstoneEntity>()); Set(stone, bow, "weaponItem");
            Get<ArrayObj>(f.Game.curLevel.teamHero, "members").push(stone);
            // A mirrored weapon gives its power to the host's hero, with the item of the replica. The other one is of the replica itself.
            foreach (var owner in new object[] { ghost, f.Hero })
                Get<ArrayObj>(f.Game.curLevel, "powers").push(Record<dc.pow.SeismicStomp>(("owner", owner), ("item", bow), ("cd", Blank<Cooldown>())));
            Set(f.Stand(Blank<dc.en.loot.Ammo>()), f.Take(f.StartBow), "item"); // the host's own arrow
        },
        f => Must(Entries(f.Game.curLevel.entities).Count(e => e is dc.en.loot.Ammo or dc.en.TombstoneEntity) == 4 && Running(f.Game).Length == 2 &&
            Entries(Get<ArrayObj>(f.Game.curLevel.teamHero, "members")).OfType<dc.en.TombstoneEntity>().Any(), "the save changed the running world"),
        game =>
        {
            var arrows = Actors(game).OfType<dc.en.loot.Ammo>().ToArray();
            Must(arrows.Length == 1 && Get<InventItem>(arrows[0], "item") is { } bow && KindOf(bow) == "StartBow" &&
                Entries(game.hero.inventory.items).Any(i => ReferenceEquals(i, bow)), "arrows after Continue: " + string.Join(",", arrows.Select(x => KindOf(Get<InventItem>(x, "item")))));
            Must(!Actors(game).Any(e => e is dc.en.TombstoneEntity) && Running(game).Length == 0 &&
                Entries(Get<ArrayObj>(game.curLevel.teamHero, "members")).All(e => e is Hero), "the partner's stone or power is in the save");
        });
        // tool.mainSkills.Homunculus.onEnd #9678 op 62..77: the thrown head stands in the level and names the skill of the rune.
        Continued("thrown-head", (f, _) =>
        {
            var skill = Record<dc.tool.mainSkills.Homunculus>(("hero", f.Hero), ("cd", Record<Cooldown>(("cdList", Row(Record<CdInst>(("k", 1), ("frames", 12.5)))))));
            Set(f.Hero.mainSkillsManager, Row(skill), "skills");
            Set(f.Stand(Blank<Homunculus>()), skill, "sourceSkill");
        },
        f => Must(Get<object>(Entries(f.Game.curLevel.entities).OfType<Homunculus>().Single(), "sourceSkill") == Get<ArrayObj>(f.Hero.mainSkillsManager, "skills").getDyn(0),
            "the save changed the running world"),
        game =>
        {
            // Homunculus.comeBack #9645 op 15 and onDie #9643 op 76 take a head without a skill, as the scenes of the game make one.
            Must(Get<object>(Actors(game).OfType<Homunculus>().Single(), "sourceSkill") == null, "the head names a second skill");
            var skill = Entries(Get<ArrayObj>(game.hero.mainSkillsManager, "skills")).OfType<dc.tool.mainSkills.Homunculus>().Single();
            Must(ReferenceEquals(Get<object>(skill, "hero"), game.hero) &&
                Get<double>(Get<ArrayObj>(Get<Cooldown>(skill, "cd"), "cdList").getDyn(0), "frames") == 12.5, "the hero lost the rune or its wait");
        });
    }

    // Every class of the pinned game that writes an item, from its bytecode. All but the inventory are parts of the world.
    static void FloorOwners()
    {
        var writers = PairPinnedGraph.ItemWriters();
        var proxies = writers.Select(n => typeof(Hero).Assembly.GetType("dc." + n, true)).ToArray();
        var plain = writers.Where((n, i) => !typeof(dc.Entity).IsAssignableFrom(proxies[i]) && !typeof(dc.Power).IsAssignableFrom(proxies[i])).ToArray();
        Console.WriteLine($"FLOOR item writers={writers.Length} actors and powers={writers.Length - plain.Length} others={string.Join(",", plain)}");
        var known = new[] { "level.LoreManager", "level.MerchantData", "level.Mob", "level.Room", "pr.Game", "pr.Level", "tool.InventItem", "tool.Inventory" };
        if (!plain.SequenceEqual(known)) throw new Exception("another class of the game names items: " + string.Join(",", plain.Except(known)));
        var item = Gear<InventItemKind.Weapon>("Held", 1, 0); var game = Player(3);
        var refused = new List<string>();
        for (int i = 0; i < writers.Length; i++)
        {
            var owner = (HaxeObject)RuntimeHelpers.GetUninitializedObject(proxies[i]);
            NativeProjection.Writing = true; NativeProjection.Source = game;
            NativeHeroBody.SharedGuard = new() { item.HashlinkPointer }; NativeHeroBody.ContextRefs = new();
            try
            {
                bool written = false;
                NativeHeroBody.Known((s, _) => NativeHeroBody.Known((s2, _) => NativeHeroBody.Known(
                    (s3, v) => NativeHeroBody.Reference((_, _) => written = true, s3, v), s2, item.ToVirtual<Serializable>()),
                    s, owner.ToVirtual<Serializable>()), null, game.ToVirtual<Serializable>());
                if (!written || !NativeHeroBody.ContextRefs.ContainsKey(item.HashlinkPointer)) throw new Exception("not written under " + writers[i]);
            }
            catch (InvalidDataException) { refused.Add(writers[i]); }
            finally
            {
                NativeProjection.Writing = false; NativeProjection.Source = null;
                NativeHeroBody.SharedGuard = null; NativeHeroBody.ContextRefs = null;
            }
        }
        if (!refused.SequenceEqual(new[] { "tool.Inventory" })) throw new Exception("refused under " + string.Join(",", refused));
    }

    static readonly List<string> floorFailed = new();
    static void FloorRow(string name, Action body)
    {
        try { body(); Console.WriteLine("FLOOR PASS " + name); }
        catch (Exception e) { floorFailed.Add(name); Console.WriteLine("FLOOR FAIL " + name + " " + e.GetBaseException().Message); }
    }

    static void FloorClean()
    {
        smokeProof = null; smokeLoot.GetField("current", All).SetValue(null, null);
        CoopDifficultyHooks.Session.EndRun("fixture"); PairMode.Leave(); LobbySession.NetRef = null;
    }
    static SmokeLog FloorSetup(string directory)
    {
        root = directory;
        Directory.CreateDirectory(root);
        Install();
        Properties(typeof(dc.Main), "user waitToSave");
        Stub(typeof(dc.User), "prepareSave", nameof(SmokePrepare));
        Stub(smokeLoot, "IsFrozen", nameof(SmokeFrozen));
        Stub(typeof(Hero), "hudSetMoney", nameof(Skip));
        Stub(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(SmokeLanguage));
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(SmokeNotice));
        Stub(typeof(LobbySession), "PublishLobbyDifficulty", nameof(Skip));
        var log = new SmokeLog();
        var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(log).CreateLogger();
        LobbySession._log = logger;
        var entry = Blank<ModEntry>();
        typeof(ModCore.Module).GetField("<Logger>k__BackingField", All).SetValue(entry, logger);
        smokeSave = typeof(ModEntry).GetMethod("Hook__Save_save", All).CreateDelegate<dc.tool.Hook__Save.hook_save>(entry);
        var put = typeof(PairNativeIO).GetMethod("Put", All).CreateDelegate<Hook__File.hook_saveBytes>();
        // Below ModEntry.Hook__Save_save, which turns a refusal into a log line: here a row gets the exception itself.
        floorSave = (session, user) => PairNativeIO.Save((u, d) => put((_, _) => throw new Exception("manual write"),
            Text(session.Prefix + PairStore.World), Blob(NativeFile(u, d))), user, false);
        return log;
    }

    // The end of a Shared Loot row whose host has claimed, been granted and taken a shared item through the real channel: hand is what he then
    // holds, record the item that his room still names. The saves and loads of FloorContinue follow. The guest took nothing.
    public static void ContinueGranted(string directory, string name, InventItem hand, InventItem record, bool chest)
    {
        foreach (var item in new[] { hand, record })
        {
            Set<InventItemKind>(item, Case<InventItemKind.Weapon>(Get<dc.String>(item, "kindText")), "kind");
            item.posID = -1;
        }
        PairMode.Leave();
        FloorSetup(directory);
        try
        {
            FloorContinue(1, name, f =>
            {
                f.Loot(chest ? Case<RoomLoot.Chest>(Row(record), false) : Case<RoomLoot.FreeItem>(8, 5, record, false));
                f.Hold(hand);
            }, _ => { });
        }
        finally { FloorClean(); LobbySession._log = null; }
        Console.WriteLine($"GRANTED {name} kept across three saves and Continue on both seats, hand and record are {(ReferenceEquals(hand, record) ? "one item" : "two items")}");
    }

    // keep: leave the saves of every ordinary row there. load: read such saves with this build, for the check between two versions.
    public static void RunFloorItems(string directory, string keep, string load)
    {
        var log = FloorSetup(string.IsNullOrEmpty(keep) ? Path.Combine(directory, "floor-items") : keep);
        try
        {
            if (!string.IsNullOrEmpty(load)) { FloorLoadKept(load, FloorClean); return; }
            FloorRow("owners-in-the-bytecode", FloorOwners);
            void Both(int mode, string name, Action<ItemFloor> host, Action<ItemFloor> guest = null, Func<string, string, bool> state = null) =>
                FloorRow((mode == 0 ? "ordinary-" : "shared-save-") + name, () => { try { FloorContinue(mode, name, host, guest, state); } finally { FloorClean(); } });
            foreach (int mode in new[] { 0, 1 })
            {
                foreach (var (name, take) in FloorSources) Both(mode, name, take);
                foreach (var (name, host, guest, state) in OneSided) Both(mode, name, host, guest, state);
            }
            FloorVisitors();
            try { FloorRefusals(log); } finally { FloorClean(); }
        }
        finally
        {
            foreach (var p in Buffers) System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
            Buffers.Clear();
            LobbySession._log = null;
        }
        Console.WriteLine("PAIR-FLOOR-ITEMS failures=" + floorFailed.Count);
        if (floorFailed.Count != 0) throw new Exception("floor items failed: " + string.Join(", ", floorFailed));
    }

    // Saves of another build, both seats. A build that refuses to write some of them can still have to read all of them.
    static void FloorLoadKept(string load, Action clean)
    {
        int seats = 0;
        // An older build leaves an empty folder where it has refused the save.
        foreach (var folder in Directory.GetDirectories(load, "floor-0-*").Where(d => Directory.GetFiles(d, "manifest.json", SearchOption.AllDirectories).Length != 0).Order(StringComparer.Ordinal))
            FloorRow("read-" + Path.GetFileName(folder), () =>
            {
                var own = Path.Combine(root, "read-" + Path.GetFileName(folder));
                foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(own, Path.GetRelativePath(folder, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)); File.Copy(file, target);
                }
                var manifest = Directory.GetFiles(own, "manifest.json", SearchOption.AllDirectories).Select(p => (Path: p, Manifest: JsonSerializer.Deserialize<PairManifest>(File.ReadAllBytes(p))))
                    .OrderBy(m => m.Manifest.Generation).Last();
                var ids = manifest.Manifest.Files.Where(f => f.Name.StartsWith("hero-lan-")).Select(f => PlayerId.Lan(Guid.ParseExact(f.Name.Substring(9, 32), "N"))).ToArray();
                string revision = Path.GetFileName(Path.GetDirectoryName(manifest.Path));
                foreach (int i in new[] { 0, 1 })
                    try
                    {
                        var session = FloorSeat(ids[i], ids[1 - i], true, revision, own);
                        var game = FloorLoad(session);
                        Console.WriteLine($"  {Path.GetFileName(folder)} seat={i} cells={game.hero.cells} hands={Hands(game).Replace("\n", " ; ")}");
                        seats++;
                    }
                    finally { clean(); }
            });
        Console.WriteLine($"PAIR-FLOOR-ITEMS read seats={seats} failures={floorFailed.Count}");
        if (floorFailed.Count != 0 || seats == 0) throw new Exception("kept saves failed: " + string.Join(", ", floorFailed));
    }
}
