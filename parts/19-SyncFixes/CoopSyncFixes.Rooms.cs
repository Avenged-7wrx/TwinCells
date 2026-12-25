using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod;
using Serilog;
using TwinCells.Network;
using CoopDifficultyHooks=TwinCells.Difficulty.CoopDifficultyHooks;
using LevelMap=dc.level.LevelMap;
using MS=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using CombatRules=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.CombatRules;
using CombatRecord=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.CombatRecord;

// Who owns the enemies of a room (docs/design/combat-authority.md, "Players in different rooms"). The host owns his own room. A
// guest whose host is announced in another room of the floor owns the ordinary enemies and elites of the room he stands in. That
// is the verdict of HostInOtherRoom, which the join, the lifts and the loot use too. Silence never changes an owner.
//   CSFROOM|connection|run|restart|level|token|kind|rows
//   ?  guest to host: I am alone in this room. What has happened to its enemies since we were here together?
//   = and .  the host's answer. The dot ends it, also when there is nothing to say
//   +  guest to host: what became of the enemies here. A death goes out at once, the rest when the host comes or the guest leaves
//   row: birth,life,max life,home x,home y,nth,x,y,type   life 0 = dead
// Both PCs build the same enemies, so the cell where one was built names it, with its number among those of its kind there.
// The host's birth id does the same as soon as the two have met. The host changes his copies at once, also in a hidden room,
// because his world is the one that is saved.
public sealed partial class CoopSyncFixes
{
    private const string RoomTag="CSFROOM|";
    // The answer needs one trip. A host whose game stands still must not keep the enemies frozen for long. The guest's fight can
    // build an enemy some time after his turn: a statue of the castle needs half a second and more to break.
    private const int RoomWaitMs=500,RoomAskMs=1000,RoomLateMs=5000,RoomLineChars=7600,RoomRowLimit=2048;
    private const double RoomReachPx=60,RoomMovedPx=24;

    private sealed class RoomMob
    {
        public Mob Native;public int Uid,BirthId;public string Type;public double X,Y;
        // Its number among those of its kind that were built in this cell, from 1. Below zero: the room had run before this PC
        // looked at it for the first time, so the place is only near. Zero: born later, and only its birth id names it.
        public int Nth;
        // What the partner calls it, if one of the two knows only a near place. He repeats his rows.
        public double PartnerX,PartnerY;public int PartnerNth;
        // The host has no such enemy: it was born in the guest's own fight.
        public bool Own;
        // Dead: this guest has killed it alone, or the partner has said so. Gone: it had left this PC before the guest took over.
        public bool Dead,Gone;
        // Has the health of the co-op difficulty from this PC. Every other enemy has it from the host.
        public bool Scaled;
        // The maximum that the host has named last. The guest's fight can have changed the enemy's own one since.
        public int HostMax;
        public double StartX,StartY;
    }
    private sealed class RoomRoster
    {
        // Played: the guest has been alone here. ToldUntil: he has just said where he leaves the enemies, and no manifest has come since.
        public LevelMap Map;public bool Played;public long ToldUntil,LateUntil;
        public readonly Dictionary<IntPtr,RoomMob> Mobs=new();
        // Host: killed by the guest in a room that the host has not entered yet, so no manifest names them.
        public readonly List<RoomRow> Unseen=new();
    }
    private readonly record struct RoomRow(int Birth,int Life,int MaxLife,double HomeX,double HomeY,int Nth,double X,double Y,string Type);
    // The guest's turn as the owner of one room, from the moment he knows that the host is elsewhere.
    private sealed class RoomTurn
    {
        public Level Level;public long Since,NextAsk;public bool Answered,HostMarkedAway,SameSeed;
        public readonly List<RoomRow> Heard=new();
    }
    // By native map, for the rooms of the current floor in the session of RoomsNet. Game thread only.
    private static Dictionary<IntPtr,RoomRoster> Rooms=new();
    private static NetNode RoomsNet;
    private static long NextRoomSweep;
    private static RoomTurn Turn;
    private static bool RoomsReady;

    private static void InitializeRooms()
    {
        if(!WireCoreReady || Disabled("HISTORY"))return;
        MS.RoomCreated=RoomCreated;
        MS.OwnedDeath=SayOwnedDeath;
        MS.FirstOwnUpdate=MeetOwnBirth;
        MS.Departed=ObserveDeparture;
        RoomsReady=true;
        Extensions113.MarkReady(Extension113.Rooms1);
    }

    // ---- the enemies of a floor ----

