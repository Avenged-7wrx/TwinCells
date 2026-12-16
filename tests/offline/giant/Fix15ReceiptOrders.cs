using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.en.inter;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Interaction;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public static partial class BossReplicaOwnerChecks
{
    public static void ReceiptToggleOrders()
    {
        NativeRewardEndpoints();
        int id = 9800;
        foreach (var (type, marker) in Earned)
        {
            SetMenu(true);
            id++;
            var packet = marker == 'V' ? HostWeaponPacket(id) : HostStory(type, id, marker);
            SetMenu(false);
            string off = Snapshot();

            foreach (bool guestOn in new[] { false, true })
            foreach (bool cinematic in new[] { false, true })
            foreach (string order in new[] { "notice/menu", "menu/notice", "frame/notice", "different-branch" })
            {
                Call("ResetForFullGameDispose", "independent transition history");
                SetMenu(true);
                BeginMode("existing client");
                PhysicalHandshake();
                SetMenu(guestOn);
                MakeReceiptRoom(type);
                NewReceiptEndpoints();
                string run = Guid.NewGuid().ToString("N");
                PhysicalReceive(packet.Live, run);
                string wire = EncodeHostDeath(packet.Row.NetId, packet.Row.Type, marker);
                IngestDeath(wire);
                Require(PendingDeaths() == 1, "death did not cross the live validator");
                if (order == "frame/notice") RunFrames(1);
                if (cinematic) ReviewGame.curCine = Blank<dc.cine.Credits>();

                var context = Lookup("ClientConnections")!;
                string nonce = (string)Field(context.GetType(), "Nonce").GetValue(context)!;
                void Notice(int offset, int generation)
                {
                    var authority = new JObject {
                        ["RunNonce"] = run, ["SessionId"] = (Guid)RunField("SessionId"),
                        ["RunId"] = (long)RunField("RunId"), ["Sequence"] = (int)RunField("Sequence"),
                        ["Epoch"] = physicalEpoch + offset, ["Generation"] = generation,
                        ["Floor"] = 800, ["Level"] = "offline-story", ["Seed"] = 0d
                    };
                    object?[] args = { net, "CSFEPOCH|" + nonce + "|" + authority.ToString(Formatting.None), false, null };
                    Fix("ReadWireNotice", args);
                }

                if (order == "menu/notice") SetMenu(!guestOn);
                bool changedBranch = order == "different-branch";
                Notice(1, changedBranch ? Generation + 1 : Generation);
                if (order is "notice/menu" or "frame/notice") SetMenu(!guestOn);
                if (!changedBranch)
                {
                    SetMenu(guestOn);
                    Notice(2, Generation);
                }
                ReviewGame.curCine = null;
                RunFrames(180);
                int beforeSnapshot = Effects(marker);
                IngestDeath(wire);
                RunFrames(1);
                int afterStale = Effects(marker);
                if (!changedBranch)
                {
                    // This is the next real captured host-off snapshot. Its epoch
                    // follows both notices rather than reopening the retired ticket.
                    physicalEpoch++;
                    PhysicalReceive(off, run);
                }
                Console.WriteLine($"RECEIPT-TRANSITION marker={marker} guestOn={guestOn} cinematic={cinematic} order={order} beforeSnapshot={beforeSnapshot} afterStale={afterStale} final={Effects(marker)}");
            }
        }
    }

    public static void DelayedKeeperDoorOrder()
    {
        InstallKeeper();
        CheckDoorNativeSlices();
        var interaction = Sync.Assembly.GetType("DeadCellsMultiplayerMod.Interaction.InteractionSync", true)!;
        var receiver = RuntimeHelpers.GetUninitializedObject(interaction);
        Field(interaction, "_openedDoors").SetValue(receiver, new HashSet<Door>());
        Patch(interaction, "FindDoorByPos", nameof(LocatePhysicalDoor));
        Patch(typeof(Door), "open", nameof(OfflineDoorOpen));
        Field(Mod, "me").SetValue(null, Hero);
        var packet = HostStory(typeof(TimeKeeper), 9890);

        foreach (bool wireFirst in new[] { false, true })
        foreach (bool purple in new[] { false, true })
        {
            Call("ResetForFullGameDispose", "independent late intro history");
            SetMenu(true);
            BeginMode("existing client");
            PhysicalHandshake();
            var first = ReviewRebuiltBody(typeof(TimeKeeper));
            reviewDoor = NewLockedReviewDoor();
            string run = Guid.NewGuid().ToString("N");
            PhysicalReceive(packet.Live, run);
            IngestDeath(EncodeHostDeath(packet.Row.NetId, packet.Row.Type, '\0'));
            RunFrames(1);
            Require(first.life == 0 && onDies == 1, "original boss death was not witnessed");
            RecreateClientRoom(false, false);
            var rebuilt = ReviewRebuiltBody(typeof(TimeKeeper));
            reviewDoor = NewLockedReviewDoor();
            PhysicalReceive(packet.Dead, run);

            void RemoteOpen() => Method(interaction, "ApplyRemoteDoorEvents").Invoke(receiver, new object[] {
                new List<InterDoorEvent> { new(1, 96, 144, "state_open", false, "offline-story") }
            });
            if (wireFirst) RemoteOpen();
            RunFrames(180);
            NativeBossDoorSeal(reviewDoor, purple);
            RunFrames(180);
            bool closedBeforeRetry = reviewDoor._closed;
            if (!wireFirst) RemoteOpen();
            Console.WriteLine($"DELAYED-KEEPER wireFirst={wireFirst} purple={purple} closedBeforeRetry={closedBeforeRetry} locked={reviewDoor.locked} closed={reviewDoor._closed} sealFx={reviewDoor.bgFx != null} hp={rebuilt.life} callbacks={onDies}");
        }
    }
}
