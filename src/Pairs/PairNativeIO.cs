using dc.tool;
using dc.pr;
using DeadCellsMultiplayerMod;
using ModCore.Utilities;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;
using Bytes = dc.haxe.io.Bytes;

namespace TwinCells.Pairs;

// Attach on explicit lobby selection, on the game thread. Native CustomGameData.load/save
// construct their own slot strings and use these same three tool.File entry points.
internal static class PairNativeIO
{
    private static bool installed;
    [ThreadStatic] private static PairSession? saving;
    [ThreadStatic] private static byte[]? generated;
    // A native level-entry save can re-enter getGame before its profile read has finished.
    // Keep only the request, never a native orig delegate or projected bytes from the old world.
    private sealed class EntrySave(PairSession session)
    {
        internal readonly PairSession Session = session;
        internal IntPtr User, Game, ExpectedUser;
        internal bool OnlyData = true;
    }
    [ThreadStatic] private static EntrySave? entering;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,EntrySave> atReady = new();
    [ThreadStatic] private static Exception? writeFault;
    [ThreadStatic] private static dc.User? preparedUser;
    [ThreadStatic] private static PairSession? preparedSession;
    internal const string RefusedPath = "TwinCells/Pairs/:unavailable/";
    private static PairSession? userSession;
    private static IntPtr runUser;
    private static int? completedAtStart;
    internal static bool OwnsUser(dc.User user) => PairMode.Bound is { } session &&
        !session.NativeLoadFailed && session == userSession && runUser != IntPtr.Zero && user.HashlinkPointer == runUser &&
        Game.Class.ME?.user?.HashlinkPointer == runUser && LobbySession.IsInActualRun();
    private sealed record DecodedWorld(string Revision,IntPtr User,IntPtr Game,IntPtr Backup,IntPtr EntryHero = default);
    private sealed record CheckedLaunch(string Revision,dc.User User);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,CheckedLaunch> checkedLaunch = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,DecodedWorld> decoded = new();
    private sealed record RestoredFloor(IntPtr Game, HashSet<(IntPtr Level, int Uid)> Rooms, string Revision);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,RestoredFloor> restored = new();

    // Both seats verified the same native world bytes. Keep the revision at load time:
    // another checkpoint can advance HEAD before the mob activation finishes.
    internal static string? RestoredCheckpoint(Level? level) =>
        level != null && PairMode.Bound is { NativeLoadFailed: false } pair && restored.TryGetValue(pair, out var floor) &&
        floor.Rooms.Contains((level.HashlinkPointer, level.__uid)) && level.game?.HashlinkPointer == floor.Game
            ? floor.Revision : null;

    // The save holds every room of the floor, visited or not, and no generator runs for them after a load.
    private static HashSet<(IntPtr Level, int Uid)> RestoredRooms(Game game, Level floor)
    {
        var rooms = new HashSet<(IntPtr Level, int Uid)> { (floor.HashlinkPointer, floor.__uid) };
        try
        {
            if (game.subLevels is { } saved)
                for (int i = 0; i < saved.length; i++)
                    if (saved.getDyn(i) is Level room) rooms.Add((room.HashlinkPointer, room.__uid));
        }
        catch { /* A room that cannot be read has no proof. The floor keeps its own. */ }
        return rooms;
    }

    // User.endMainGame #246 and the abandon branch of User.newGame #245 both
    // consult #5562. Only the authoritative purse may contribute to a shared bank.
    private static int KeptMoney(PairSession pair, Game game)
    {
        if (!pair.Host && pair.LootRevision > 0) return 0;
        var data = game.data;
        int money = data.money;
        if (money <= 0) return 0;
        int tier = data.isCustom ? data.cgData?.numSaveMoney ?? -1 : -1;
        // #5562 ops 0-8 turn null into -1 and look up the unlocked tier for any negative value.
        int limit = game.user.itemMeta.getDeathMoneyRetrieval(ref tier);
        return Math.Clamp(limit,0,money);
    }

    internal static void BeginNewGame(PairSession pair, Game? previous)
    {
        PairNativeDrops.ObserveClaims();
        // The pause/death barrier has settled. The factory will read a stripped
        // profile, so take just the reserve from the outgoing game before disposal.
        pair.BeginNewGame(previous != null && userSession == pair && previous.user?.HashlinkPointer == runUser &&
            previous.user.mainGame?.HashlinkPointer == previous.HashlinkPointer ? KeptMoney(pair,previous) : null);
    }

    private sealed record DepartingHero(PairStore Store,string World,int Seed,int Run,string Level,HeroRecord Record,long Frame,int Money);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,DepartingHero> departing = new();
    private static volatile DepartingHero? captured;

    internal static void CaptureDepartingGuest(dc.User? user)
    {
        if (PairMode.Bound is not { Host:false, CoopId:{ } world } pair || userSession != pair ||
            Game.Class.ME is not { hero:not null, data:{ } data } game || user == null ||
            user.HashlinkPointer != runUser || game.user?.HashlinkPointer != runUser) return;
        var hero = NativeHero.Capture(pair.Players.Local,game);
        var last = new DepartingHero(pair.Store,world,data.gameSeed,data.curRunId,data.mainLevel?.ToString() ?? "",hero,ModEntry.BootFrame,KeptMoney(pair,game));
        departing.AddOrUpdate(pair,last);
        // A Shared Loot save needs the hero of its own cut instead.
        captured = pair.LootRevision == 0 ? last : null;
    }

