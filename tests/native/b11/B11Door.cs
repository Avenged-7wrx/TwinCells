using System;
using System.Collections;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using System.Threading;
using dc.en.loot;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using HarmonyLib;
using ModCore.Events.Interfaces.Game.Hero;
using Newtonsoft.Json.Linq;
using Game = dc.pr.Game;

public sealed partial class CoreQaExtras
{
    // Same-PC audit pair only. The mailbox is polled at 10 Hz. Exchange the
    // occurrence ids and real QPC edges directly between the two frame loops.
    sealed class DoorSession(string role, Action<string> log) : B11Session(role,log,30)
    {
        const int Contact = 0, Abort = 8, Description = 16, Ids = 2048;
        readonly Harmony hooks = new("TwinCells.QA.B11.Door");
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        EventWaitHandle ready, published, touched, fenced;
        string mode, key, level, destination;
        int delay, polls;
        object run, channel, tx, native, link;
        dc.en.inter.Exit exit;
        dc.en.Hero hero;
        dc.pr.Level floor;
        GenericCell[] cells;
        DoorTrial trial;
        long contact, commit, firstReady;
        bool pressed, drove;
        MethodInfo receive, readOne, flush, send, update;
        LevelExitSync coordinator;

        internal override bool Allowed => base.Allowed && LootPermission() && ReferenceEquals(Read(Node,"LootLink"),link);

        void Write(int offset, string value)
        {
            byte[] data = Encoding.UTF8.GetBytes(value);
            if (data.Length > 2000) throw new ArgumentException("Door metadata too long");
            view.WriteArray(offset+4,data,0,data.Length);
            view.Write(offset,data.Length);
        }

        string Load(int offset)
        {
            int length = view.ReadInt32(offset);
            if (length < 1 || length > 2000) throw new InvalidOperationException("Bad door metadata");
            var data = new byte[length];
            view.ReadArray(offset+4,data,0,length);
            return Encoding.UTF8.GetString(data);
        }

        internal override void Begin(JObject r)
        {
            mode = (string)r["mode"];
            delay = (int?)r["delayMs"] ?? 0;
            if (mode is not ("p1" or "window") || delay < 0 || delay > 30 ||
                !Guid.TryParseExact((string)r["batch"],"N",out var batch) || batch == Guid.Empty)
                throw new ArgumentException("Expected p1/window, delay 0..30 and a fresh batch");
            run = Settled(Host);
            channel = Read(run,"channel");
            tx = Read(run,"candidate");
            if ((bool)Read(tx,"intakeClosed") || ((IDictionary)Read(tx,"local")).Count != 0)
                throw new InvalidOperationException("Arm before either player presses Ready, with no pending claims");
            native = Read(run,"native");
            link = Read(run,"connection");
            hero = Game.Class.ME.hero;
            floor = hero._level;
            level = floor.map.id.ToString();
            if ((string)r["level"] != level) throw new InvalidOperationException("Wrong floor");
            exit = ExitAt(floor,r);
            destination = exit.destLevel.ToString();
            key = FormattableString.Invariant($"{exit.cx}:{exit.cy}");
            if (!AtExit(exit,hero)) throw new InvalidOperationException("Place both players inside the exit circle first");
            string name = "TwinCells.QA.B11." + batch.ToString("N");
            string description = $"{Read(channel,"Scope")}|{mode}|{level}|{key}|{destination}|{delay}";
            map = Host ? MemoryMappedFile.CreateNew(name,4096) : MemoryMappedFile.OpenExisting(name);
            view = map.CreateViewAccessor();
            if (Host) Write(Description,description);
            else if (Load(Description) != description) throw new InvalidOperationException("Mismatched batch");
            EventWaitHandle Signal(string suffix) => Host ?
                new EventWaitHandle(false,EventResetMode.ManualReset,name+suffix) : EventWaitHandle.OpenExisting(name+suffix);
            ready = Signal(".ready");
            published = Signal(".published");
            touched = Signal(".touched");
            if (mode == "p1") fenced = Signal(".fenced");
            Bind(tx.GetType());
            if (!Host) ready.Set();
            Log($"door armed role={Role} mode={mode} door={key} delayMs={delay}");
        }

