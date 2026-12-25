using dc.en;
using dc.en.inter;
using dc.en.loot;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace TwinCells.Modes.SharedLoot;

// The two players can stand in different rooms of one floor: behind a Z-door, in the Challenge rift, on the main map.
// The loot world follows the host's room. A player alone in a room takes what lies there as if the partner stood next to him:
// gold goes into the bank, cells go to both, gear belongs to whoever picks it up, and a chest pays once.
// The host does that through his ledger without waiting for the guest. The guest has no ledger to ask. He plays the room
// natively and reports on the same ordered link:
//   LOOT_ROOM|attempt|level|room|ask      where the sender stands now. With ask=1 the receiver answers with his own room
//   LOOT_GONE|id                          this shared item is taken, remove your copy of it
//   LOOT_SPENT|attempt|level|room|chest   this chest is open, your copy of it pays nothing
//   LOOT_SHARE|attempt|cells|bonus cells  growing totals of the cells the sender picked up for both
// The host sends them too, for a guest who left his copies behind. LOOT_BACK|attempt|offer answers a replaced weapon that
// reached the host after he had left the room: the guest keeps it and offers it again when they meet.
// Gold needs no report of its own: it already travels in the money journal. While the loot world of the guest is closed, the
// journal and the bank travel as LOOT_PURSE and LOOT_BANK (LootChannel.Rooms.cs).
// LOOT_SPENT also names a nugget, a gold pile, a wall or anything else that has paid money (LootFixture), in one room as well.
//   LOOT_BREAK|attempt|level|room|fixture   guest to host in one room: I broke it, now your copy pays for both. The guest repeats it
//                                         when the host comes into the room, until LOOT_SPENT names the fixture
// The ZROOM marker of the presence code names the same rooms, but each PC forgets it when it builds the partner's body on a
// new floor, and the partner does not repeat it. Loot needs an answer at the moment a player changes rooms.
internal sealed partial class SharedLootRun
{
    // A room marker needs one trip. If both enter the same room at once, the guest must have seen the host by then.
    private const int RoomGraceMs = 1000, RoomRetryMs = 250;
    private (string Level,int Token,long Attempt)? partnerRoom;
    private bool partnerAway, seenAway, roomKnown;
    private string? seenLevel;
    private int seenToken;
    private IntPtr seenRoom, toldRoom, exitRoom;
    private long toldAttempt, roomSince, roomRetry, tellRetry;
    private Func<int,bool,string?>? giveShare;
    private (long Attempt,string Line)? heldPurse;

    private void TellRoom()
    {
        if (candidate == null || connection == null || channel.Faulted || net.RestartPending ||
            Game.Class.ME?.curLevel is not { destroyed:false } here) return;
        long attempt = net.LootRestartGeneration;
        if (here.HashlinkPointer == toldRoom && attempt == toldAttempt || candidate.Now < tellRetry) return;
        // A map that is still being built has no room identity yet.
        if (!SendRoom(here,true)) { tellRetry = candidate.Now + RoomRetryMs; return; }
        toldRoom = here.HashlinkPointer;
        toldAttempt = attempt;
    }

    private static bool TryNameRoom(Level room,out string id,out int token)
    {
        token = -1;
        id = BranchMapIdentity.IdOf(room.map) ?? "";
        return id.Length != 0 && InteractionRoom.TryDescribe(room,id,false,out token,out _);
    }
    private bool SendRoom(Level room,bool ask)
    {
        if (!TryNameRoom(room,out var id,out int token)) return false;
        SendRoomLine(FormattableString.Invariant($"LOOT_ROOM|{RoomAttempt}|{InteractionRoom.Clean(id)}|{token}|{(ask ? 1 : 0)}"));
        return true;
    }

    // True only for a partner whose last room is another one of this floor. Another floor, no answer yet or a room that this
    // floor does not have proves nothing and keeps the usual rules.
    private bool ReadPartnerAway()
    {
        if (candidate == null || connection == null || ending != null || channel.Faulted || net.RestartPending) return false;
        var here = Game.Class.ME?.curLevel;
        if (partnerRoom is not { } partner || partner.Attempt != net.LootRestartGeneration || here == null || here.destroyed)
        { roomKnown = false; return seenAway = false; }
        var (id,token,_) = partner;
        long now = candidate.Now;
        bool sameQuestion = token == seenToken && here.HashlinkPointer == seenRoom && id == seenLevel;
        if (sameQuestion && (roomKnown || now < roomRetry)) return seenAway;
        bool same = net.MatchesInteraction(here,id,token);
        bool away = !same && FindRoom(here,id,token) != null;
        if (!sameQuestion || away != seenAway) roomSince = now;
        seenLevel = id; seenToken = token; seenRoom = here.HashlinkPointer;
        roomKnown = same || away;
        roomRetry = now + RoomRetryMs;
        return seenAway = away;
    }

