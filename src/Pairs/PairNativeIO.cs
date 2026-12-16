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
    internal static bool OwnsUser(dc.User user) => PairMode.Bound is { } session &&
        !session.NativeLoadFailed && session == userSession && runUser != IntPtr.Zero && user.HashlinkPointer == runUser &&
        Game.Class.ME?.user?.HashlinkPointer == runUser && LobbySession.IsInActualRun();
    private sealed record DecodedWorld(string Revision,IntPtr User,IntPtr Game,IntPtr Backup,IntPtr EntryHero = default);
    private sealed record CheckedLaunch(string Revision,dc.User User);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,CheckedLaunch> checkedLaunch = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,DecodedWorld> decoded = new();
    private sealed record RestoredFloor(IntPtr Game, IntPtr Level, int Uid, string Revision);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,RestoredFloor> restored = new();

    // Both seats verified the same native world bytes. Keep the revision at load time:
    // another checkpoint can advance HEAD before the mob activation finishes.
    internal static string? RestoredCheckpoint(Level? level) =>
        level != null && PairMode.Bound is { NativeLoadFailed: false } pair && restored.TryGetValue(pair, out var floor) &&
        level.HashlinkPointer == floor.Level && level.__uid == floor.Uid && level.game?.HashlinkPointer == floor.Game
            ? floor.Revision : null;
    private sealed record DepartingHero(string World,int Seed,int Run,string Level,HeroRecord Record);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PairSession,DepartingHero> departing = new();

    internal static void CaptureDepartingGuest(dc.User? user)
    {
        if (PairMode.Bound is not { Host:false, CoopId:{ } world } pair || userSession != pair ||
            Game.Class.ME is not { hero:not null, data:{ } data } game || user == null ||
            user.HashlinkPointer != runUser || game.user?.HashlinkPointer != runUser) return;
        var hero = NativeHero.Capture(pair.Players.Local,game);
        departing.AddOrUpdate(pair,new(world,data.gameSeed,data.curRunId,data.mainLevel?.ToString() ?? "",hero));
    }

    internal static void CheckpointBeforeExit(PairSession session, Action write)
    {
        long before = session.Captures;
        write(); // The native save guard can return normally after refusing a write.
        if (session != PairMode.Bound || session.Captures == before)
            throw new IOException("Host checkpoint was not captured before pair exit");
        session.Flush(); // WAITING or its confirmed successor is durable before title teardown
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
            var data = hasRun ? game!.data : null;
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
        if (PairMode.Bound is not { } pair || userSession != pair || pair.CoopId != q.World) return null;
        var game = Game.Class.ME;
        if (q.HasRun)
        {
            if (departing.TryGetValue(pair,out var last) && last.World == q.World && last.Seed == q.Summary.Seed &&
                last.Run == q.Summary.Run && last.Level == q.Summary.Level && !LobbySession.IsInActualRun())
                return last.Record;
            if (game?.hero == null || game.user?.HashlinkPointer != runUser || game.data?.curRunId != q.Summary.Run ||
                game.data.gameSeed != q.Summary.Seed || game.data.mainLevel?.ToString() != q.Summary.Level) return null;
            return NativeHero.Capture(pair.Players.Local, game);
        }
        var user = game?.user ?? dc.Main.Class.ME?.user;
        if (user == null || user.HashlinkPointer != runUser || user.mainGame != null || user.mainGameData != null) return null;
        return HeroRecord.Starter(pair.Players.Local) with { Profile = NativeProjection.Profile(user) };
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

    internal static Game GameHook(dc.Hook_Main.orig_getGame orig,dc.Main main,dc.LaunchMode mode)
    {
        if (!PairMode.Enabled) return orig(main,mode);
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
            if (owner!=null) owner.NativeLoadFailed=true;
            // Main.transition adopts only a returned Game. One that orig built is already a child of
            // Main (libs.Process constructor) and would keep updating under the title.
            try { if (Game.Class.ME is { destroyed:false } built && !ReferenceEquals(built,heldGame)) built.destroy(); }
            catch(Exception) { }
            LoadFailed(ex);
            // Main.transition keeps the loading screen for a null game and nothing retries.
            ReturnAfterFailedLoad();
            return null!;
        }
        finally { preparedUser=null; preparedSession=null; }
    }

    internal static void LoadFailed(Exception ex)
    {
        if (PairMode.Bound is { } s && (s.ProfileLaunch || s.NeedsRestore))
        {
            s.NativeLoadFailed=true;
            decoded.Remove(s);
            checkedLaunch.Remove(s);
            // The refusal was caught. The crash marker is reserved for an interrupted
            // native activation, so reconnect can still select this confirmed head.
            try { s.Store.FinishLoad(); } catch(IOException) { } catch(UnauthorizedAccessException) { }
        }
        LobbySession.StorageFailure(ex,true);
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
    private static void ReturnAfterFailedLoad()
    {
        var owner=PairMode.Bound;
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("pair:failed-load", () => {
            // A session released during the launch leaves no owner; then only a stranded loader exits.
            if (owner!=null ? PairMode.Bound==owner && owner.NativeLoadFailed : dc.Main.Class.ME is { curProcess:null })
                LobbySession.ForceExitToMainMenu();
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
            NativeHero.Hydrate(record,game);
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
            restored.Add(session, new(load.Game, floor.HashlinkPointer, floor.__uid, load.Revision));
        decoded.Remove(session);
        LobbySession._log?.Information("[PAIR] restored local checkpoint level={Level:l} role={Role:l}",
            game.data.mainLevel?.ToString(),session.Host ? "host" : "client");
    }
}