        void Bind(Type transactions)
        {
            receive = transactions.GetMethod("Receive",I);
            if (mode == "window")
            {
                readOne = typeof(NetNode).GetMethod("RunOneReceive",I);
                flush = transactions.DeclaringType.GetMethod("Flush",I);
                send = LootRun.GetMethod("FlushPacket",I);
                update = typeof(LevelExitSync).GetMethod("UpdateLocalPlayerState",I);
                hooks.Patch(update,postfix:new HarmonyMethod(typeof(DoorSession),nameof(CaptureCoordinator)));
            }
            if (Host)
            {
                hooks.Patch(typeof(NetNode).GetMethod("SendLineSafe",I),postfix:new HarmonyMethod(typeof(DoorSession),nameof(Published)));
                if (mode == "window")
                    hooks.Patch(LootRun.GetMethod("DoorCanCommit",S),postfix:new HarmonyMethod(typeof(DoorSession),nameof(HoldEarly)));
                else hooks.Patch(receive,prefix:new HarmonyMethod(typeof(DoorSession),nameof(Defer)));
            }
            else
            {
                hooks.Patch(transactions.GetMethod("Request",I),prefix:new HarmonyMethod(typeof(DoorSession),nameof(ContactStart)));
                if (mode == "p1") hooks.Patch(receive,postfix:new HarmonyMethod(typeof(DoorSession),nameof(Terminal)));
            }
        }

        static void CaptureCoordinator(LevelExitSync __instance, NetNode __0)
        {
            if (active is DoorSession d && d.Node == __0 && d.pressed && B11.Enabled)
                d.coordinator = __instance;
        }

        static void ContactStart(object __instance, string __0)
        {
            if (active is DoorSession d && d.tx == __instance && d.trial?.First == __0 && d.contact == 0 && B11.Enabled)
                d.contact = Stopwatch.GetTimestamp();
        }

        static bool Defer(object __instance, object __0, int __1)
        {
            if (active is not DoorSession d || d.tx != __instance || __1 != 2 || d.trial == null ||
                !d.Allowed || Read(__0,"Op").ToString() != "Claim") return true;
            return !d.trial.Hold((string)Read(__0,"Id"),(string)Read(__0,"Request"),
                () => d.receive.Invoke(__instance,new object[]{__0,__1}));
        }

        // Observe decoded records, including compact wire ids. A denial is
        // evidence only alongside the matching host hold and the paid first id.
        static void Terminal(object __instance, object __0, int __1)
        {
            if (active is not DoorSession d || d.tx != __instance || __1 != 1 || d.trial == null ||
                !d.Allowed || Read(__0,"Op").ToString() != "Deny" ||
                ((IDictionary)Read(__instance,"local")).Contains(d.trial.Second)) return;
            d.trial.Denied((string)Read(__0,"Id"),(string)Read(__0,"Request"),
                (string)Read(__0,"Reason"),(string)Read(__0,"Availability"));
        }

        // Delay ONLY a positive answer on this door. The next normal hero
        // update retries the whole predicate. Never promote false to true.
        static void HoldEarly(NetNode __0, string __1, ref bool __result)
        {
            if (!__result || active is not DoorSession d || d.Node != __0 || d.key != __1 ||
                d.trial?.Dispatched is not > 0 || !d.Allowed) return;
            long now = Stopwatch.GetTimestamp();
            if (d.firstReady == 0) d.firstReady = now;
            if (DoorTrial.TooEarly(d.contact,now,Stopwatch.Frequency)) __result = false;
        }