    // The next connection has a new session, and the next start of the game no memory at all: store the hero of a guest
    // who leaves the world in the very frame of his capture. A room change captures him too, but there he plays on, and
    // that hero must never confirm a later save.
    internal static void StoreDeparture()
    {
        if (captured is not { } left || ModEntry.BootFrame - left.Frame > 1) return;
        captured = null;
        // The disk flush stays off the game thread. In order, one after the other. A closing game waits for the last one.
        departureWrite = departureWrite.ContinueWith(_ => {
            try { left.Store.KeepDeparture(left.World,left.Seed,left.Run,left.Level,left.Record); }
            catch (Exception ex) { LobbySession._log?.Warning("[PAIR] departing hero not stored: {Reason}",ex.Message); }
        },CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
    }
    private static volatile Task departureWrite = Task.CompletedTask;

    // A Shared Loot guest leaves after the host has saved, but before the host's question for the hero of that cut (ASK) is
    // here. It can come after a reconnect or in the next start of the game, and until now only this session holds the hero.
    internal static void StoreFrozenHero(PairSession pair,Guid cut)
    {
        // None: the answer to that question is on the disk already.
        if (pair.FrozenHero(cut,out var world,out int seed,out int run) is not { } hero) return;
        departureWrite = departureWrite.ContinueWith(_ => {
            try { pair.Store.KeepDeparture(world,seed,run,"",hero,cut); }
            catch (Exception ex)
            { MainThreadPump.EnqueueCriticalMainThreadCoalesced("pair:departure-failed", () => LobbySession.StorageFailure(ex)); }
        },CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
    }

    // Main.onExit saves in the last frame of a game that is closed inside a world.
    private static void ProcessClosing(object? sender,EventArgs args)
    {
        StoreDeparture();
        departureWrite.Wait(TimeSpan.FromSeconds(2));
    }

    // The connection or the shared world is gone while this guest still stands in it. His hero is the only record that
    // can confirm what the host saves of this floor from now on. No native save runs on that way to the title.
    internal static void KeepDepartingGuest()
    {
        if (PairMode.Bound is not { Host:false }) return;
        try { CaptureDepartingGuest(Game.Class.ME?.user); StoreDeparture(); }
        catch (Exception ex) { LobbySession._log?.Warning("[PAIR] departing hero not captured: {Reason}",ex.Message); }
    }

    // Null: the game has put the save off (Main.writeSave returned false) and writes it by itself as soon as it can.
    internal static Task? CheckpointBeforeExit(PairSession session, Func<bool> write)
    {
        long before = session.Captures;
        bool saved = write(); // The native save guard can return normally after refusing a write.
        if (session == PairMode.Bound && session.Captures == before && !saved) return null;
        if (session != PairMode.Bound || session.Captures == before)
            throw new IOException("Host checkpoint was not captured before pair exit");
        return session.ExitWriter; // Only the native capture belongs on the game thread.
    }

    internal static void Select()
    {
        if (!installed)
        {
            Hook__File.exists += ExistsHook;
            Hook__File.getBytes += GetHook;
            Hook__File.saveBytes += PutHook;
            Hook__File.delete += DeleteHook;
            dc.en.Hook_Hero.serialize += NativeProjection.WriteHero;
            dc.en.Hook_Hero.unserialize += NativeProjection.ReadHero;
            Hook_GameData.serialize += NativeProjection.WriteData;
            dc.Hook_User.serialize += NativeProjection.WriteUser;
            dc.hxbit.Hook_Serializer.addObjRef += NativeHeroBody.Reference;
            dc.hxbit.Hook_Serializer.addKnownRef += NativeHeroBody.Known;
            dc.hxbit.Hook_Serializer.addAnyRef += NativeHeroBody.Any;
            dc.hxbit.Hook_Serializer.endLoad += NativeHeroBody.ReadContext;
            dc.pr.Hook_Level.serialize += NativeHeroBody.WriteLevel;
            dc.tool.Hook_Team.serialize += NativeHeroBody.WriteTeam;
            dc.en.Hook_Mob.serialize += NativeHeroBody.WriteMob;
            Hook__Save.readSave += ReadHook;
            Hook__Save.tryLoad += TryLoadHook;
            dc.Hook_Main.getGame += GameHook;
            dc.en.Hook_Hero.init += InitHook;
            PairNativeDrops.Install();
            PairWorldGeneration.Install();
            AppDomain.CurrentDomain.ProcessExit += ProcessClosing;
            installed = true;
        }
        PairMode.Request();
    }

    internal static string? Component(string path)
    {
        if (!PairMode.Enabled)
        {
            if (path.StartsWith("TwinCells/Pairs/",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Expired pair path");
            return null;
        }
        if (path.StartsWith("customGameData_", StringComparison.OrdinalIgnoreCase))
        {
            _ = PairMode.Current;
            if (!path.EndsWith(".json",StringComparison.Ordinal)) throw new InvalidDataException("Invalid Custom Mode path");
            var tokens = path[15..^5].Split("_customPreset_",StringSplitOptions.None);
            if (!int.TryParse(tokens[0],System.Globalization.NumberStyles.None,null,out _))
                throw new InvalidDataException("Invalid Custom Mode slot");
            if (tokens.Length == 1) return PairStore.Custom;
            if (tokens.Length == 2 && int.TryParse(tokens[1],System.Globalization.NumberStyles.None,null,out int preset))
                return PairStore.Preset(preset);
            throw new InvalidDataException("Invalid Custom Mode preset");
        }
        var prefix = PairMode.Current.Prefix;
        if (path == prefix + PairStore.World) return PairStore.World;
        if (path == prefix + PairStore.Custom) return PairStore.Custom;
        throw new InvalidDataException("Stale or unknown pair path");
    }

    private static bool Exists(Hook__File.orig_exists orig, dc.String path) =>
        Component(path.ToString()) is { } name ? PairMode.Current.Content(name) != null : orig(path);
    private static Bytes Get(Hook__File.orig_getBytes orig, dc.String path)
    {
        var name = Component(path.ToString());
        if (name == null) return orig(path);
        var session = PairMode.Current;
        if (name == PairStore.World && !session.NeedsRestore && !session.ProfileLaunch && !session.ProfilePreview) throw new InvalidOperationException("Pair load was not armed");
        return NativeHero.NativeBytes(session.Content(name) ?? throw new FileNotFoundException(name));
    }
    private static void Put(Hook__File.orig_saveBytes orig, dc.String path, Bytes bytes)
    {
        var name = Component(path.ToString());
        if (name == null) { orig(path,bytes); return; }
        var session = PairMode.Current;
        if (PairStore.IsRules(name)) { session.SetRules(NativeHero.CopyBytes(bytes,PairStore.CustomLimit), name); return; }
        if (saving != session || generated != null) throw new InvalidOperationException("Unscoped pair world write");
        generated = NativeHero.CopyBytes(bytes,PairStore.WorldLimit);
    }

    private static void Delete(Hook__File.orig_delete orig, dc.String path)
    {
        if (Component(path.ToString()) != null) throw new InvalidOperationException("Cannot delete pair progress through slot API");
        orig(path);
    }

    // File hooks are also called directly by native menus. Never fall back to a real slot on rejection.
    private static bool Reserved(dc.String path) =>
        path.ToString().StartsWith("TwinCells/Pairs/",StringComparison.OrdinalIgnoreCase);
    private static bool ExistsHook(Hook__File.orig_exists orig,dc.String path)
    {
        if (!PairMode.Enabled && !Reserved(path)) return orig(path);
        try { return Exists(orig,path); }
        catch (Exception ex) { LobbySession.StorageFailure(ex,true); return false; }
    }
    private static Bytes GetHook(Hook__File.orig_getBytes orig,dc.String path)
    {
        if (!PairMode.Enabled && !Reserved(path)) return orig(path);
        try { return Get(orig,path); }
        catch (Exception ex) { LobbySession.StorageFailure(ex,true); return null!; }
    }
    private static void PutHook(Hook__File.orig_saveBytes orig,dc.String path,Bytes bytes)
    {
        if (!PairMode.Enabled && !Reserved(path)) { orig(path,bytes); return; }
        try { Put(orig,path,bytes); }
        catch (Exception ex)
        {
            if (saving != null) writeFault = ex; // even if the native writer continues, reject the whole projection
            else LobbySession.StorageFailure(ex);
        }
    }
    private static void DeleteHook(Hook__File.orig_delete orig,dc.String path)
    {
        if (!PairMode.Enabled && !Reserved(path)) { orig(path); return; }
        try { Delete(orig,path); }
        catch (Exception ex) { if (saving != null) writeFault = ex; else LobbySession.StorageFailure(ex); }
    }

    internal static void Save(Hook__Save.orig_save orig, dc.User user, bool onlyGameData)
    {
        var session = PairMode.Current;
        if (!session.Host || saving != null) throw new InvalidOperationException("Invalid pair save authority");
        // A second Yes writes the departing game before calling Main.launchGame.
        if (LobbySession.NetRef?.ManualRestartDepartingWorld is { } departing &&
            departing.HashlinkPointer == user.mainGame?.HashlinkPointer) return;
        session.WriterFailed ??= error => MainThreadPump.EnqueueCriticalMainThreadCoalesced("pair:writer-failed", () => {
            if (PairMode.Bound == session) LobbySession.StorageFailure(error);
        });
        session.SavedWhileDisconnected ??= () => MainThreadPump.EnqueueMainThreadCoalesced("pair:waiting-status", () => {
            if (PairMode.Bound == session && LobbySession.HostPairWaitingText() is { } message)
                DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(message);
        });
        PairSharedLoot? loot = null;
        PairLootProof? proof = null;
        // The title can retire difficulty before a late native save callback.
        // Never downgrade that accepted loot world into an Ordinary checkpoint.
        if ((session.LootRevision > 0 || CoopDifficultyHooks.Session.RunMode == 1) &&
            (user.mainGame != null || user.mainGameData != null) &&
            !SharedLootRun.RequestSave(session,onlyGameData,out loot,out proof)) return;
        if (LobbySession.NetRef is { } net && !net.PairCheckpointReady) return;
        if (session.NativeLoadFailed) throw new InvalidDataException("Pair load was refused");
        if ((session.ProfileLaunch || session.NeedsRestore) && session.CoopId != null &&
            (entering ?? (atReady.TryGetValue(session,out var queued) ? queued : null)) is { } entry && entry.Session == session)
        {
            // The outgoing title can autosave while Main schedules its factory.
            // The verified decoded User is the only one this Continue can replay.
            if (entry.ExpectedUser!=IntPtr.Zero && entry.ExpectedUser!=user.HashlinkPointer) return;
            if (entry.User != IntPtr.Zero && entry.User != user.HashlinkPointer)
                throw new InvalidDataException("Level-entry save changed user");
            entry.User = user.HashlinkPointer;
            entry.OnlyData &= onlyGameData;
            return;
        }
        if (session.NeedsRestore || session.ProfileLaunch || session.ProfilePreview || session.CoopId == null)
            throw new InvalidOperationException("Pair checkpoint is not writable");
        Game? game = Game.Class.ME;
        bool hasRun = user.mainGame != null || user.mainGameData != null;
        if (hasRun && (game?.hero == null || game.user?.HashlinkPointer != user.HashlinkPointer ||
            (user.mainGame != null && user.mainGame.HashlinkPointer != game.HashlinkPointer)))
            throw new InvalidOperationException("Pair save has no authoritative local hero");
        var owned = new HashSet<IntPtr>();
        PairNativeDrops.ObserveClaims();
        // The body is packed a second time behind the world if the two share something, so the scroll counts for the whole save.
        using var scroll = hasRun ? UI.WorldWindows.CountScroll(game!.hero) : null;
        var hero = hasRun ? NativeHero.Capture(session.Players.Local,game!,owned) : null;
        try
        {
            saving = session;
            NativeProjection.Source = game;
            NativeProjection.DataCount = NativeProjection.UserCount = 0;
            NativeProjection.SawHero = false;
            NativeHeroBody.SharedGuard = hasRun ? owned : null;
            NativeHeroBody.ReplicaPrivate = hasRun ? NativeHeroBody.ReplicaComponents() : null;
            NativeHeroBody.ContextRefs = hasRun ? new() : null;
            NativeProjection.Writing = true;
            var sidecar = session.Store.StageModded(null);
            orig(user,onlyGameData);
            if (writeFault != null) throw new IOException("Pair file write was refused",writeFault);
            var bytes = generated ?? throw new IOException("Native save produced no pair file");
            if (NativeProjection.UserCount == 0 || (hasRun && NativeProjection.DataCount == 0) ||
                (!onlyGameData && user.mainGame != null && !NativeProjection.SawHero))
                throw new InvalidDataException("Incomplete native pair projection");
            // The detached story codec may serialise a previous checkpoint here.
            // Its serializer must not inherit the live host's hero/body hooks.
            NativeProjection.Writing = false;
            NativeHeroBody.SharedGuard = null;
            if (hero?.Fields is { } fields && NativeHeroBody.ContextRefs is { Count:>0 })
                hero=hero with { Fields=fields with { Body=NativeHeroBody.Pack(game!,new()) } };
            NativeHeroBody.ContextRefs=null;
            // Credits #10364 increments runsCompleted even when the host has zero
            // cells. Keep that completed run's actual identity in the summary.
            // Other profile writes (including the Time Keeper reset) have no win.
            bool won = !hasRun && session == userSession && user.HashlinkPointer == runUser &&
                game?.user?.HashlinkPointer == runUser && completedAtStart is int before &&
                user.userStats?.runsCompleted == before + 1;
            var data = hasRun || won ? game!.data : null;
            var difficulty = CoopDifficultyHooks.Session;
            var summary = new PairSummary(data?.mainLevel?.ToString() ?? "",data?.gameSeed ?? 0,data?.curRunId ?? 0,
                user.bossRuneActivated,data?.isCustom ?? false,DateTimeOffset.UtcNow.ToString("O"),
                CoopDifficulty: hasRun ? (int)difficulty.Run : 0, CoopMode: hasRun ? difficulty.RunMode : 0);
            if (proof != null && summary.CoopMode != 1) return;
            if (summary.CoopMode == 1)
            {
                if (proof == null || !SharedLootRun.CheckCapture(proof))
                {
                    SharedLootRun.RequestSave(session,onlyGameData,out _,out _);
                    return;
                }
                summary = summary with { LootOrigins = SharedLootRun.SaveOrigins(summary.Level) };
            }
            session.Save(bytes,summary,hero,hasRun ? null : NativeProjection.Profile(user),
                PairFiles.Read(sidecar,PairStore.ModdedLimit),loot,proof);
            atReady.Remove(session);
            LobbySession.ClearStorageNotice();
            LobbySession.NetRef?.PairCommand(x => x.Refresh());
        }
        finally { writeFault = null; generated = null; saving = null; NativeProjection.Source = null;
            NativeProjection.Writing = false; NativeHeroBody.SharedGuard = null; NativeHeroBody.ContextRefs=null; NativeHeroBody.ReplicaPrivate=null; }
    }

    internal static HeroRecord? CaptureConfirmation(PairConfirmation q)
    {
        if (PairMode.Bound is not { } pair) return null;
        if (!q.HasRun) return FinishedRun(pair,q);
        if (userSession != pair || pair.CoopId != q.World) return null;
        var game = Game.Class.ME;
        if (departing.TryGetValue(pair,out var last) && last.World == q.World && last.Seed == q.Summary.Seed &&
            last.Run == q.Summary.Run && last.Level == q.Summary.Level && !LobbySession.IsInActualRun())
            return last.Record;
        if (game?.hero == null || game.user?.HashlinkPointer != runUser || game.data?.curRunId != q.Summary.Run ||
            game.data.gameSeed != q.Summary.Seed || game.data.mainLevel?.ToString() != q.Summary.Level) return null;
        return NativeHero.Capture(pair.Players.Local, game);
    }

    // Only the host's ending writes a save without a run, and it keeps nothing but the personal profiles. The guest never
    // runs that ending. Its game is still in the run, has just left it for the title, or lost the connection long ago.
    private static HeroRecord? FinishedRun(PairSession pair, PairConfirmation q)
    {
        bool inRun = LobbySession.IsInActualRun();
        if (userSession == pair && pair.CoopId == q.World)
        {
            var game = Game.Class.ME;
            var user = game?.user ?? dc.Main.Class.ME?.user;
            if (!string.IsNullOrEmpty(q.Summary.Level) && q.Author == pair.Players.Peer.Value)
            {
                if (game?.user?.HashlinkPointer == runUser && game.data is { } data && game.hero is { } hero &&
                    data.gameSeed == q.Summary.Seed && data.curRunId == q.Summary.Run)
                {
                    PairNativeDrops.ObserveClaims();
                    var profile = NativeProjection.Profile(game.user) with { DeathMoney=KeptMoney(pair,game), DeathCells=hero.cells };
                    return pair.TagLocal(HeroRecord.Starter(pair.Players.Local) with { Profile=profile });
                }
                if (departing.TryGetValue(pair,out var end) && end.World == q.World &&
                    end.Seed == q.Summary.Seed && end.Run == q.Summary.Run && end.Record.Profile is { } p)
                    return pair.TagLocal(HeroRecord.Starter(pair.Players.Local) with {
                        Profile=p with { DeathMoney=end.Money, DeathCells=end.Record.Fields!.Cells } });
            }
            if (user?.HashlinkPointer == runUser) // the tickets keep a death reward that already lies in this run from being paid again
                return pair.TagLocal(HeroRecord.Starter(pair.Players.Local) with { Profile = NativeProjection.Profile(user!) });
            if (!inRun && departing.TryGetValue(pair,out var left) && left.World == q.World)
                return left.Record with { Fields = null };
        }
        // No world of this session, or none left. The run began from the save before this one, with this player's
        // agreement, and that save holds his profile. A first run began with a new one.
        var before = pair.Store.Head;
        if (inRun || q.Author != pair.Players.Peer.Value || q.Generation != (before?.Manifest.Generation ?? 0) + 1) return null;
        var own = before == null ? HeroRecord.Starter(pair.Players.Local)
            : HeroRecord.Read(before.Files[pair.Players.Local.HeroFile],pair.Players.Local);
        return own with { Fields = null, Profile = own.Profile ?? NewProfile };
    }
    // As User.new leaves it. The game cannot start a run without a known body and head.
    private static readonly PersonalProfile NewProfile = new(0,0,0,null,"PrisonerDefault","BaseFlame");

    // The host saves a floor before his partner has changed level, so the question for it comes too early. It waits here
    // until the local hero stands on the named floor, and the answer holds the record of that moment. Game thread.
    private sealed class HeldQuestion(PairSession pair,PairConfirmation question,Action<HeroRecord?> reply,long now)
    {
        internal readonly PairSession Pair = pair;
        internal readonly PairConfirmation Question = question;
        internal readonly Action<HeroRecord?> Reply = reply;
        internal readonly long Until = now + 90000;
        internal long Next = now + HeldCheckMs;
    }
    private const long HeldCheckMs = 200;
    private static HeldQuestion? held;
    // The host's newest save of this world ended the run, so nothing of it is lost when he goes to the title.
    private static string? finishedWorld;
    internal static bool RunFinished(string world) => finishedWorld == world;

    internal static void AnswerConfirmation(PairConfirmation q,bool playing,Action<HeroRecord?> reply)
    {
        held = null; // a newer save has replaced the question that waited
        finishedWorld = q.HasRun ? null : q.World;
        if (playing && PairMode.Bound is { } pair && Approaching(pair,q)) held = new(pair,q,reply,Environment.TickCount64);
        else reply(CaptureConfirmation(q));
    }

    // Every update of the ready local hero.
    internal static void AdvanceConfirmation()
    {
        if (PairMode.Bound is { PartnerLoading:true } pair && LobbySession.NetRef?.HasRemoteInWorld() == true) pair.PartnerLoadEnded();
        if (held is not { } h) return;
        long now = Environment.TickCount64;
        if (now < h.Next) return;
        h.Next = now + HeldCheckMs;
        if (now < h.Until && PairMode.Bound == h.Pair && Approaching(h.Pair,h.Question)) return;
        held = null;
        HeroRecord? hero = null;
        try { if (PairMode.Bound == h.Pair) hero = CaptureConfirmation(h.Question); }
        catch (Exception ex) { LobbySession._log?.Warning("[PAIR] held question not answered: {Reason}",ex.Message); }
        h.Reply(hero);
    }

    // The question names this very world, but its floor is not under the local hero yet: a level change, the first load
    // or a restart is still on its way here. Another world, a question at the title and one inside a restart hold (that
    // world is paused and gets no hero update) are answered at once.
    private static bool Approaching(PairSession pair,PairConfirmation q)
    {
        if (pair.Host || !q.HasRun || pair.CoopId != q.World) return false;
        if (userSession != pair || Game.Class.ME is not { user:{ } user } game || user.HashlinkPointer != runUser) return true;
        if (game.paused) return false;
        return game.data is not { } data || data.curRunId != q.Summary.Run || data.gameSeed != q.Summary.Seed ||
            data.mainLevel?.ToString() != q.Summary.Level || game.hero?._level is null or { destroyed:true };
    }

    // Main.getGame creates a fresh User on a null tryLoad, even for Continue. For an existing
    // checkpoint verify one native decode before entering that factory, then serve that exact
    // User to its tryLoad. Its only preceding instruction with side effects clears Main.user.
    // A refused decode must leave the title and its loader alive. Main.launchGame can
    // schedule LevelTransition.goto before a late factory failure returns to managed code.
    internal static void CheckContinue(dc.Main main, PairSession s)
    {
        checkedLaunch.Remove(s);
        var titleUser = main.user;
        try
        {
            main.user = null!;
            var user = dc.tool.Save.Class.tryLoad.Invoke();
            if (s.NativeLoadFailed || user == null || !decoded.TryGetValue(s,out var load) ||
                load.Revision != s.Revision || load.User != user.HashlinkPointer)
                throw new InvalidDataException("Pair checkpoint could not be decoded");
            checkedLaunch.Add(s,new(load.Revision,user));
            if(s.Host) atReady.AddOrUpdate(s,new EntrySave(s){ExpectedUser=user.HashlinkPointer});
        }
        finally { main.user = titleUser; }
    }

    // User.newGame skipped the launch inside getGame, because the partner's link has gone since both released it.
    private static bool partnerLost;
    internal static void PartnerLostAtLaunch() => partnerLost = true;

    // Nothing is wrong with the save then. The session stays usable, so a partner who comes back can start from it.
    private static bool CancelLaunch(PairSession? s)
    {
        if (!partnerLost || s is not { NativeLoadFailed:false, ProfileLaunch:true } || PairMode.Bound != s) return false;
        try { s.FinishProfile(); }
        catch(Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        decoded.Remove(s);
        checkedLaunch.Remove(s);
        return true;
    }

    internal static Game GameHook(dc.Hook_Main.orig_getGame orig,dc.Main main,dc.LaunchMode mode)
    {
        if (!PairMode.Enabled) return orig(main,mode);
        partnerLost=false;
        var owner=PairMode.Bound;
        var titleUser=main?.user;
        var heldGame=Game.Class.ME;
        try
        {
            var s=PairMode.Current;
            if (s.NativeLoadFailed || (mode is dc.LaunchMode.LoadSave ? !s.NeedsRestore : !s.ProfileLaunch))
                throw new InvalidOperationException("Pair native launch was not armed");
            if (s.Revision != null)
            {
                main.user=null!; // same as the pinned Main.cleanUser before tryLoad
                if (checkedLaunch.TryGetValue(s,out var prior) && prior.Revision == s.Revision)
                    preparedUser=prior.User;
                else
                    preparedUser=dc.tool.Save.Class.tryLoad.Invoke() ?? throw new InvalidDataException("Pair checkpoint could not be decoded");
                checkedLaunch.Remove(s);
                preparedSession=s;
            }
            return GetGame(orig,main,mode);
        }
        catch(Exception ex)
        {
            if (main!=null) main.user=titleUser!;
            bool alone=CancelLaunch(owner);
            if (owner!=null && !alone) owner.NativeLoadFailed=true;
            // Main.transition adopts only a returned Game. One that orig built is already a child of
            // Main (libs.Process constructor) and would keep updating under the title.
            (LobbySession._log ?? Serilog.Log.Logger).Error(ex, "[PAIR] Native game factory failed");
            TwinCells.UI.WorldScenes.AbandonNewGame(heldGame);
            if (alone) { LobbySession.LeaveSkippedLaunch(owner!.Store.Head?.Manifest.HasRun == false); return null!; }
            LoadFailed(ex);
            // Main.transition keeps the loading screen for a null game and nothing retries.
            ReturnAfterFailedLoad();
            return null!;
        }
        finally { preparedUser=null; preparedSession=null; }
    }

    internal static void LoadFailed(Exception ex, bool notify = true)
    {
        if (PairMode.Bound is { } s && (s.ProfileLaunch || s.NeedsRestore))
        {
            s.DiscardRestartMoney();
            s.NativeLoadFailed=true;
            if (s.NeedsRestore) s.CountLoadRefusal();
            decoded.Remove(s);
            checkedLaunch.Remove(s);
            // The refusal was caught. The crash marker is reserved for an interrupted
            // native activation, so reconnect can still select this confirmed head.
            try { s.Store.FinishLoad(); } catch(IOException) { } catch(UnauthorizedAccessException) { }
        }
        if (notify) LobbySession.StorageFailure(ex,true);
        else LobbySession._log?.Warning("[PAIR] launch refused: {Reason}",ex.GetBaseException().Message);
    }
    private static dc.User TryLoadHook(Hook__Save.orig_tryLoad orig)
    {
        if (!PairMode.Enabled) return orig();
        try
        {
            if (PairMode.Bound?.NativeLoadFailed == true) throw new InvalidDataException("Pair load was refused");
            if (preparedSession != null && preparedSession==PairMode.Bound) return preparedUser!;
            return TryLoad(orig);
        }
        catch(Exception ex) { LoadFailed(ex); return null!; }
    }
    private static dc.User ReadHook(Hook__Save.orig_readSave orig,Bytes bytes)
    {
        if (!PairMode.Enabled) return orig(bytes);
        try { return ReadSave(orig,bytes); }
        catch(Exception ex) { LoadFailed(ex); return null!; }
    }
    private static void InitHook(dc.en.Hook_Hero.orig_init orig,dc.en.Hero hero)
    {
        if (PairMode.Bound?.NeedsRestore != true) { orig(hero); return; }
        // The native caller still owns a live, constructed Hero. Returning without
        // initializing its managers leaves later level-transition callbacks unsafe.
        try { PrepareHero(hero); }
        catch(Exception ex) { LoadFailed(ex); ReturnAfterFailedLoad(); }
        orig(hero);
    }
    internal static bool Ready(Game game,dc.en.Hero hero)
    {
        try
        {
            if (PairMode.Current.NativeLoadFailed) { ReturnAfterFailedLoad(); return false; }
            RestoreReady(game,hero);
            PairNativeDrops.Ready(game,hero);
            if (atReady.TryGetValue(PairMode.Current,out var entry)) ReplayEntry(entry,game);
            return true;
        }
        catch(Exception ex)
        {
            if (PairMode.Bound is { } owner) owner.NativeLoadFailed=true;
            LoadFailed(ex);
            ReturnAfterFailedLoad();
            return false;
        }
    }
    internal static void ReturnAfterFailedLoad()
    {
        // A claimed restart already owns the title transition and its reason on both PCs.
        if (LobbySession.NetRef is { RestartPending: true } restarting)
        {
            LobbySession.FailNativeRestart(restarting, "native-launch");
            return;
        }
        var owner=PairMode.Bound;
        // Init, the first controllable frame and a peer refusal can arrive on separate frames.
        // Another #5648 would cancel the running fade without its title callback.
        if (owner != null)
        {
            if (owner.LoadExitQueued) return;
            owner.LoadExitQueued = true;
        }
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("pair:failed-load", () => {
            // A disconnect before control can release the session while its Game is still live.
            if (owner!=null ? PairMode.Bound==owner && owner.NativeLoadFailed : PairMode.Enabled)
            {
                // #8398 may already have installed the pair destination's fallback title.
                if (dc.Main.Class.ME?.curProcess is TitleScreen) return;
                // Before MarkInRun the title hook will not retire PLAY, even on a host that lost the link.
                if (LobbySession.NetRef is { } net) LobbySession.ReturnPairToLobby(net);
                LobbySession.ForceExitToMainMenu();
            }
        });
    }
    private static void ReplayEntry(EntrySave entry,Game game)
    {
        atReady.Remove(entry.Session);
        if (PairMode.Bound!=entry.Session || entry.User==IntPtr.Zero) return;
        try
        {
            var user=game.user;
            if (entry.Session.NativeLoadFailed || user==null || entry.User!=user.HashlinkPointer ||
                entry.Game!=game.HashlinkPointer ||
                Game.Class.ME is { } current && game.HashlinkPointer!=current.HashlinkPointer)
                throw new InvalidOperationException("Level-entry save does not belong to this world");
            if (Game.Class.ME == null || game.hero == null || (user.mainGame == null && user.mainGameData == null))
            { atReady.Add(entry.Session,entry); return; }
            // The game asked before it requested this save, and a scene or a popup can have opened since. Main.update asks again.
            if (!entry.OnlyData && !user.prepareSave()) { dc.Main.Class.ME.waitToSave = true; return; }
            dc.tool.Save.Class.save.Invoke(user,entry.OnlyData);
        }
        catch(Exception ex) { LobbySession.StorageFailure(ex); }
    }

    internal static Game GetGame(dc.Hook_Main.orig_getGame orig,dc.Main main,dc.LaunchMode mode)
    {
        if (!PairMode.Enabled) return orig(main,mode);
        var s=PairMode.Current;
        departing.Remove(s);
        if (mode is dc.LaunchMode.LoadSave ? !s.NeedsRestore : !s.ProfileLaunch)
            throw new InvalidOperationException("Pair native launch was not armed");
        var entry=s.Host ? (s.NeedsRestore && atReady.TryGetValue(s,out var earlier) ? earlier :
            new EntrySave(s){ExpectedUser=s.NeedsRestore ? preparedUser?.HashlinkPointer ?? IntPtr.Zero : IntPtr.Zero}) : null;
        atReady.Remove(s);
        entering=entry;
        Game game;
        try { game=orig(main,mode); }
        finally { entering=null; }
        if (game==null || s!=PairMode.Bound || s.NativeLoadFailed ||
            (preparedUser!=null && game.user?.HashlinkPointer!=preparedUser.HashlinkPointer)) throw new InvalidDataException("Pair game was not loaded");
        if (s.ProfileLaunch && s.Revision == null)
        {
            // NewGame's new-User fallback skips DCCM's after-load event. Reset its currentSave
            // before the first replay so an earlier manual slot cannot seed this pair's mods.
            s.Store.StageModded(null);
            foreach (var receiver in ModCore.Events.EventSystem.FindReceivers<ModCore.Events.Interfaces.Game.Save.IOnAfterLoadingSave>())
                if (receiver.GetType().FullName == "ModCore.Modules.SaveManager") receiver.OnAfterLoadingSave(game.user);
        }
        userSession = s; runUser = game.user?.HashlinkPointer ?? IntPtr.Zero;
        completedAtStart = s.Host ? game.user?.userStats?.runsCompleted : null;
        if (s.BindRewardOwner() is int money)
        {
            // An old HEAD can still be the profile that opened the previous run.
            // Outstanding actors travel in receipts. Only this reserve is new.
            game.user!.deathMoney=money;
            game.user.deathCells=0;
            game.user.deathItem=null!;
        }
        // A refused load keeps the record of the last departure, and the notice of the last refusal.
        departureWrite.Wait();
        s.Store.ForgetDeparture();
        LobbySession.ClearStorageNotice();
        s.Store.RebaseRefusal();
        if (s.ProfileLaunch) { s.FinishProfile(); decoded.Remove(s); }
        if (entry!=null)
        {
            entry.Game=game.HashlinkPointer;
            if (s.NeedsRestore) atReady.AddOrUpdate(s,entry);
            else if (entry.User!=IntPtr.Zero) ReplayEntry(entry,game);
        }
        return game;
    }

    internal static dc.User TryLoad(Hook__Save.orig_tryLoad orig)
    {
        if (!PairMode.Enabled) return orig();
        var s=PairMode.Current;
        var profile = s.ProfileLaunch || s.ProfilePreview;
        if (!profile && !s.NeedsRestore) throw new InvalidOperationException("Pair load was not armed");
        s.Store.StageModded(s.Content(PairStore.Modded));
        if (profile && s.Revision==null) return null!;
        decoded.Remove(s);
        var user=orig();
        if (user==null || !decoded.TryGetValue(s,out var load) || load.Revision!=s.Revision || load.User!=user.HashlinkPointer ||
            (!profile && user.mainGame==null && user.mainGameData==null))
            throw new InvalidDataException("Native loader failed to return the armed pair run");
        return user;
    }

    internal static void EndProfilePreview(PairSession session)
    {
        decoded.Remove(session);
        session.EndProfilePreview();
    }

    internal static dc.User ReadSave(Hook__Save.orig_readSave orig,Bytes bytes)
    {
        if (!PairMode.Enabled) return orig(bytes);
        var s=PairMode.Current;
        var record=s.LoadingHero();
        if (!NativeHero.CopyBytes(bytes,PairStore.WorldLimit).AsSpan().SequenceEqual(s.Content(PairStore.World)))
            throw new InvalidDataException("Native bytes differ from armed checkpoint");
        decoded.Remove(s);
        dc.User user;
        NativeHeroBody.ExpectedRefs=record.Fields?.Body.Anchors.Where(a=>a.Kind=="component").ToArray();
        NativeHeroBody.LoadedRefs=NativeHeroBody.ExpectedRefs is { Length:>0 } ? new() : null;
        try
        {
        NativeProjection.Reading=true;
        try { user=orig(bytes) ?? throw new InvalidDataException("Native pair load failed"); }
        finally { NativeProjection.Reading=false; }
        if (s.NativeLoadFailed) throw new InvalidDataException("Pair load was refused");
        if (s.NeedsRestore)
        {
            var data = user.mainGame?.data ?? user.mainGameData ?? throw new InvalidDataException("Missing pair run data");
            s.CheckLoadedRun(data.gameSeed,data.curRunId,data.mainLevel?.ToString());
        }
        if (s.LegacyLoot() is { } loot)
        {
            foreach (var data in new[]{user.mainGame?.data,user.mainGameData})
                if (data != null) { data.legendaryMobBonus=loot.Mob; data.legendaryAltarBonus=loot.Altar; }
        }
        NativeProjection.ApplyProfile(user,record.Profile);
        if (s.ProfileLaunch || s.ProfilePreview)
        {
            // Main.getGame(NewGame) reads the profile too. It must start with the pair's
            // unlocks, never activate the previous run's unhydrated Hero placeholder.
            user.mainGame=null!; user.mainGameData=null!;
        }
        else if (user.mainGameData is { } backup && record.Fields is { } fields)
        {
            NativeHero.ApplyData(fields,backup);
            if (backup.sUser is { } copy) NativeProjection.ApplyProfile(copy,record.Profile);
        }
        if (user.mainGame is { } game)
        {
            if (game.user?.HashlinkPointer != user.HashlinkPointer) throw new InvalidDataException("Wrong native pair User");
            NativeHeroBody.DropBodies(game);
            NativeHero.Hydrate(record,game);
            NativeHeroBody.BindPassivePowers(game);
        }
        if (!s.ProfilePreview) { s.RememberLoadedLootFloor(); PairNativeDrops.Loaded(s,user.mainGame); }
        decoded.Add(s,new(s.Revision!,user.HashlinkPointer,user.mainGame?.HashlinkPointer ?? IntPtr.Zero,
            user.mainGameData?.HashlinkPointer ?? IntPtr.Zero));
        return user;
        }
        finally { NativeHeroBody.ExpectedRefs=null; NativeHeroBody.LoadedRefs=null; }
    }

    internal static void InitHero(dc.en.Hook_Hero.orig_init orig,dc.en.Hero hero)
    {
        PrepareHero(hero);
        orig(hero);
    }

    private static void PrepareHero(dc.en.Hero hero)
    {
        if (PairMode.Enabled && PairMode.Current.NeedsRestore)
        {
            var s=PairMode.Current;
            if (!decoded.TryGetValue(s,out var load) || load.Revision!=s.Revision)
                throw new InvalidDataException("Pair hero initialized before verified read");
            if (load.Game!=IntPtr.Zero) return;
            // User.activateMainGame constructs a Hero from the personalized backup.
            // Its first init is asleep, before wakeup binds the generated floor and team.
            if (hero._level == null)
            {
                if (load.Backup == IntPtr.Zero || load.EntryHero != IntPtr.Zero && load.EntryHero != hero.HashlinkPointer)
                    throw new InvalidDataException("Unbound pair entry hero");
                decoded.AddOrUpdate(s,load with {EntryHero=hero.HashlinkPointer});
                return;
            }
            var game=hero._level.game ?? throw new InvalidDataException("Missing pair game");
            if (load.User != game.user?.HashlinkPointer ||
                game.hero?.HashlinkPointer != hero.HashlinkPointer) throw new InvalidDataException("Unbound pair hero init");
            if (load.EntryHero == IntPtr.Zero) NativeHero.Hydrate(s.LoadingHero(),game);
            else CheckEntry(load,game,hero);
            decoded.AddOrUpdate(s,load with {Game=game.HashlinkPointer});
        }
    }

    private static void CheckEntry(DecodedWorld load,Game game,dc.en.Hero hero)
    {
        // A data-only file regenerates its floor. Keep the newly generated entities,
        // managers and teams. Game's Hero constructor already took the local inventory
        // and blueprints from the verified GameData, including both equipped slots.
        if (load.EntryHero != hero.HashlinkPointer || load.Backup != game.data?.HashlinkPointer ||
            load.User != game.user?.HashlinkPointer || game.hero?.HashlinkPointer != hero.HashlinkPointer ||
            hero._level?.game?.HashlinkPointer != game.HashlinkPointer)
            throw new InvalidDataException("Unbound pair entry hero");
    }

    internal static void RestoreReady(Game game, dc.en.Hero hero)
    {
        var session = PairMode.Current;
        userSession = session; runUser = game.user?.HashlinkPointer ?? IntPtr.Zero;
        if (!session.NeedsRestore) return;
        if (!decoded.TryGetValue(session,out var load) || load.Revision!=session.Revision ||
            load.Game != IntPtr.Zero && load.Game != game.HashlinkPointer ||
            load.User != game.user?.HashlinkPointer) throw new InvalidDataException("Unbound pair world at ready");
        if (load.Game == IntPtr.Zero) CheckEntry(load,game,hero);
        session.CheckLoadedRun(game.data.gameSeed,game.data.curRunId,game.data.mainLevel?.ToString());
        session.RestoreLocal(game.data.gameSeed,game.data.curRunId,
            (id,record) => NativeHero.FinishRestore(id,record,game,hero),
            bank => SharedLootRun.RestoreBank(session,game,bank));
        restored.Remove(session);
        if (load.Game != IntPtr.Zero && hero._level is { } floor)
            restored.Add(session, new(load.Game, RestoredRooms(game, floor), load.Revision));
        decoded.Remove(session);
        LobbySession._log?.Information("[PAIR] restored local checkpoint level={Level:l} role={Role:l}",
            game.data.mainLevel?.ToString(),session.Host ? "host" : "client");
    }
}