    private Level? Room(Level here,string id,int token) => net.MatchesInteraction(here,id,token) ? here : FindRoom(here,id,token);

    private Level? FindRoom(Level here,string id,int token)
    {
        if (here.game?.subLevels is not { } rooms) return null;
        for (int i = 0; i < rooms.length; i++)
            if (rooms.getDyn(i) is Level room && net.MatchesInteraction(room,id,token)) return room;
        return null;
    }

    private void SyncRooms()
    {
        var here = Game.Class.ME?.curLevel is { destroyed:false } room ? room : null;
        if (here != null && native.OnFloor(here)) channel.ShowPurseAgain();
        TellRoom();
        partnerAway = ReadPartnerAway();
        if (!net.IsHost)
        {
            // An accepted exit closes the room it leaves, not the next one. The host can be behind another door there already.
            if (here != null && here.HashlinkPointer != exitRoom) exitRoom = IntPtr.Zero;
            native.HostElsewhere = partnerAway && !(exitCommitted && exitRoom != IntPtr.Zero);
            native.PartnerAway = native.HostElsewhere && !native.Enabled;
            native.FreeReplicas = native.PartnerAway && candidate!.Now - roomSince >= RoomGraceMs;
            if (native.PartnerAway && !channel.Runs(net.LootRestartGeneration)) channel.PrepareAttempt(net.LootRestartGeneration);
            // His hero can be a few frames late on a new floor. The host sends his bank only when it changes.
            if (heldPurse is { } purse && (partnerRoom == null || purse.Attempt < net.LootRestartGeneration ||
                channel.Runs(purse.Attempt) && channel.ReceivePurse(purse.Line.AsSpan("LOOT_BANK|".Length)))) heldPurse = null;
            if (native.PartnerAway) channel.ReportPurse();
            return;
        }
        if (partnerAway) channel.PartnerLeft();
        // The guest has asked for this room's snapshot, so his receipts count again.
        else if (channel.Alone && channel.Answered) channel.PartnerIsBack();
        native.PartnerAway = channel.Alone;
        if (channel.Alone) native.ReportRolls();
    }

    // Called before the native pickup of the local guest. His own later loss of the actor is not a pickup.
    private void TakeAlone(dc.Entity actor,Hero hero,GateAction action)
    {
        bool own = native.IsOwn(actor);
        if (action == GateAction.None || !own && !native.PartnerAway || Pairs.PairNativeDrops.OwnsActor(actor)) return;
        if (actor is ItemDrop drop)
        {
            if (own || NativeLoot.NoItemEffect(drop,hero,action)) return;
            bool gem = LootEquipment.IsTreasure(drop.item);
            if (native.TakeAlone(drop) is not { } id) { if (gem) native.TookTreasure(drop); return; }
            SendRoomLine("LOOT_GONE|" + id);
            if (gem) return;
            // An open choice menu can still decline it. Then it returns to the host as shared loot.
            native.KeepOwn(drop);
            return;
        }
        if (!own && native.IsPersonal((actor.HashlinkPointer,actor.__uid))) return;
        if (native.TakeAlone(actor) is { } taken) SendRoomLine("LOOT_GONE|" + taken);
        if (actor is GenericCell cell) channel.EarnShare(cell.value,cell.disableStats);
    }

    // Equipment that only this guest has: chest loot, replaced and declined items from the time alone. Both stand in its room now.
    private void OfferLeftovers()
    {
        native.Offering = false;
        if (net.IsHost || partnerAway || !native.Enabled || !channel.Settled) return;
        for (int i = native.Leftovers.Count - 1, sent = 0; i >= 0; i--)
        {
            var (drop,uid) = native.Leftovers[i];
            if (!drop.destroyed && drop.__uid == uid)
            {
                if (!SameLevel(drop._level,level)) continue;
                // A checkpoint waits for the rest. The host's world does not know these items yet.
                if (sent == LootWire.SendsPerFrame || OpenMenu(drop,uid) != null) { native.Offering = true; continue; }
                if (native.IsOwn(drop) && !native.StockAtActivation(drop))
                {
                    // An offer cannot carry the native "new" mark of the first chest item. Both copies must be equal.
                    drop.isNew = false;
                    candidate!.Offer(null,0,native.ChildImage(drop),drop);
                    sent++;
                }
            }
            native.Leftovers.RemoveAt(i);
        }
    }

    private string? GiveShare(int cells,bool disableStats)
    {
        var game = Game.Class.ME;
        if (game?.hero is not { destroyed:false } hero || hero._level is not { } room || !SameLevel(room,game.curLevel)) return null;
        return AddCells(hero,cells,disableStats);
    }

    private void SendRoomLine(string line)
    {
        // The guest's closed channel has nothing queued. Send at once: a closing world clears the packet.
        Send(line + "\n");
        FlushPacket();
    }

    private void ReportTaken(string id)
    {
        if (!exitCommitted && !net.RestartPending) SendRoomLine("LOOT_GONE|" + id);
    }