        static void Published(NetNode __instance, string __0)
        {
            if (active is not DoorSession d || d.Node != __instance || d.trial?.Dispatched is not > 0 ||
                d.commit != 0 || __0?.StartsWith("EXITCOMMIT|",StringComparison.Ordinal) != true || !B11.Enabled) return;
            long now = Stopwatch.GetTimestamp();
            var fields = __0.TrimEnd('\r','\n').Split('|');
            if (fields.Length >= 6 && fields[2]+":"+fields[3] == d.key && fields[4] == d.level && fields[5] == d.destination)
                d.commit = now;
        }

        void Spawn()
        {
            // Keep the host's magnet out of this race. This is native, timed
            // and local to the two QA drops. The guest still needs real replicas.
            var terrain = floor.map;
            int x = -1, y = -1;
            foreach (int offset in new[]{12,-12,11,-11,13,-13,10,-10,14,-14})
            {
                int col = exit.cx + offset;
                if (col < 1 || col >= terrain.wid-1) continue;
                int row = terrain.getGroundY(col,Math.Max(0,exit.cy-3));
                if (row < 2 || row >= terrain.hei-1 || Math.Abs(row-exit.cy)>3 ||
                    terrain.getGroundY(col,row-2) != row) continue;
                x = col; y = row;
                break;
            }
            if (x < 0) throw new InvalidOperationException("No checked drop tile away from the door");
            cells = new GenericCell[2];
            for (int i=0; i<cells.Length; i++)
            {
                var cell = cells[i] = new GenericCell(floor,x,y,HaxeProxy.Runtime.Ref<bool>.Null,
                    HaxeProxy.Runtime.Ref<double>.Null,null) { value=1 };
                cell.init();
                cell.lockFor(30);
            }
            Log($"door drops role=host x={x} y={y} count=2");
        }

        string Occurrence(GenericCell cell)
        {
            object[] args = { cell,null };
            return (bool)LootRun.GetMethod("TryOccurrence",S).Invoke(null,args) ? (string)args[1] : null;
        }

        GenericCell Replica(string id) => native.GetType().GetMethod("ActorFor",I).Invoke(native,new object[]{id}) as GenericCell;

        void Press()
        {
            if (!AtExit(exit,hero)) throw new InvalidOperationException("Exit unavailable");
            pressed = true;
            exit.onActivate(hero,false);
        }

        // Only in the explicitly driven window. Service real FIFO records,
        // SL5 flushes and this one exit receiver on the game thread. No other
        // hero ticks, fabricated ACKs, readiness overrides or direct commits.
        void Drive()
        {
            if (mode != "window" || drove || contact == 0) return;
            drove = true;
            polls = trial.DriveWindow(contact,Stopwatch.Frequency,Stopwatch.GetTimestamp,() => {
                if (commit != 0 || !Allowed || !ReferenceEquals(LootRun.GetField("current",S).GetValue(null),run) ||
                    !Living(hero) || exit.destroyed || (bool)Read(channel,"Faulted")) return true;
                for (int i=0; i<8 && readOne.Invoke(Node,new object[]{false}) != null; i++) {}
                if (!Allowed || hero.destroyed || exit.destroyed || !ReferenceEquals(Read(run,"candidate"),tx)) return true;
                flush.Invoke(channel,null);
                send.Invoke(run,null);
                if (Host && !pressed)
                    trial.Dispatch(contact,Stopwatch.GetTimestamp(),Stopwatch.Frequency,delay,Press);
                else if (coordinator != null)
                {
                    if (Host) ((IOnHeroUpdate)coordinator).OnHeroUpdate(0);
                    else update.Invoke(coordinator,new object[]{Node,false});
                }
                return commit != 0;
            }, () => Thread.Sleep(1));
        }