    // Every room of a floor is built before the hero stands in the first one. Both PCs see the same enemies in the same places then.
    private static void RoomCreated(Level level)
    {
        if(ModEntry._net is not {IsAlive:true} net || !MS.MobSyncActive)return;
        try
        {
            UseRooms(net);
            EnrollRoom(level,own:false,built:true);
        }
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] The enemies of a new room were not recorded");}
    }
    private static void EnterRoom(Level level)
    {
        try
        {
            UseRooms(ModEntry._net);
            KeepFloor(level);
            var room=MS.MobSyncActive?EnrollRoom(level,own:false):null;
            MS.RestoreOwnPlans(level);
            // He comes back to a room that he has left. The host may have fought there since, so only his places count.
            if(room!=null)room.ToldUntil=0;
            MS.LateBirth=room is {Played:true}?BornLate:null;
        }
        catch(Exception error){StopRooms(error);}
    }
    // The old rule needs nothing from this file: the host owns every enemy.
    private static void StopRooms(Exception error)
    {
        RoomsReady=false;Turn=null;
        MS.EndOwnedRoom();MS.ForgetGuestOnly();MS.LateBirth=null;
        Extensions113.Withdraw(Extension113.Rooms1);
        Log.Warning(error,"[CoopSyncFixes] The guest no longer owns the enemies of a room without the host");
    }
    private static void UseRooms(NetNode net)
    {
        if(ReferenceEquals(net,RoomsNet))return;
        ForgetRooms();
        RoomsNet=net;
    }
    private static void ForgetRooms()
    {
        Rooms.Clear();RoomsNet=null;
        MS.ForgetGuestOnly();MS.LateBirth=null;
    }
    private static void KeepFloor(Level here)
    {
        if(here.game?.subLevels is not {} floor)return;
        var maps=new HashSet<IntPtr>();bool found=false;
        for(int i=0;i<floor.length;i++)
            if(floor.getDyn(i) is Level {map:{} map} room){maps.Add(map.HashlinkPointer);found|=room.HashlinkPointer==here.HashlinkPointer;}
        if(!found)return;
        bool left=false;
        foreach(var map in Rooms.Keys)if(!maps.Contains(map))left|=Rooms.Remove(map);
        if(left)MS.ForgetGuestOnly();
        // A Continue restores the rooms without building them. The others have not run yet, so nothing has moved in them.
        for(int i=0;i<floor.length;i++)
            if(floor.getDyn(i) is Level {map:{} map} room && room.HashlinkPointer!=here.HashlinkPointer && !Rooms.ContainsKey(map.HashlinkPointer))RoomCreated(room);
    }
    private static RoomRoster EnrollRoom(Level level,bool own,bool built=false)
    {
        if(level?.map is not {} map || level.entities is not {} entities)return null;
        bool first=!Rooms.TryGetValue(map.HashlinkPointer,out var room);
        if(first)
        {
            if(Rooms.Count>=256)Rooms.Clear();
            Rooms.Add(map.HashlinkPointer,room=new RoomRoster {Map=map});
        }
        for(int i=0;i<entities.length;i++)
        {
            if(entities.getDyn(i) is not Mob mob || !MS.IsSyncMob(mob) || !CombatRules.Shared(mob))continue;
            if(room.Mobs.TryGetValue(mob.HashlinkPointer,out var known) && known.Uid==mob.__uid)continue;
            if(room.Mobs.Count>=8192)break;
            // A shop's mimic that this guest has woken beside the host is his already.
            var entry=new RoomMob {Native=mob,Uid=mob.__uid,Type=MS.TypeSignature(mob),X=MS.WorldX(mob),Y=MS.WorldY(mob),Own=own||MS.GuestOwns(mob),Nth=built?1:first?-1:0};
            // The init of a sewer tentacle (#20930) takes it to a cell of its platform that each PC rolls for itself (#20954).
            if(built && mob is dc.en.mob.SewerTtcl && MS.PlannedCell(mob) is {} cell){entry.X=(cell.X+.5)*MS.PixelsPerCase;entry.Y=(cell.Y+1)*MS.PixelsPerCase;}
            if(built)foreach(var other in room.Mobs.Values)if(other.Nth>0 && other.Type==entry.Type && SameCell(other.X,other.Y,entry.X,entry.Y))entry.Nth++;
            room.Mobs[mob.HashlinkPointer]=entry;
        }
        return room;
    }
    private static double SquaredDistance(double x,double y,double otherX,double otherY){double dx=x-otherX,dy=y-otherY;return dx*dx+dy*dy;}
    // Entity's constructor (#963) asks setPosCase (#859) for a random place in the middle of the cell, and each PC rolls its own one.
    // Only the cell is the same on both. A row has two decimals, and after a Continue an enemy can stand right at the edge of its cell.
    private static bool SameCell(double x,double y,double otherX,double otherY)=>CellOf(x)==CellOf(otherX) && CellOf(y)==CellOf(otherY);
    private static double CellOf(double px)=>Math.Floor(Math.Round(px,2)/MS.PixelsPerCase);
    private static bool SamePlace(double x,double y,double otherX,double otherY)=>SquaredDistance(x,y,otherX,otherY)<1;
    private static bool RoomMobAlive(RoomMob mob)
    {
        try{return mob.Native.__uid==mob.Uid && mob.Native.life>0 && !MS.DeathCompleted(mob.Native);}
        catch{return false;} // a released proxy
    }
    private static RoomMob FindRoomMob(Mob mob)=>mob._level?.map is {} map && Rooms.TryGetValue(map.HashlinkPointer,out var room) &&
        room.Mobs.TryGetValue(mob.HashlinkPointer,out var known) && known.Uid==mob.__uid?known:null;
    // The birth place of an enemy for the host's manifest. The guest's copy may have walked away from it, the place has not.
    private static (double X,double Y,int Nth) RoomHome(Mob mob)=>FindRoomMob(mob) is {} known?(known.X,known.Y,known.Nth):
        ((double)Invoke("GetWorldX",mob),(double)Invoke("GetWorldY",mob),RoomsReady && CombatRules.Shared(mob)?0:1);

    // The birth ids that both PCs know by now.
    private static void IdentifyRoom(NetNode net,RoomRoster room)
    {
        lock(Gate)
        {
            if(net.IsHost)
            {
                if(HostHistory(net,room.Map) is {} history)foreach(var birth in history.Births.Values)Identify(birth,birth.Birth.BirthId);
            }
            else
            {
                if(ClientBirths.TryGetValue(net,out var store) && store.Maps.TryGetValue(room.Map.HashlinkPointer,out var map))
                    foreach(var birth in map.Births)Identify(birth.Value,birth.Key);
                // A later birth that the host has only announced by MOBREG. Its first id is its birth id.
                foreach(var mob in room.Mobs.Values)
                    if(mob.BirthId==0 && CsfMobs.MobToId.TryGetValue(mob.Native,out var id) && id>0)Name(mob,id);
            }
        }
        void Identify(NativeBirth birth,int id)
        {if(birth.Native is {} native && room.Mobs.TryGetValue(native.HashlinkPointer,out var mob) && mob.Uid==birth.Uid)Name(mob,id);}
        // Ids only grow. A host who has lost his history gives a second one, and the guest's history can still hold the first.
        static void Name(RoomMob mob,int id){mob.BirthId=Math.Max(mob.BirthId,id);mob.Own=false;}
    }
    // The guest walks out, and the registry of the room ends with its ids. An enemy that the host has only announced by MOBREG has no other
    // name that both know, and the guest can come back alone.
    private static void KeepRoomNames(Level left)
    {
        if(!RoomsReady || left==null || ModEntry._net is not {IsHost:false} net || !ReferenceEquals(net,RoomsNet))return;
        try{if(OnThisFloor(left) && EnrollRoom(left,own:false) is {} room)IdentifyRoom(net,room);}
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] The ids of the enemies in a room were not kept");}
    }
    private static MapHistory HostHistory(NetNode net,LevelMap map)=>HostManifests.TryGetValue(net,out var store) &&
        store.RunKey==DeathRunText(CsfRun.HostDescriptor()) && store.Maps.TryGetValue(map.HashlinkPointer,out var history) && history.Manifest!=null?history:null;

    // The enemy that the partner's row means. Its birth id names it, or its place and number. A host who has lost his birth history
    // gives new ids, and the place still holds. Two PCs never guess across seeds.
    private static RoomMob MatchRoomMob(RoomRoster room,in RoomRow row,bool sameSeed)
    {
        if(row.Birth>0)foreach(var mob in room.Mobs.Values)if(mob.BirthId==row.Birth)return mob;
        if(!sameSeed || row.Nth==0)return null;
        RoomMob best=null;double limit=RoomReachPx*RoomReachPx;
        foreach(var mob in room.Mobs.Values)
        {
            if(mob.Own || mob.Nth==0 || mob.Type!=row.Type)continue;
            if(row.Nth>0 && mob.Nth==row.Nth && SameCell(mob.X,mob.Y,row.HomeX,row.HomeY) ||
                mob.PartnerNth==row.Nth && SamePlace(mob.PartnerX,mob.PartnerY,row.HomeX,row.HomeY))return mob;
            // The nearest one will do for the partner's first word about an enemy whose place one of the two does not know exactly,
            // dead or alive. This happens in the room in which a Continue starts.
            if(row.Nth>0 && mob.Nth>0 || mob.PartnerNth!=0 || row.Birth>0 && mob.BirthId!=0)continue;
            double distance=SquaredDistance(mob.X,mob.Y,row.HomeX,row.HomeY);
            if(distance<limit){best=mob;limit=distance;}
        }
        if(best!=null){best.PartnerX=row.HomeX;best.PartnerY=row.HomeY;best.PartnerNth=row.Nth;}
        return best;
    }

    // ---- the guest ----

    // The room that the guest plays alone, or null. The host is announced in another room of this floor, and he can take the kills.
    private static Level GuestAlone(NetNode net)
    {
        if(!RoomsReady || net==null || net.IsHost || !net.IsAlive || net.RestartPending || net.RestartBarrierPending || !MS.MobSyncActive ||
            !WorldJoins.TryGetValue(net,out var join) || !CsfMobLive.LevelIdentityReady())return null;
        var level=CsfMobLive.CurrentLevel();
        return level!=null && level.HashlinkPointer==join.LocalPointer && HostInOtherRoom(net,join) &&
            net.PeerSupports(1,Extension113.Rooms1)?level:null;
    }
    private static void TickRooms(NetNode net)
    {
        try
        {
            TickRoomTurn(net);
            SweepRooms(net);
        }
        catch(Exception error){StopRooms(error);}
    }
    // The rosters hold native enemies and maps. Nothing of a floor may stay when its session or its game is over.
    private static void SweepRooms(NetNode net)
    {
        if(Rooms.Count==0)return;
        var now=Environment.TickCount64;
        if(ReferenceEquals(net,RoomsNet) && now<NextRoomSweep)return;
        NextRoomSweep=now+1000;
        if(!ReferenceEquals(net,RoomsNet) || Game.Class.ME==null)ForgetRooms();
    }
    private static void TickRoomTurn(NetNode net)
    {
        var level=GuestAlone(net);
        if(level==null){LeaveRoom();return;}
        var now=Environment.TickCount64;var turn=Turn;
        if(turn==null || turn.Level.HashlinkPointer!=level.HashlinkPointer)
        {
            LeaveRoom();
            Turn=turn=new RoomTurn {Level=level,Since=now,SameSeed=true};
            // What is born from now on is born on this PC only: nothing moves in the host's copy of the room.
            EnrollRoom(level,own:false);
        }
        if(!turn.Answered && now>=turn.NextAsk)
        {
            turn.NextAsk=now+RoomAskMs;
            SendRoomRows(net,null,level,'?',Array.Empty<RoomRow>());
        }
        if(!MS.OwnsRoom)
        {
            if(turn.Answered || now-turn.Since>=RoomWaitMs)TakeRoom(net,turn);
            return;
        }
        // His marker comes with the switch of the map, before his registry of this room stands. The enemies are where the guest
        // sees them by then.
        bool away=HostMarkedElsewhere(net);
        if(turn.HostMarkedAway && !away)SayRoom(net,level);
        turn.HostMarkedAway=away;
    }
    private static void TakeRoom(NetNode net,RoomTurn turn)
    {
        if(EnrollRoom(turn.Level,own:true) is not {} room)return;
        room.Played=true;
        IdentifyRoom(net,room); // an id of the host ends that again
        foreach(var mob in room.Mobs.Values)
        {
            if(mob.Dead)continue;
            mob.Gone=!RoomMobAlive(mob);
            if(mob.Gone && MS.DeathForgotten(mob.Native,mob.Uid))
            {
                mob.Gone=false;mob.Dead=true;
                MS.TakeAway(mob.Native,loot:true);
                continue;
            }
            if(mob.Gone)continue;
            // An elite, a statue or an egg that this guest has set off beside the host. The host has no such enemy yet.
            if(mob.BirthId==0 && mob.Nth==0 && MS.OnlyBornHere(mob.Native))mob.Own=true;
            mob.StartX=MS.WorldX(mob.Native);mob.StartY=MS.WorldY(mob.Native);
            if(mob.HostMax==0)mob.HostMax=mob.Native.maxLife; // from a visit together, or the unscaled one
        }
        // The host's word about this room first. An enemy that is dead in his world must not die and pay a second time here.
        HearHost(room,turn.Heard,turn.SameSeed);
        turn.Heard.Clear();
        MS.BeginOwnedRoom(turn.Level);
        Log.Information("[CoopSyncFixes] The guest plays this room alone: level={Level} enemies={Count} answered={Answered}",
            turn.Level.map.id,room.Mobs.Count,turn.Answered);
    }
    private static void HearHost(RoomRoster room,List<RoomRow> rows,bool sameSeed)
    {
        foreach(var row in rows)
        {
            if(MatchRoomMob(room,row,sameSeed) is not {} mob)continue;
            if(row.Birth>0)mob.BirthId=row.Birth;
            if(mob.Dead || mob.Gone || !RoomMobAlive(mob))continue;
            if(row.Life<=0)
            {
                mob.Dead=true;
                MS.TakeAway(mob.Native,loot:true);
            }
            else
            {
                // Every answer repeats the maximum. Taken twice, it would give an elite that has split here its old health back.
                if(row.MaxLife!=mob.HostMax)MS.TakeHostMaximum(mob.Native,mob.HostMax=row.MaxLife);
                TakeLife(mob.Native,row);
            }
        }
        // Rooms of different seeds: the guest's game has built these enemies itself, and no row of the host will ever name them.
        if(!sameSeed)foreach(var mob in room.Mobs.Values)if(mob.BirthId==0 && !mob.Dead && !mob.Gone && RoomMobAlive(mob))ScaleOnce(mob);
    }
    private static void ScaleOnce(RoomMob mob)
    {
        if(mob.Scaled)return;
        mob.Scaled=true;
        if(!MS.IsSplitHalf(mob.Native))CoopDifficultyHooks.ScaleGuestBirth(mob.Native);
    }
    // The difficulty raises the health on the host's PC only. An enemy that the guest's fight has built never gets it from there.
    private static void MeetOwnBirth(Mob native)
    {
        if(native._level?.map is not {} map || !Rooms.TryGetValue(map.HashlinkPointer,out var room))return;
        if(!room.Mobs.TryGetValue(native.HashlinkPointer,out var mob) || mob.Uid!=native.__uid)
        {
            if(room.Mobs.Count>=8192)return;
            room.Mobs[native.HashlinkPointer]=mob=new RoomMob {Native=native,Uid=native.__uid,Type=MS.TypeSignature(native),X=MS.WorldX(native),Y=MS.WorldY(native),Own=true};
        }
        if(mob.Own || MS.IsGuestOnly(native))ScaleOnce(mob);
    }
    // HP only falls while a room changes hands. The host keeps his own maximum.
    private static void TakeLife(Mob mob,in RoomRow row)
    {
        int life=(int)Math.Clamp(Math.Ceiling((double)row.Life*mob.maxLife/row.MaxLife),1,Math.Max(1,mob.maxLife));
        if(life<mob.life)mob.life=life;
    }

    // The host is back, the guest walks out, or nobody can take his word any more. Called outside the registry lock.
    private static void LeaveRoom()
    {
        var turn=Turn;Turn=null;
        if(!MS.OwnsRoom)return;
        RoomRoster room=null;
        // The enemies of a floor that is gone are gone with it. That is no news for the host.
        try{if(turn!=null && ModEntry._net is {IsHost:false,IsAlive:true,RestartPending:false} net && OnThisFloor(turn.Level))room=SayRoom(net,turn.Level);}
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] The enemies of a room could not be handed over");}
        MS.EndOwnedRoom();
        if(room==null)return;
        // What his fight has built stays his, and so does what it is still building.
        foreach(var mob in room.Mobs.Values)if(mob.Own && RoomMobAlive(mob))MS.KeepGuestOnly(mob.Native);
        room.LateUntil=Environment.TickCount64+RoomLateMs;
        MS.LateBirth=BornLate;
    }
    // An enemy without an id of the host, before its brain is locked for him. Only a trap that the guest has set off just before
    // the end of his turn, or a summoner that he alone has, builds one that the host will never announce.
    private static bool BornLate(Mob mob)
    {
        if(mob._level?.map is not {} map || !Rooms.TryGetValue(map.HashlinkPointer,out var room) || !room.Played ||
            room.Mobs.TryGetValue(mob.HashlinkPointer,out var known) && known.Uid==mob.__uid || room.Mobs.Count>=8192)return false;
        bool own=Environment.TickCount64<room.LateUntil;
        // A row of the host can have taken one over since. It bears for the host then.
        if(!own)foreach(var other in room.Mobs.Values)if(other.Own && RoomMobAlive(other) && MS.IsGuestOnly(other.Native)){own=true;break;}
        room.Mobs[mob.HashlinkPointer]=new RoomMob {Native=mob,Uid=mob.__uid,Type=MS.TypeSignature(mob),X=MS.WorldX(mob),Y=MS.WorldY(mob),Own=own};
        return own;
    }
    private static RoomRoster SayRoom(NetNode net,Level level)
    {
        if(EnrollRoom(level,own:true) is not {} room)return null;
        var rows=new List<RoomRow>();
        foreach(var mob in room.Mobs.Values)
        {
            if(mob.Own || mob.Gone)continue;
            // An enemy can also leave without a death of its own: it falls out of the map, or its script removes it.
            if(!mob.Dead && !RoomMobAlive(mob))mob.Dead=true;
            if(mob.BirthId==0 && mob.Nth==0)continue; // the host cannot know which one this is
            if(mob.Dead){rows.Add(DeadRow(mob));continue;}
            double x=MS.WorldX(mob.Native),y=MS.WorldY(mob.Native);
            // Every wounded one: the host may never have heard the last strikes before he left.
            if(mob.Native.life<mob.Native.maxLife || Math.Abs(x-mob.StartX)>RoomMovedPx || Math.Abs(y-mob.StartY)>RoomMovedPx)
                rows.Add(new RoomRow(mob.BirthId,mob.Native.life,Math.Max(mob.Native.life,mob.Native.maxLife),mob.X,mob.Y,mob.Nth,x,y,mob.Type));
        }
        if(rows.Count!=0)SendRoomRows(net,null,level,'+',rows);
        room.ToldUntil=Environment.TickCount64+RoomLateMs;
        return room;
    }
    private static RoomRow DeadRow(RoomMob mob)=>new(mob.BirthId,0,1,mob.X,mob.Y,mob.Nth,mob.X,mob.Y,mob.Type);
    private static void SayOwnedDeath(Mob native)
    {
        if(ModEntry._net is not {IsHost:false,IsAlive:true} net || native._level is not {} level || FindRoomMob(native) is not {Own:false} mob)return;
        mob.Dead=true;
        if(mob.BirthId!=0 || mob.Nth!=0)SendRoomRows(net,null,level,'+',new[]{DeadRow(mob)});
    }

    // Called under Gate, before the rows of a manifest are bound. The guest may have stayed here while the host went away and came
    // back, so every id is new. Returns what the host still has to hear.
    private static List<RoomRow> CarryRoom(NetNode net,MobManifest manifest,ClientBirthMap history)
    {
        // Without this step the ordinary binding still gives every row an enemy. An error here must not end the join.
        try{return CarryRoomBindings(net,manifest,history);}
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] The enemies of this room are bound from the start");return null;}
    }
    private static List<RoomRow> CarryRoomBindings(NetNode net,MobManifest manifest,ClientBirthMap history)
    {
        List<RoomRow> again=null;RoomRoster room=null;var level=CsfMobLive.CurrentLevel();
        if(level?.map is {} map && Rooms.TryGetValue(map.HashlinkPointer,out room) && room.Played)IdentifyRoom(net,room);
        bool told=room!=null && Environment.TickCount64<room.ToldUntil;
        foreach(var item in manifest.Entries)
        {
            if(MS.IsEncounterPart(item.Type))continue;
            NativeBirth record=null;history?.Births.TryGetValue(item.BirthId,out record);
            // An enemy that was born while both were here has no record yet. The guest knows it by its first id.
            int before=record?.Birth.Id ?? item.BirthId;
            if(before!=item.Id)MS.ReissueBirthLocked(before,item.Id);
            var row=new RoomRow(item.BirthId,item.Life,Math.Max(1,item.MaxLife),item.X,item.Y,item.Nth,item.X,item.Y,item.Type);
            // In a room that he has never had alone the history names the enemies. One that was born while both were here has no record there, only its
            // birth id, and it can have walked away from its birth place.
            var known=room==null || !room.Played && record!=null?null:MatchRoomMob(room,row,sameSeed:room.Played);
            if(known is {Dead:true})
            {
                MS.MarkKilledByGuestLocked(manifest.Generation,item.Id);
                known.BirthId=item.BirthId;
                if(!item.Dead)(again??=new()).Add(DeadRow(known));
                continue;
            }
            // A living row with a history finds its enemy below. A dead one, one without a record, and an enemy whose room has never
            // had a manifest, do not.
            Mob native=known!=null && RoomMobAlive(known)?known.Native:
                record==null && before!=item.Id && CsfMobs.IdToMob.TryGetValue(before,out var bound) && bound!=null && MS.TypeSignature(bound)==item.Type?bound:
                item.Dead && record?.Native is {} old && old.__uid==record.Uid?old:null;
            if(native==null || native.destroyed || MS.DeathCompleted(native) || native._level?.HashlinkPointer!=level.HashlinkPointer)continue;
            // The host can have frozen this manifest before he heard the guest's last strikes, and he puts the enemy where the guest
            // has said that it stands.
            if(told && known!=null && !item.Dead && native.maxLife>0)
            {
                item.Life=Math.Min(item.Life,(int)Math.Clamp(Math.Ceiling((double)native.life*item.MaxLife/native.maxLife),1,Math.Max(1,item.MaxLife)));
                item.CurrentX=MS.WorldX(native);item.CurrentY=MS.WorldY(native);
            }
            // The host can also have lost his history. Then the enemy still holds an id that no row names.
            if(CsfMobs.MobToId.TryGetValue(native,out var current) && current!=item.Id)MS.ReissueBirthLocked(current,item.Id);
            if(MS.BindKnownNativeLocked(native,item.Id) && known!=null)known.BirthId=item.BirthId;
        }
        if(room!=null)room.ToldUntil=0;
        return again;
    }
    // Called under Gate, after the binding. The rest exists on this PC only.
    private static List<Mob> LeftoversOfRoom(MobManifest manifest)
    {
        List<Mob> ghosts=null;
        if(CsfMobLive.CurrentLevel()?.map is not {} map || !Rooms.TryGetValue(map.HashlinkPointer,out var room))return ghosts;
        // In a room that he has never had alone only an enemy with a name that both PCs know is meant, the cell where both have built it or its birth id: the
        // host's one has left the world without a death while this guest was not here. A living row that has found no enemy here can mean any of its kind.
        HashSet<string> open=null;
        if(!room.Played)foreach(var item in manifest.Entries)if(!item.Dead && !CsfMobs.IdToMob.ContainsKey(item.Id))(open??=new()).Add(item.Type);
        foreach(var mob in room.Mobs.Values)
        {
            if(!room.Played && (mob.Nth==0 && mob.BirthId==0 || open?.Contains(mob.Type)==true))continue;
            // The guest fights an enemy of his own turn to the end, and one that no row can show here. One of the level plan that he has
            // set off beside the host waits for the host's. If the host has named it once, it is dead in his world without a row.
            if(mob.Own || mob.Dead || mob.Gone || !RoomMobAlive(mob) || MS.IsGuestOnly(mob.Native) || mob.BirthId==0 && MS.OnlyBornHere(mob.Native) ||
                CsfMobs.MobToId.TryGetValue(mob.Native,out var id) && manifest.FindSnapshotBirth(id)!=null)continue;
            // Without a row a common one is dead in the host's world.
            mob.Gone=true;(ghosts??=new()).Add(mob.Native);
        }
        return ghosts;
    }

    // ---- the host ----

    // The guest is alone in one of the host's hidden rooms. What the host knows about it is final until he comes back.
    private static void AnswerRoom(NetNode net,object connection,Level level)
    {
        // The living first, each with the health that the host's difficulty has given it. The guest needs their maximum, wounded or
        // not, because he can be the first one there. If the answer is too long, he can do without them rather than without the dead.
        var rows=new List<RoomRow>();
        Rooms.TryGetValue(level.map.HashlinkPointer,out var room);
        lock(Gate)
        {
            // Both are in one room as soon as the guest has heard so. The manifest tells him more than this answer.
            if(CsfMobLive.CurrentLevel()?.HashlinkPointer==level.HashlinkPointer)return;
            if(HostHistory(net,level.map) is {} history)
            {
                foreach(var birth in history.Births.Values)
                    if(!birth.Birth.Dead && birth.Native is {} mob && mob.__uid==birth.Uid && !MS.DeathCompleted(mob) && mob.life>0 && CombatRules.Shared(mob))
                        rows.Add(LivingRow(mob,birth.Birth.BirthId,birth.Birth.X,birth.Birth.Y,birth.Birth.Nth,birth.Birth.Type));
                foreach(var birth in history.Manifest.Entries)
                    if(birth.Dead && !MS.IsEncounterPart(birth.Type))rows.Add(new RoomRow(birth.BirthId,0,1,birth.X,birth.Y,birth.Nth,birth.X,birth.Y,birth.Type));
            }
            else if(room!=null)foreach(var mob in room.Mobs.Values)
                if(!mob.Dead && mob.Nth!=0 && RoomMobAlive(mob))rows.Add(LivingRow(mob.Native,mob.BirthId,mob.X,mob.Y,mob.Nth,mob.Type));
        }
        if(room!=null)rows.AddRange(room.Unseen);
        if(rows.Count>RoomRowLimit)rows.RemoveRange(0,rows.Count-RoomRowLimit);
        SendRoomRows(net,connection,level,'.',rows);
    }
    private static RoomRow LivingRow(Mob mob,int birth,double homeX,double homeY,int nth,string type)
    {
        int max=Math.Max(1,mob.maxLife);
        return new(birth,Math.Min(mob.life,max),max,homeX,homeY,nth,MS.WorldX(mob),MS.WorldY(mob),type);
    }
    // The guest's word about a room in which he was alone. Each row names a final state, so a repeated one changes nothing.
    // joined: he has a ticket for the room that the host stands in now.
    private static void HearGuest(NetNode net,Level level,List<RoomRow> rows,bool sameSeed,bool joined)
    {
        // Nothing is born in a hidden room, so its roster is complete. The host must not walk the whole level for every kill.
        if(!Rooms.TryGetValue(level.map.HashlinkPointer,out var room) && (room=EnrollRoom(level,own:false))==null)return;
        IdentifyRoom(net,room);
        MapHistory history;bool here,complete=false;
        lock(Gate)
        {
            history=HostHistory(net,level.map);
            here=CsfMobLive.LevelIdentityReady() && CsfMobLive.CurrentLevel()?.HashlinkPointer==level.HashlinkPointer;
        }
        int killed=0;
        foreach(var row in rows)
        {
            var mob=MatchRoomMob(room,row,sameSeed);
            if(mob==null && row.Birth>0 && !complete)
            {
                // Born here after the host had entered.
                complete=true;
                EnrollRoom(level,own:false);IdentifyRoom(net,room);
                mob=MatchRoomMob(room,row,sameSeed);
            }
            if(row.Life<=0)
            {
                if(mob==null || mob.Dead || !RoomMobAlive(mob))continue;
                mob.Dead=true;killed++;
                if(here){MS.DieForPartner(mob.Native);continue;}
                MS.TakeAway(mob.Native,loot:true);
                if(history!=null)lock(Gate)ForgetHiddenBirth(history,mob);
                else if(room.Unseen.Count<RoomRowLimit)room.Unseen.Add(DeadRow(mob));
            }
            else if(mob is {Dead:false} && RoomMobAlive(mob))
            {
                TakeLife(mob.Native,row);
                // On a slow link the host stands here already when he hears it. The guest is in the middle of his fight and does not
                // see the host's enemies yet, so his place counts until he has joined.
                if(!here || !joined)PlaceRoomMob(level,mob.Native,row.X,row.Y);
            }
        }
        if(killed!=0)Log.Information("[CoopSyncFixes] The guest killed {Count} enemies alone in {Level}, host present={Here}",killed,level.map.id,here);
    }
    // The next manifest of this room copies the dead of this one.
    private static void ForgetHiddenBirth(MapHistory history,RoomMob mob)
    {
        if(!history.Births.TryGetValue(mob.Native.HashlinkPointer,out var birth) || birth.Uid!=mob.Uid || birth.Birth.Dead)return;
        birth.Birth.Dead=true;history.Manifest.Revision++;
    }
    private static void PlaceRoomMob(Level level,Mob mob,double worldX,double worldY)
    {
        if(Math.Abs(MS.WorldX(mob)-worldX)<=RoomMovedPx && Math.Abs(MS.WorldY(mob)-worldY)<=RoomMovedPx)return;
        // The feet of a standing enemy are on the edge between two cells. In the lower one, which is the floor, it would fall through
        // it to the next one, lose a quarter to half of its life there and hurt whoever stands under it. The host's copy can be without
        // gravity while the guest's one stands: it was in the middle of a leap, or it hangs in ambush.
        worldY=MS.FootY(worldY);
        double x=worldX/MS.PixelsPerCase,y=worldY/MS.PixelsPerCase;int cx=(int)Math.Floor(x),cy=(int)Math.Floor(y);
        if(level.map.getRoomAt(cx,cy)==null)return;
        CsfEntityCalls.SetPosCase(mob,cx,cy,x-cx,y-cy);
        // A fall or a leap from before the host left the room has ended on the guest's PC.
        mob.dy=mob.bdy=0;mob.fallStartY=worldY;
        // A Fugitive leaves the ceiling in one way only (#20204). On the ground it would have no gravity and be drawn 60 px too low (#20197).
        if(mob is dc.en.mob.Fugitive {hasGravity:false} ambush)ambush.dropDown();
    }
    // Called under Gate for the first manifest of a room. A guest who joins later builds the room fresh and has to learn these deaths.
    private static void AddUnseenDeaths(MobManifest manifest,LevelMap map)
    {
        if(!Rooms.TryGetValue(map.HashlinkPointer,out var room))return;
        foreach(var row in room.Unseen)
        {
            if(manifest.Entries.Count>=8192)break;
            int id=MS.ReserveSyncIdLocked();
            manifest.Entries.Add(new MobBirth {Id=id,BirthId=id,Type=row.Type,X=row.HomeX,Y=row.HomeY,Nth=row.Nth,Dead=true,Bootstrap=true});
            manifest.Revision++;
        }
        room.Unseen.Clear();
    }

    // ---- the line ----

    private static bool OnThisFloor(Level level)
    {
        if(level.destroyed || Game.Class.ME?.subLevels is not {} floor)return false;
        for(int i=0;i<floor.length;i++)if(floor.getDyn(i) is Level room && room.HashlinkPointer==level.HashlinkPointer)return true;
        return false;
    }
    private static Level FindFloorRoom(string id,int token)
    {
        if(Game.Class.ME?.subLevels is not {} floor)return null;
        for(int i=0;i<floor.length;i++)
            if(floor.getDyn(i) is Level {destroyed:false,map:{} map} room && map.id?.ToString()==id && (room.isSecret || CsfMobCalls.LevelToken(room)==token))return room;
        return null;
    }
    // connection is null on the guest. Rows without a line of their own still send one, because an answer can be empty.
    private static void SendRoomRows(NetNode net,object connection,Level level,char kind,IReadOnlyList<RoomRow> rows)
    {
        JoinContext context;string run;
        if(net.IsHost?!HostConnections.TryGetValue(connection,out context):!ClientConnections.TryGetValue(net,out context))return;
        lock(WireSync(net))run=WireStates.TryGetValue(net,out var state)?(net.IsHost?state.Host:state.Expected)?.RunNonce:null;
        if(run==null)return;
        string Head(char k)=>FormattableString.Invariant($"{RoomTag}{context.Nonce}|{run}|{net.LootRestartGeneration}|{level.map.id}|{CsfMobCalls.LevelToken(level)}|{k}|");
        var text=new StringBuilder();
        foreach(var row in rows)
        {
            var next=string.Create(CultureInfo.InvariantCulture,
                $"{row.Birth},{row.Life},{row.MaxLife},{row.HomeX:0.##},{row.HomeY:0.##},{row.Nth},{row.X:0.##},{row.Y:0.##},{row.Type}");
            if(!CombatRecord.ValidType(row.Type,out _))continue;
            if(text.Length!=0 && text.Length+next.Length>RoomLineChars){Send(Head(kind=='.'?'=':kind)+text);text.Clear();}
            if(text.Length!=0)text.Append(';');
            text.Append(next);
        }
        Send(Head(kind)+text);
        void Send(string line){if(net.IsHost)_=SendWorld(net,connection,line);else SendRequest(net,line);}
    }
    private static bool ReadRoomRows(string text,List<RoomRow> rows)
    {
        if(text.Length==0)return true;
        foreach(var part in text.Split(';'))
        {
            var f=part.Split(',',9);
            if(f.Length!=9 || rows.Count>=RoomRowLimit || !Whole(f[0],0,out var birth) || !Whole(f[1],0,out var life) || !Whole(f[2],1,out var max) || life>max ||
                !CombatRecord.Coordinate(f[3],out var homeX) || !CombatRecord.Coordinate(f[4],out var homeY) || !Whole(f[5],-1,out var nth) ||
                !CombatRecord.Coordinate(f[6],out var x) || !CombatRecord.Coordinate(f[7],out var y) || !CombatRecord.ValidType(f[8],out _))return false;
            rows.Add(new RoomRow(birth,life,max,homeX,homeY,nth,x,y,f[8]));
        }
        return true;
        static bool Whole(string digits,int least,out int value){bool ok=CombatRecord.Number(digits,least,int.MaxValue,out var wide);value=(int)wide;return ok;}
    }
    // Part of ReadWorldLine. True: this was a room line, good or bad.
    private static bool ReadRoomNotice(NetNode net,string line,int? senderId)
    {
        if(line==null || !line.StartsWith(RoomTag,StringComparison.Ordinal))return false;
        try{ReadRoomLine(net,line,senderId);}
        catch(Exception error){Log.Warning(error,"[CoopSyncFixes] Rejected a room line");}
        return true;
    }
    private static void ReadRoomLine(NetNode net,string line,int? senderId)
    {
        if(!RoomsReady || line.Length>8192 || net.RestartPending || net.RestartBarrierPending || !MS.MobSyncActive)return;
        var p=line.Split('|',8);
        if(p.Length!=8 || p[4].Length is 0 or > 128 || p[6].Length!=1 ||
            !long.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out var restart) || restart!=net.LootRestartGeneration ||
            !int.TryParse(p[5],NumberStyles.None,CultureInfo.InvariantCulture,out var token) || token<=0)return;
        object connection=null;JoinContext context;string run;bool joined=false;
        if(net.IsHost)
        {
            if(senderId is not {} sender || (connection=WorldConnection(net,sender))==null || !HostConnections.TryGetValue(connection,out context) ||
                !net.PeerSupports(sender,Extension113.Rooms1))return;
        }
        else if(!(senderId is null or 1) || !ClientConnections.TryGetValue(net,out context))return;
        lock(WireSync(net))
        {
            WireStates.TryGetValue(net,out var state);
            run=(net.IsHost?state?.Host:state?.Expected)?.RunNonce;
            // PublishHostWireEpoch empties this table with every room of the host.
            if(net.IsHost)joined=state!=null && state.Peers.TryGetValue(senderId.Value,out var peer) && peer.Open;
        }
        if(run==null || context.Nonce!=p[1] || run!=p[2])return;
        var rows=new List<RoomRow>();
        if(!ReadRoomRows(p[7],rows)){Log.Warning("[CoopSyncFixes] Rejected a malformed room line");return;}
        var level=FindFloorRoom(p[4],token);
        if(level==null)return;
        bool sameSeed=CsfMobCalls.LevelToken(level)==token;
        if(net.IsHost)
        {
            if(p[6]=="?")AnswerRoom(net,connection,level);
            else if(p[6]=="+")HearGuest(net,level,rows,sameSeed,joined);
            return;
        }
        var turn=Turn;
        if(p[6] is not ("=" or ".") || turn==null || turn.Level.HashlinkPointer!=level.HashlinkPointer || turn.Heard.Count+rows.Count>RoomRowLimit)return;
        if(MS.OwnsRoom && EnrollRoom(level,own:true) is {} room)HearHost(room,rows,sameSeed);
        else {turn.Heard.AddRange(rows);turn.SameSeed=sameSeed;}
        if(p[6]==".")turn.Answered=true;
    }
}
