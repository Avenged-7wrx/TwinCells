using System;
using System.Globalization;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using dc.pr;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.PortableCore;
using HarmonyLib;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using TwinCells.Platform;
using TwinCells.Presence;
using AnimInstance=dc.libs.heaps.slib._AnimManager.AnimInstance;
public sealed partial class CoopSyncFixes
{
    // Enabled by the integrated entry point before any network connection.
    // This module never advances Weapon, changes readiness, or creates a ghost.
    private const string CineAnimTag="CSFCINEANIM1|";
    private const string CineCapability="+csfcine1";
    private static bool CineModuleInitialized;
    private sealed class CineHandshake {public bool WelcomeAccepted;}
    private static readonly ConditionalWeakTable<NetNode,CineHandshake> CineHandshakes=new();
    private sealed class CineVisualAnimation
    {
        public IntPtr Level,Cine;
        public long Expires;
        public int Sender;
        public string RemoteLevel,Animation;
        public int? Queue;
        public bool? Flag;
        public CineFacing Facing;
    }
    private static readonly ConditionalWeakTable<NetNode,List<CineVisualAnimation>> CineVisualQueues=new();
    private static readonly BindingFlags CineInstance=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static Func<string,bool> CineAttackAnim;
    private static Func<bool> CineTransitionActive,CineCreationBlocked;
    private static FieldInfo CineClientsLock,CineTcpClients,CineSteamClients;
    private static Dictionary<string,PropertyInfo> CineOwners;
    private static long CinePresentationFrames,CinePresentationPositions,CinePresentationAnimations,CinePresentationSent,CinePresentationReceived;
    // Alpha2 U9 (PLAN-ALPHA2.md issue 2 step 4 and issue 6 R1). Switches: COOP_SYNC_DISABLE_CINEMATIC_BRANCH,
    // COOP_SYNC_DISABLE_CINEMATIC_HEADS.
    private static bool CineBranchOff,CineHeadsOff,CineBranchApiLooked;
    private static Func<bool> CineBranchActive;
    private static Func<int,string,int,bool,bool> CineBranchHide;
    private static readonly Dictionary<int,bool> CineBranchSkipped=new();
    private static readonly List<GhostKing> CinePresentedGhosts=new();
    private static long CinePresentationBranchSkips,CinePresentationHeads;

    // Bind before installing or advertising any hooks. Only the accessors are cached, never
    // the state of a transition, a Hero, a network session or one of its connections.
    private static bool BindCinePresentation(Type entry,Type node)
    {
        try {
            var attack=entry.GetMethod("IsAttackAnim",Flags).CreateDelegate<Func<string,bool>>();
            var transition=entry.GetProperty("IsRemoteKingTransitionActive",Flags).GetMethod.CreateDelegate<Func<bool>>();
            var blocked=entry.GetProperty("IsRemoteKingCreationBlocked",Flags).GetMethod.CreateDelegate<Func<bool>>();
            var gate=node.GetField("_clientsLock",CineInstance);
            var tcp=node.GetField("_clients",CineInstance);
            var steam=node.GetField("_steamClients",CineInstance);
            if(gate?.FieldType!=typeof(object) || tcp?.FieldType!=typeof(Dictionary<int,NetNode.ClientConnection>) ||
                steam?.FieldType!=typeof(Dictionary<int,NetNode.SteamClientConnection>))return false;
            var owners=new Dictionary<string,PropertyInfo>(StringComparer.Ordinal);
            foreach(var name in new[]{"dc.cine.HealFountain","dc.cine.MeetCollector","dc.cine.MeetCollectorIntern",
                "dc.cine.MeetScribe","dc.cine.MeetBlacksmith","dc.cine.MeetSmallBS","dc.cine.TailorDaughterCine"})
                owners.Add(name,typeof(Game).Assembly.GetType(name,true).GetProperty("hero",CineInstance));
            RuntimeHelpers.RunClassConstructor(typeof(CsfElevatorRemote).TypeHandle);
            RuntimeHelpers.RunClassConstructor(typeof(CineFacing).TypeHandle);
            CineAttackAnim=attack;CineTransitionActive=transition;CineCreationBlocked=blocked;
            CineClientsLock=gate;CineTcpClients=tcp;CineSteamClients=steam;CineOwners=owners;
            return true;
        } catch {return false;}
    }