        void Guest()
        {
            if (pressed)
            {
                // Observe a real, accepted LOOT_FENCE while the exact second
                // claim is still unpaid. Its pending ACK keeps the door shut.
                if (fenced != null && !fenced.WaitOne(0) && (bool)Read(tx,"pendingAck") &&
                    ((IDictionary)Read(tx,"local"))[trial.Second] is { } pending &&
                    trial.WitnessFence((long)Read(tx,"cut"),(string)Read(pending,"Request"))) fenced.Set();
                return;
            }
            if (!published.WaitOne(0)) return;
            if (trial == null)
            {
                var ids = Load(Ids).Split('|');
                trial = new DoorTrial(mode,ids[0],ids[1],Log);
            }
            var first = Replica(trial.First);
            var second = Replica(trial.Second);
            if (first == null || second == null || first.destroyed || second.destroyed ||
                Occurrence(first) != trial.First || Occurrence(second) != trial.Second) return;
            trial.Touch(id => {
                var cell = id == trial.First ? first : second;
                cell.magnetedTo = hero;
                cell.pickUp(hero);
                var local = (IDictionary)Read(tx,"local");
                if (!local.Contains(id) || contact == 0) return false;
                if (id == trial.Second && mode == "p1")
                    trial.WatchDenial((string)Read(local[id],"Request"));
                return true;
            }, () => {
                view.Write(Contact,contact);
                touched.Set();
                Press();
            });
            Drive();
            Log($"door guest contact={contact} first={trial.First} second={trial.Second} activated=True polls={polls}");
        }

        internal override bool Frame()
        {
            if (commit != 0) return true;
            if (view.ReadInt32(Abort) != 0) throw new InvalidOperationException("Other seat stopped");
            if (Game.Class.ME?.curLevel?.HashlinkPointer != floor.HashlinkPointer ||
                Game.Class.ME?.hero?.HashlinkPointer != hero.HashlinkPointer || exit.destroyed)
            {
                if (!Host && pressed) return true;
                throw new InvalidOperationException("Floor changed before commit");
            }
            if (!Host) { Guest(); return false; }
            if (!ready.WaitOne(0)) return false;
            if (cells == null) Spawn();
            if (trial == null)
            {
                var first = Occurrence(cells[0]);
                var second = Occurrence(cells[1]);
                if (first == null || second == null) return false;
                trial = new DoorTrial(mode,first,second,Log);
                Write(Ids,first+"|"+second);
                published.Set();
                Log($"door authored first={first} second={second}");
            }
            if (!touched.WaitOne(0)) return false;
            contact = view.ReadInt64(Contact);
            Drive();
            trial.Dispatch(contact,Stopwatch.GetTimestamp(),Stopwatch.Frequency,delay,Press);
            if (trial.Pending && pressed && fenced.WaitOne(0) &&
                (string)Read(tx,"doorKey") == key && (bool)Read(tx,"intakeClosed"))
            {
                Log("door release role=host id=" + trial.Second + " after=guest-fence");
                trial.Release(true);
            }
            return commit != 0;
        }

        internal override void Close()
        {
            try
            {
                if (commit != 0)
                {
                    var ok = DoorTrial.InWindow(contact,trial.Dispatched,commit,Stopwatch.Frequency);
                    Log($"door commit contact={contact} dispatch={trial.Dispatched} commit={commit} frequency={Stopwatch.Frequency} id={trial.First} mode={mode} firstReady={firstReady} polls={polls} inWindow={ok}");
                }
                if (view != null && commit == 0 && (Host || !pressed)) view.Write(Abort,1);
                // Never strand a claim on cancel. Never replay it into another session.
                if (trial?.Pending == true && ReferenceEquals(Read(Node,"LootLink"),link) &&
                    ReferenceEquals(LootRun.GetField("current",S).GetValue(null),run) && Read(run,"candidate") == tx)
                    trial.Release(true);
            }
            finally
            {
                hooks.UnpatchSelf();
                fenced?.Dispose(); touched?.Dispose(); published?.Dispose(); ready?.Dispose();
                view?.Dispose(); map?.Dispose();
            }
        }
    }
}