    private string RoomAttempt => FormattableString.Invariant($"{coop}.{net.LootRestartGeneration}");

    private void ReportChest(Level room,string chest)
    {
        if (!TryNameRoom(room,out var id,out int token)) return;
        SendRoomLine(FormattableString.Invariant($"LOOT_SPENT|{RoomAttempt}|{InteractionRoom.Clean(id)}|{token}|{chest}"));
    }

    private void ReportFixture(Level room,string fixture,bool paid)
    {
        if (channel.Faulted || net.RestartPending || !TryNameRoom(room,out var id,out int token)) return;
        SendRoomLine(FormattableString.Invariant($"{(paid ? "LOOT_SPENT" : "LOOT_BREAK")}|{RoomAttempt}|{InteractionRoom.Clean(id)}|{token}|{fixture}"));
    }

    // The partner has killed this enemy alone in a room, and what it dropped for him was the shared loot. Only what Shared Loot
    // leaves to each player stays in this copy: keys, blueprints, runes.
    internal static void KeepPersonalDrops(Mob mob)
    {
        if (Gate == null || mob.loots is not { } drops) return;
        var personal = new List<object>();
        for (int i = 0; i < drops.length; i++)
            if ((object?)drops.getDyn(i) is { } drop && drop is not (dc.LootType.MoneyGold or dc.LootType.MoneyGem or
                dc.LootType.MoneyGoldCombo or dc.LootType.MoneyGemCombo or dc.LootType.GenericCell or dc.LootType.GenericCellBonus) &&
                !(drop is dc.LootType.InvItem item && (LootEquipment.Eligible(item.Param0) || LootEquipment.IsTreasure(item.Param0)))) personal.Add(drop);
        if (personal.Count == drops.length) return;
        while (drops.length > 0) drops.pop();
        foreach (var drop in personal) drops.push(drop);
    }

    private static void NotifyEmptyChest() =>
        MultiplayerUI.PushSystemMessage(SharedLootLobby.EmptyChestNotice(TwinCells.UI.GameLanguage.IsRussian()));

    private bool ReceiveRoomLine(int seat,string line)
    {
        int cut = line.IndexOf('|') + 1;
        var tag = line.AsSpan(0,cut);
        if (tag is not ("LOOT_ROOM|" or "LOOT_GONE|" or "LOOT_SPENT|" or "LOOT_BREAK|" or "LOOT_SHARE|" or "LOOT_BACK|" or "LOOT_BANK|" or "LOOT_PURSE|"))
            return false;
        if (channel.Faulted || (net.IsHost ? seat is < 2 or > 4 : seat != 1)) return true;
        if (tag is "LOOT_SHARE|") channel.ReceiveShare(line.AsSpan(cut));
        else if (tag is "LOOT_PURSE|") { if (net.IsHost) channel.ReceivePurse(line.AsSpan(cut)); }
        else if (tag is "LOOT_BANK|")
        {
            // Keep the line of an attempt that this PC still has to begin.
            if (!net.IsHost && !channel.ReceivePurse(line.AsSpan(cut)) && line.Split('|')[1].Split('.') is [var pair,var text] && pair == coop &&
                LootWire.Unsigned(text,out long attempt) && attempt >= net.LootRestartGeneration) heldPurse = (attempt,line);
        }
        else if (tag is "LOOT_GONE|")
        {
            if (net.IsHost) native.PartnerTook(line[cut..]);
            else native.HostTook(line[cut..]);
        }
        else if (line.Split('|') is var fields && fields.Length >= 3 && fields[1] == RoomAttempt)
        {
            if (tag is "LOOT_BACK|") { if (!net.IsHost && fields.Length == 3) candidate?.TakeBack(fields[2]); }
            else if (fields.Length == 5 && fields[2].Length is > 0 and <= 128 && int.TryParse(fields[3],
                System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int token))
            {
                var here = Game.Class.ME?.curLevel is { destroyed:false } level ? level : null;
                if (tag is "LOOT_ROOM|")
                {
                    if (fields[4] is not ("0" or "1")) return true;
                    partnerRoom = (fields[2],token,net.LootRestartGeneration);
                    if (fields[4] != "1" || here == null) return true;
                    SendRoom(here,false);
                    if (Room(here,fields[2],token) is { } his) native.TellSpent(his);
                }
                else if (here == null) return true;
                else if (NativeLoot.IsChest(fields[4]))
                {
                    if (tag is "LOOT_SPENT|" && Room(here,fields[2],token) is { } room) native.PartnerOpened(room,fields[4]);
                }
                else if (LootFixture.TryRead(fields[4],out var fixture) && Room(here,fields[2],token) is { } place)
                {
                    if (tag is "LOOT_SPENT|") native.PartnerSpent(place,fixture);
                    else native.PartnerBroke(place,fixture);
                }
            }
        }
        return true;
    }
}