    private static void InitializeCinematicPresentation(Harmony harmony)
    {
        if(CineModuleInitialized || Disabled("CINEMATIC_PRESENTATION"))return;
        CineBranchOff=Disabled("CINEMATIC_BRANCH");CineHeadsOff=Disabled("CINEMATIC_HEADS");
        if(!BindCinePresentation(typeof(ModEntry),typeof(NetNode)))return;
        if(ModEntry._net?.IsAlive==true)throw new InvalidOperationException("Initialize cinematic capability before connecting peers");
        foreach(var name in new[]{nameof(NetNode.BuildHelloLine),nameof(NetNode.BuildWelcomeLine)})// M1 TARGET (D-M1-23 c, accepted superset: an inline array of constants that the foreach iterates)
            HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),name),postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(AdvertiseCinematicPresentation),HarmonyLib.Priority.Last));// M1 HOOK (migration design 1.4)
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.TryValidateHandshakeLine)),
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(RequireCinematicPresentation),HarmonyLib.Priority.First));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.RejectIncompatiblePeer)),
            postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(ObserveCinematicHandshake)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(ModEntry),nameof(ModEntry.PresentRemotePresence)),
            postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(TickCinematicPresentation)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(ModEntry),nameof(ModEntry.Hook_AnimManager_play)),
            postfix:HookHub.Postfix(typeof(CoopSyncFixes),nameof(SendCinematicAttackAnimation)));
        HookHub.Patch(ModuleId.SyncFixes,harmony,HookHub.Method(typeof(NetNode),nameof(NetNode.HandleLine)),
            prefix:HookHub.Prefix(typeof(CoopSyncFixes),nameof(ReadCinematicAttackAnimation)));
        InitializeCinematicAttackExpiry(harmony);
        InitializeCineVisualManagers(harmony);
        CineModuleInitialized=true;
    }

    private static void AdvertiseCinematicPresentation(ref string __result)
    {if(CineModuleInitialized)__result=__result.TrimEnd('\r','\n')+CineCapability+"\n";}
    private static bool RequireCinematicPresentation(ref string line,out int remoteProtocol,out string remoteBuild,out string failure,ref bool __result)
    {
        remoteProtocol=0;remoteBuild="unknown";failure="";
        if(!CineModuleInitialized)return true;
        var parts=(line??"").TrimEnd('\r','\n').Split('|');
        var build=parts.Length==3?parts[2]:"";var at=build.IndexOf(CineCapability,StringComparison.Ordinal);
        if(at<0 || build.IndexOf(CineCapability,at+CineCapability.Length,StringComparison.Ordinal)>=0 ||
            at+CineCapability.Length<build.Length && build[at+CineCapability.Length]!='+'){
            __result=false;failure="Both players require the cinematic presentation capability";return false;
        }
        // Remove only our exact capability. The elevator validator independently
        // strips +csfelev1 in either order; the integrated base capability then validates normally.
        parts[2]=build.Remove(at,CineCapability.Length);line=string.Join("|",parts);return true;
    }
    private static void ObserveCinematicHandshake(NetNode __instance,string expectedTag,bool __result)
    {
        if(CineModuleInitialized && !__instance.IsHost && expectedTag=="WELCOME" && !__result)
            CineHandshakes.GetValue(__instance,_=>new CineHandshake()).WelcomeAccepted=true;
    }
    private static List<(int Id,object Connection,bool Steam,string Nonce)> CinematicPeers(NetNode net)
    {
        var result=new List<(int,object,bool,string)>();
        CollectCinePeers(net,0,default,ref result);
        return result;
    }

    // Validate the sender and collect the other completed peers under the same lock.
    // A two-player receive needs no peer list. Sender zero requests the full snapshot.
    private static bool CollectCinePeers(NetNode net,int sender,ReadOnlySpan<char> nonce,
        ref List<(int Id,object Connection,bool Steam,string Nonce)> targets)
    {
        if(net==null || RejectedConnections.TryGetValue(net,out _))return false;
        bool accepted=false;
        lock(CineClientsLock.GetValue(net)){
            foreach(var peer in (Dictionary<int,NetNode.ClientConnection>)CineTcpClients.GetValue(net)){
                if(peer.Value?.HandshakeComplete!=true || !HostConnections.TryGetValue(peer.Value,out var context))continue;
                if(peer.Key==sender)accepted|=nonce.SequenceEqual(context.Nonce);
                else (targets??=new()).Add((peer.Key,peer.Value,false,context.Nonce));
            }
            foreach(var peer in (Dictionary<int,NetNode.SteamClientConnection>)CineSteamClients.GetValue(net)){
                if(peer.Value?.HandshakeComplete!=true || !HostConnections.TryGetValue(peer.Value,out var context))continue;
                if(peer.Key==sender)accepted|=nonce.SequenceEqual(context.Nonce);
                else (targets??=new()).Add((peer.Key,peer.Value,true,context.Nonce));
            }
        }
        return accepted;
    }

    private static void SendCinematicPeer(NetNode net,(int Id,object Connection,bool Steam,string Nonce) peer,
        ReadOnlySpan<char> prefix,ReadOnlySpan<char> suffix)
    {
        // Check the same slot, connection and nonce again before addressing the line.
        // Never hold the clients lock over a send or bypass the patched send methods.
        if(RejectedConnections.TryGetValue(net,out _))return;
        lock(CineClientsLock.GetValue(net)){
            if(peer.Steam){
                if(!((Dictionary<int,NetNode.SteamClientConnection>)CineSteamClients.GetValue(net)).TryGetValue(peer.Id,out var steam) ||
                    !ReferenceEquals(steam,peer.Connection) || !steam.HandshakeComplete)return;
            } else if(!((Dictionary<int,NetNode.ClientConnection>)CineTcpClients.GetValue(net)).TryGetValue(peer.Id,out var tcp) ||
                !ReferenceEquals(tcp,peer.Connection) || !tcp.HandshakeComplete)return;
            if(!HostConnections.TryGetValue(peer.Connection,out var current) || current.Nonce!=peer.Nonce)return;
        }
        var line=string.Concat(prefix,peer.Nonce,suffix,"\n");
        if(peer.Steam)_=net.SendLineToSteamClientSafe((NetNode.SteamClientConnection)peer.Connection,line,null);
        else _=net.SendLineToClientSafe((NetNode.ClientConnection)peer.Connection,line);
        CinePresentationSent++;
    }

    private static bool CinematicPresentationContext(out Game game,out Level level)
    {
        game=null;level=null;
        if(ModEntry.me==null)return false;
        game=Game.Class.ME;level=game?.hero?._level;var net=ModEntry._net;
        if(!CineModuleInitialized || net==null || RejectedConnections.TryGetValue(net,out _) || !net.IsAlive || !net.HasRemote || game==null || game.destroyed || level==null || level.destroyed ||
            level.map==null || !level.map.initDone || level.isSubLevel || level.isSecret || game.hero.destroyed || !game.hero.awake || !game.hero.initDone ||
            game.hero.controller?.parent==null || game.hero.cd?.fastCheck==null || game.curCine==null ||
            game.curCine.destroyed || !CineOwners.TryGetValue(game.curCine.GetType().FullName,out var ownerProperty))return false;
        if(!LobbySession.IsInActualRun() || ModEntry.IsLocalPlayerDowned() ||
            ModEntry.me?.HashlinkPointer!=game.hero.HashlinkPointer || level.game?.HashlinkPointer!=game.HashlinkPointer ||
            game.curLevel?.HashlinkPointer!=level.HashlinkPointer || CineRun(net)==null)return false;
        // MobsSynchronization intentionally retains its previous playable level in
        // stable T_* collector/healing rooms. Its mob-world pointer cannot identify
        // the actual interactive scene. Bind presentation to the initialized native
        // Game/Hero/Level and accepted run; packets/ghosts remain independently scoped.
        if(CineTransitionActive() || CineCreationBlocked())return false;
        // Some interactive cinematics expose their owner. Never present through
        // a cinematic owned by a different Hero, or a transition/corpse cinematic.
        if(ownerProperty?.GetValue(game.curCine) is dc.en.Hero owner &&
            owner.HashlinkPointer!=game.hero.HashlinkPointer)return false;
        return true;
    }

    private static GhostKing PresentationGhost(NetNode net,Level level,int remoteId,string remoteLevel)
    {
        if(remoteId<=0 || remoteId==net.id || remoteLevel!=level.map.id.ToString() ||
            ModEntry.IsRemotePlayerDowned(remoteId) || !ModEntry.TryGetClientIndex(net.id,remoteId,out var index) ||
            ModEntry.clientIds[index]!=remoteId)return null;
        var ghost=ModEntry.clients[index];
        return ghost!=null && !ghost.destroyed && ghost.life>0 && ghost._level?.HashlinkPointer==level.HashlinkPointer &&
            ghost.spr!=null && !ghost.spr.destroyed?ghost:null;
    }

    private static bool PlayPresentationSprite(HSprite sprite,string animation,int? queue,bool? flag,bool force)
    {
        if(sprite==null || sprite.destroyed || sprite._animManager==null || string.IsNullOrWhiteSpace(animation) || animation.Length>128 ||
            KingWeaponSupport.IsUnsafeRemoteGhostAnimation(animation))return false;
        var name=animation.AsHaxeString();if(sprite.lib?.groups?.exists(name)!=true)return false;
        bool loop=ModEntry.IsRemoteLoop(animation);
        // A refresh of a loop already on this live sprite needs no restart.
        if(!force && loop && sprite.groupName?.ToString()==animation)return true;
        var visual=GetCineVisualManager(sprite);if(visual==null)return false;
        // A missing timeline can return the unchanged manager. Do not stop or
        // claim an old visual when the requested attack did not start.
        var prior=force ? CineFacing.Front(visual) : IntPtr.Zero;
        var playback=visual.play(name,queue,flag);
        if(playback==null || (force && playback.stack?.length==1 && CineFacing.Front(playback)==prior))return false;
        if(loop)playback.loop(null);
        else playback.stopOnLastFrame(Ref<bool>.Null);
        CinePresentationAnimations++;return true;
    }

    // The local visual owns its facing separately from the ordinary weapon queue. Bind
    // the sender's motion scope at admission and take the initial Dir just before play.
    private struct CineFacing
    {
        internal static readonly CineVisualAnimation[] Held=new CineVisualAnimation[NetNode.MaxClientSlots];
        private static readonly Type State=typeof(NetNode).GetNestedType("RemotePlayerState",BindingFlags.NonPublic);
        private static readonly Func<object,long> World=CsfStubs.Reader<long>(typeof(NetNode),"_positionWorld"),
            Segment=CsfStubs.Reader<long>(State,"PositionSegment"),SlotBase=CsfStubs.Reader<long>(State,"PositionSlotBase");
        private static readonly Func<object,bool> Display=CsfStubs.Reader<bool>(State,"HasDisplayPosition");
        private static readonly Func<object,int> Direction=CsfStubs.Reader<int>(State,"Dir");
        private static readonly Func<object,PositionHistory> History=CsfStubs.Reader<PositionHistory>(State,"History");

        private PositionHistory history;
        private long world,segment,slotBase,cut,sample,bound;
        private IntPtr king,sprite,playback;
        internal int Dir;

        internal static CineFacing Capture(NetNode net,int id,GhostKing ghost)
        {
            var scope=new CineFacing {king=ghost.HashlinkPointer,sprite=ghost.spr.HashlinkPointer};
            lock(CsfElevatorRemote.Sync(net)){
                var actor=CsfElevatorRemote.Remotes(net)[CsfElevatorBoxes.Int(id)];
                if(actor==null)return default;
                scope.history=History(actor);
                scope.world=World(net);scope.segment=Segment(actor);scope.slotBase=SlotBase(actor);
                scope.cut=scope.history.CutRevision;
            }
            return scope;
        }

        // All reads of the mutable feed share the producer lock. No native calls under it.
        private object ActorLocked(NetNode net,CineVisualAnimation visual)
        {
            var actor=CsfElevatorRemote.Remotes(net)[CsfElevatorBoxes.Int(visual.Sender)];
            return actor!=null && CsfElevatorRemote.HasRemote(actor) && Display(actor) &&
                CsfElevatorRemote.LevelId(actor)==visual.RemoteLevel && History(actor)==history &&
                history.CutRevision==cut && World(net)==world && Segment(actor)==segment && SlotBase(actor)==slotBase
                ? actor : null;
        }
        private bool Matches(GhostKing ghost) =>
            history!=null && ghost.HashlinkPointer==king && ghost.spr.HashlinkPointer==sprite;

        internal bool Prepare(NetNode net,CineVisualAnimation visual,GhostKing ghost)
        {
            if(!Matches(ghost))return false;
            lock(CsfElevatorRemote.Sync(net)){
                var actor=ActorLocked(net,visual);
                if(actor==null)return false;
                Dir=Direction(actor);
                sample=history.LatestSampleTime;
                bound=net.MotionNow();
                return true;
            }
        }

        internal bool Hold(NetNode net,CineVisualAnimation visual,GhostKing ghost,long now,ref int cursorDir)
        {
            if(!Matches(ghost))return false;
            // A frozen lease keeps the instance in front without ever advancing it. In any
            // case one swing lasts a second at most, like a pose the ordinary presenter latches.
            bool playing=playback!=IntPtr.Zero && playback==Front(ghost.spr._animManager) &&
                now-bound<=System.Diagnostics.Stopwatch.Frequency &&
                !(CineVisualBySprite.TryGetValue(sprite,out var lease) && lease.Frozen);
            lock(CsfElevatorRemote.Sync(net)){
                var actor=ActorLocked(net,visual);
                if(actor==null)return false;
                // The attack visual can beat its turn POS by a frame. Correct the
                // same live swing once the turn arrives, without extending the window.
                int latest=Direction(actor);
                if(playing && latest!=Dir && history.InAttackTurnWindow(bound)){
                    Dir=latest;
                    sample=history.LatestSampleTime;
                }
                if(playing || !history.CursorReached(now,sample))return true;
                // Placement may have landed at a solid after the snapshot's preview.
                cursorDir=history.PreviewDir(now,latest);
            }
            return false;
        }

        // _update drives stack[0]. A queued append behind it has not started yet.
        // stopOnLastFrame leaves the sprite group visible after the stack is cleared.
        internal static IntPtr Front(AnimManager manager)
        {
            var stack=manager?.stack;
            return stack!=null && stack.length>0 && stack.getDyn(0) is AnimInstance instance
                ? instance.HashlinkPointer : IntPtr.Zero;
        }

        internal bool Started(HSprite body)
        {
            var manager=body._animManager;
            if(manager?.stack?.length!=1)return false;
            playback=Front(manager);
            return playback!=IntPtr.Zero;
        }

        internal static void RetireMissing(int presented)
        {
            for(int slot=0;slot<Held.Length;slot++){
                if(Held[slot]==null || (presented & (1<<slot))!=0)continue;
                Held[slot]=null;
                ModEntry.InvalidatePresentedDir(slot);
            }
        }
    }

    private static void TickCinematicPresentation(ref bool __result)
    {
        try {
            if(__result || !CinematicPresentationContext(out var game,out var level)){
                CineFacing.RetireMissing(0);
                if(ModEntry._net!=null)CineVisualQueues.Remove(ModEntry._net);CineBranchSkipped.Clear();return;
            }
            __result=true;
            CinePresentationFrames++;var net=ModEntry._net;CinePresentedGhosts.Clear();
            long drawTime=ModEntry.FrameTicks??net.MotionNow();
            int presented=0;
            if(net.TryConsumeRemoteSnapshot(out var snapshots)){
            try {foreach(var remote in snapshots){
                // A partner in a sub-level or secret room of this map is not presented here (issue 2).
                if(CinematicRemoteInOtherBranch(level,remote.Id,remote.RoomLevelId,remote.RoomId,remote.HasRoom))continue;
                var ghost=PresentationGhost(net,level,remote.Id,remote.LevelId);
                if(ghost==null || !double.IsFinite(remote.X) || !double.IsFinite(remote.Y))continue;
                if(!ModEntry.TryGetClientIndex(net.id,remote.Id,out var slot))continue;
                ghost.setPosPixel(remote.X,remote.Y);
                ModEntry.PlaceRemoteSprite(net,remote.Id,ghost,drawTime,remote.X,remote.Y,0,true);
                var held=CineFacing.Held[slot];
                int cursorDir=remote.Dir;
                bool keep=held!=null && held.Sender==remote.Id && held.Level==level.HashlinkPointer &&
                    held.Cine==game.curCine.HashlinkPointer && held.RemoteLevel==remote.LevelId &&
                    held.Facing.Hold(net,held,ghost,drawTime,ref cursorDir);
                ghost.dir=keep ? held.Facing.Dir : cursorDir;
                CinePresentationPositions++;
                if(remote.HasAnim && PlayPresentationSprite(ghost.spr,remote.Anim,remote.AnimQueue,remote.AnimG,false)){
                    net.AckAnimation(remote.Id);
                    // A body change can replace the swing on this very draw.
                    if(keep && !held.Facing.Hold(net,held,ghost,drawTime,ref cursorDir)){
                        keep=false;
                        ghost.dir=cursorDir;
                    }
                }
                if(keep)presented|=1<<slot;
                if(remote.HasHeadAnim && PlayPresentationSprite(ghost.head?.customHeadSpr,remote.HeadAnim,null,null,false))
                    net.AckHeadAnimation(remote.Id,remote.HeadAnim);
                CinePresentedGhosts.Add(ghost);
            }}finally {NetNode.ReleaseConsumedList(snapshots);}
            }
            CineFacing.RetireMissing(presented);
            if(ModEntry.ProbeCinematicHeads)PresentCinematicHeads(game);
            // Ordered HandleLine callbacks run in the frame's network pump.
            // Apply fresh attack visuals after snapshot locomotion, so an older
            // pending idle ANIM cannot erase a newly arrived swing in this frame.
            if(CineVisualQueues.TryGetValue(net,out var events)){
                try {foreach(var visual in events){
                    if(visual.Level!=level.HashlinkPointer || visual.Cine!=game.curCine.HashlinkPointer || visual.Expires<Environment.TickCount64)continue;
                    if(CineBranchSkipped.TryGetValue(visual.Sender,out var otherBranch) && otherBranch)continue;
                    var ghost=PresentationGhost(net,level,visual.Sender,visual.RemoteLevel);
                    if(ghost==null || !ModEntry.TryGetClientIndex(net.id,visual.Sender,out var slot) ||
                        !visual.Facing.Prepare(net,visual,ghost))continue;
                    // The ordinary presenter runs before this postfix on the return frame.
                    // Invalidate now, and keep the previous facing if the visual declines.
                    ModEntry.InvalidatePresentedDir(slot);
                    int previous=ghost.dir;
                    bool played=false;
                    try {
                        ghost.dir=visual.Facing.Dir;
                        played=PlayPresentationSprite(ghost.spr,visual.Animation,visual.Queue,visual.Flag,true) &&
                            visual.Facing.Started(ghost.spr);
                        if(played)CineFacing.Held[slot]=visual;
                    } finally {if(!played)ghost.dir=previous;}
                }}finally {events.Clear();}
            }
        } catch(Exception error){Serilog.Log.Warning(error,"[CoopSyncFixes] Cinematic presentation frame skipped");}
    }

    // Issue 2 (PLAN-ALPHA2.md step 4): a sub-level shares LevelMap.id with its parent, so the level test of PresentationGhost
    // alone would move the partner to sub-level coordinates inside this map. With CoopBranchVisibilityFix present and active
    // its decision is used (same 0.4 s rule as the base path; when it hides, the base's own walkOut/dispose runs, as
    // ReceiveGhostCoords would run it). Without it: this presenter runs only on a main map (CinematicPresentationContext), whose
    // ROOM token is 0 for every peer version, so a partner whose ROOM marker for this level is non-zero is not presented.
    private static bool CinematicRemoteInOtherBranch(Level level,int remoteId,string roomLevel,int? roomId,bool hasRoom)
    {
        if(CineBranchOff)return false;
        bool skip;
        BindCinematicBranchApi();
        if(CineBranchHide!=null && CineBranchActive())skip=CineBranchHide(remoteId,roomLevel,roomId??-1,hasRoom);
        else skip=hasRoom && roomId.HasValue && roomId.Value!=0 && roomLevel==level.map.id.ToString();
        CineBranchSkipped[remoteId]=skip;
        if(skip)CinePresentationBranchSkips++;
        return skip;
    }
    private static void BindCinematicBranchApi()
    {
        if(CineBranchApiLooked)return;
        CineBranchApiLooked=true;
        try {
            // M1 FIND (migration design 2.3 X5): the AppDomain scan for the global type CoopBranchVisibilityApi found exactly one, part
            // 23's, which is a type of this assembly now; its two members are read typed. No module-state gate, as in Alpha2
            // (the scan bound the type whatever part 23's state; CoopBranchVisibilityApi.Active is false unless part 23 is
            // installed, on and not tripped, so the "ROOM marker only" path of CinematicRemoteInOtherBranch still applies).
            //
            // The reflective PresentationHide(int,string,int,bool) and Active lookups and their bool return checks are the
            // compile-time signatures of the two typed members below.
            {
                CineBranchHide=CoopBranchVisibilityApi.PresentationHide;
                CineBranchActive=()=>CoopBranchVisibilityApi.Active;
            }
            Serilog.Log.Information("[CoopSyncFixes] Cinematic presenter room check uses {Source}",CineBranchHide!=null?"CoopBranchVisibilityFix":"the ROOM marker only");
        } catch(Exception error){CineBranchHide=null;CineBranchActive=null;Serilog.Log.Warning(error,"[CoopSyncFixes] Cinematic presenter room check uses the ROOM marker only");}
    }
    // Issue 6 R1: during an admitted presentation the base mod's hero tick, and with it UpdateGhostHeads, is gated off by
    // Game.curCine, so the presented partner's head froze at a stale offset while his body moved. Only Kinghead.updateHeadFx
    // runs here, on the head the base mod built for that avatar (never ModEntry.UpdateGhostHeads: it can rebuild heads in the
    // middle of a scene). Kinghead swaps the local hero's lastHeadPos and visible and restores them in a finally
    // (Kinghead.cs:281-314); both are checked after every call, restored if changed, and the head path then stops.
    private static void PresentCinematicHeads(Game game)
    {
        if(CineHeadsOff || CinePresentedGhosts.Count==0)return;
        var hero=game.hero;
        foreach(var ghost in CinePresentedGhosts){
            var head=PresentedHead(ghost);if(head==null)continue;
            bool visible=hero.visible;var last=hero.lastHeadPos;var lastPointer=last?.HashlinkPointer??IntPtr.Zero;
            try {head.updateHeadFx(game.ftime);CinePresentationHeads++;}
            catch(Exception error){CineHeadsOff=true;Serilog.Log.Warning(error,"[CoopSyncFixes] Cinematic partner head update switched off for this session");return;}
            if(hero.visible!=visible || (hero.lastHeadPos?.HashlinkPointer??IntPtr.Zero)!=lastPointer){
                hero.visible=visible;hero.lastHeadPos=last;CineHeadsOff=true;
                Serilog.Log.Warning("[CoopSyncFixes] Cinematic partner head update changed the local hero; restored and switched off for this session");return;
            }
        }
    }
    private static DeadCellsMultiplayerMod.KingHead.Kinghead PresentedHead(GhostKing ghost)
    {
        var clients=ModEntry.clients;var heads=ModEntry.clientHeads;
        for(int i=0;i<clients.Length && i<heads.Length;i++)
            if(clients[i]!=null && clients[i].HashlinkPointer==ghost.HashlinkPointer && heads[i]!=null && heads[i].HashlinkPointer!=IntPtr.Zero)return heads[i];
        return null;
    }

    private static object CineRun(NetNode net)=>net.IsHost?RunLaunchCoordinator.GetCurrentHostDescriptor():RunLaunchCoordinator.GetCurrentRemoteDescriptor();
    // The existing visual lease helper also calls this for its three descriptor fields.
    private static object CineProperty(object value,string name)=>value is RunLaunchDescriptor run?name switch {
        "SessionId"=>run.SessionId,"RunId"=>run.RunId,"Sequence"=>run.Sequence,_=>null
    }:null;
    private static string CineEncode(string value)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static void SendCinematicAttackAnimation(AnimManager self,dc.String plays,int? queueAnim,bool? g)
    {
        try {
            var net=ModEntry._net;var hero=Game.Class.ME?.hero;
            if(!CineModuleInitialized || net==null || RejectedConnections.TryGetValue(net,out _) || !net.IsAlive || !net.HasRemote || hero==null || hero.destroyed || hero.life<=0 ||
                hero.spr?._animManager?.HashlinkPointer!=self?.HashlinkPointer)return;
            var animation=plays?.ToString();
            if(string.IsNullOrEmpty(animation) || animation.Length>128 || !CineAttackAnim(animation) ||
                ModEntry.IsLocalPlayerDowned() || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsUnsafeRemoteGhostAnimation(animation))return;
            var run=(RunLaunchDescriptor)CineRun(net);if(run==null || hero._level?.map==null)return;
            var prefix=CineAnimTag+net.id+"|";
            var suffix="|"+run.SessionId.ToString("N")+"|"+
                run.RunId.ToString(CultureInfo.InvariantCulture)+"|"+run.Sequence.ToString(CultureInfo.InvariantCulture)+"|"+
                CineEncode(hero._level.map.id.ToString())+"|"+CineEncode(animation)+"|"+
                (queueAnim?.ToString(CultureInfo.InvariantCulture)??"-")+"|"+(g.HasValue?(g.Value?"1":"0"):"-");
            if(net.IsHost){foreach(var peer in CinematicPeers(net))SendCinematicPeer(net,peer,prefix,suffix);}
            else if(CineHandshakes.TryGetValue(net,out var handshake) && handshake.WelcomeAccepted && ClientConnections.TryGetValue(net,out var context)){
                _=net.SendLineSafe(prefix+context.Nonce+suffix+"\n");CinePresentationSent++;
            }
        } catch(Exception error){Serilog.Log.Warning(error,"[CoopSyncFixes] Cinematic attack animation skipped");}
    }

    // Keep the receipt count exact without constructing text outside a scene. Up to 128
    // UTF-8 bytes always fit 128 UTF-16 units. Only longer fields need a character count.
    private static bool ValidUnpresentedCineText(ReadOnlySpan<char> encoded)
    {
        if(!System.Buffers.Text.Base64.IsValid(encoded,out var bytes) || bytes<1 || bytes>384)return false;
        if(bytes<=128)return true;
        Span<byte> data=stackalloc byte[384];
        return Convert.TryFromBase64Chars(encoded,data,out var written) && Encoding.UTF8.GetCharCount(data[..written])<=128;
    }

    private static bool ReadCinematicAttackAnimation(NetNode __instance,string line,int? senderId,ref string forwardLine,ref bool __result)
    {
        if(line?.StartsWith(CineAnimTag,StringComparison.Ordinal)!=true)return true;
        __result=true;forwardLine=null;
        // An earlier prefix may consume extension lines before the common join
        // guard runs. Preserve its terminal rejection here as well.
        if(RejectedConnections.TryGetValue(__instance,out _)){__result=false;return false;}
        try {
            if(!CineModuleInitialized || !ReferenceEquals(__instance,ModEntry._net) || !__instance.IsAlive || line.Length>2048)return false;
            var text=line.AsSpan().TrimEnd("\r\n");
            Span<Range> parts=stackalloc Range[11]; // An eleventh range rejects trailing fields.
            if(text.Split(parts,'|')!=10 || !int.TryParse(text[parts[1]],NumberStyles.None,CultureInfo.InvariantCulture,out var id) || id<=0 || id==__instance.id ||
                __instance.IsHost && (!senderId.HasValue || senderId.Value!=id) ||
                !Guid.TryParseExact(text[parts[2]],"N",out _) || !Guid.TryParseExact(text[parts[3]],"N",out var session) ||
                !long.TryParse(text[parts[4]],NumberStyles.None,CultureInfo.InvariantCulture,out var runId) ||
                !int.TryParse(text[parts[5]],NumberStyles.None,CultureInfo.InvariantCulture,out var sequence))return false;
            List<(int Id,object Connection,bool Steam,string Nonce)> targets=null;
            if(__instance.IsHost){
                if(!CollectCinePeers(__instance,id,text[parts[2]],ref targets))return false;
            } else if(!CineHandshakes.TryGetValue(__instance,out var handshake) || !handshake.WelcomeAccepted ||
                !ClientConnections.TryGetValue(__instance,out var context) || !text[parts[2]].SequenceEqual(context.Nonce))return false;
            // Local eligibility must never suppress a relay, even if a native context read faults.
            Game game=null;Level level=null;
            bool present=targets==null && CinematicPresentationContext(out game,out level);
            var run=(RunLaunchDescriptor)CineRun(__instance);
            if(run==null || session!=run.SessionId || runId!=run.RunId || sequence!=run.Sequence)return false;
            int? queue=null;bool? flag=null;
            if(!text[parts[8]].SequenceEqual("-")){if(!int.TryParse(text[parts[8]],NumberStyles.Integer,CultureInfo.InvariantCulture,out var parsed))return false;queue=parsed;}
            if(!text[parts[9]].SequenceEqual("-")){if(!text[parts[9]].SequenceEqual("0") && !text[parts[9]].SequenceEqual("1"))return false;flag=text[parts[9]].SequenceEqual("1");}
            if(!present && targets==null){
                if(ValidUnpresentedCineText(text[parts[6]]) && ValidUnpresentedCineText(text[parts[7]]))CinePresentationReceived++;
                return false;
            }
            var remoteLevel=Encoding.UTF8.GetString(Convert.FromBase64String(text[parts[6]].ToString()));
            var animation=Encoding.UTF8.GetString(Convert.FromBase64String(text[parts[7]].ToString()));
            if(remoteLevel.Length<1 || remoteLevel.Length>128 || animation.Length<1 || animation.Length>128)return false;
            if(targets!=null)foreach(var peer in targets)SendCinematicPeer(__instance,peer,text[..parts[2].Start],text[parts[2].End..]);
            CinePresentationReceived++;
            if(present || CinematicPresentationContext(out game,out level)){
                var ghost=PresentationGhost(__instance,level,id,remoteLevel);
                if(ghost!=null){
                    var events=CineVisualQueues.GetValue(__instance,_=>new List<CineVisualAnimation>());
                    if(events.Count>=64)events.RemoveAt(0);
                    events.Add(new CineVisualAnimation {Level=level.HashlinkPointer,Cine=game.curCine.HashlinkPointer,
                        Expires=Environment.TickCount64+250,Sender=id,RemoteLevel=remoteLevel,Animation=animation,Queue=queue,Flag=flag,
                        Facing=CineFacing.Capture(__instance,id,ghost)});
                }
            }
        } catch(Exception error){Serilog.Log.Warning(error,"[CoopSyncFixes] Cinematic animation message rejected");}
        return false;
    }
}
