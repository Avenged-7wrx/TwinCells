using System;
using System.Linq;
using HarmonyLib;
using dc;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

// NET13 PAIRB C22/C23: Save and Quit in a Shared Loot run that cannot take a shared cut. The quit hooks, the run, both
// channels, the ROOM markers and the PAIR sessions are the product's. Only the native writer and the title are supplied.
public static partial class SharedLootFix1
{
    static ModEntry quitEntry;
    static int quitTransitions;
    static int Told(string name)
    {
        string text=(string)AccessTools.Method(typeof(SharedLootLobby),name)?.Invoke(null,new object[]{false});
        var queue=(System.Collections.IEnumerable)AccessTools.Field(typeof(MultiplayerUI),"PendingSystemMessages").GetValue(null);
        return text==null ? -1 : queue.Cast<object>().Count(m=>Get<string>(m,"Text")==text);
    }
    static string TitleNotice() => (string)AccessTools.Field(typeof(LobbySession),"_storageNotice").GetValue(null);
    static void QuietQuit()
    {
        LobbySession.ClearStorageNotice();
        var queue=AccessTools.Field(typeof(MultiplayerUI),"PendingSystemMessages").GetValue(null);
        AccessTools.Method(queue.GetType(),"Clear").Invoke(queue,null);
    }

    // A ROOM report of this seat: its own marker, and the state that the partner's node keeps of it.
    static void Stand(Seat seat,string room,int token)
    {
        var other=(seat==server ? peer : server).Net;
        var state=AccessTools.Method(typeof(NetNode),"GetOrCreateRemoteLocked").Invoke(other,new object[]{seat==server ? 1 : 2});
        AccessTools.Property(state.GetType(),"RoomLevelId")?.SetValue(state,room); AccessTools.Field(state.GetType(),"RoomLevelId")?.SetValue(state,room);
        AccessTools.Property(state.GetType(),"RoomId")?.SetValue(state,(int?)token); AccessTools.Field(state.GetType(),"RoomId")?.SetValue(state,(int?)token);
        foreach(var flag in new[]{"HasRoom","HasRemote"})
        { AccessTools.Property(state.GetType(),flag)?.SetValue(state,true); AccessTools.Field(state.GetType(),flag)?.SetValue(state,true); }
        rooms[seat==server ? 0 : 1]=(room,token);
    }
    static readonly (string Room,int Token)[] rooms=new (string,int)[2];

    // The pause menu entry: Main.writeSave, then Main.transition, inside one Boot frame.
    static bool Quit(Seat seat)
    {
        Me(seat);
        var frame=AccessTools.Field(typeof(ModEntry),"_presenceFrameStamp");
        frame.SetValue(null,(long)frame.GetValue(null)+1);
        var (room,token)=rooms[seat==server ? 0 : 1];
        Set(quitEntry,"_localLastDoorMarkerLevelId",room); Set(quitEntry,"_localLastDoorMarkerToken",token);
        Hook__Save.orig_save refuse=(_,_)=>throw new Exception("unsettled native save");
        if(seat==server) PairNativeIO.Save(refuse,game.user,false);
        else AccessTools.Method(typeof(ModEntry),"SaveWorld").Invoke(quitEntry,new object[]{refuse,game.user,false});
        int before=quitTransitions;
        Hook_Main.orig_transition original=(_,_,_,_,_,_)=>quitTransitions++;
        AccessTools.Method(typeof(LobbySession),"OnClientLaunchTransition").CreateDelegate<Hook_Main.hook_transition>()
            (original,inviteMain,null,null,HaxeProxy.Runtime.Ref<bool>.Null,null,default);
        return quitTransitions!=before;
    }

    // XFIXA X12. The way out for an accepted invite is the pause menu's, so the partner in another room holds it once too. The
    // hint says to quit again, and the same invite is one way to do so. A player who stays has changed his mind.
    static void InviteCase(Seat seat)
    {
        Stand(peer,"fixture",3); if(seat==peer) CloseWire();
        Stub(typeof(Game),"hasCinematic",typeof(SharedLootFix1),nameof(NoScene));
        Stub(typeof(LobbySession),"InWorld",typeof(SharedLootFix1),nameof(InWorld));
        Props(typeof(dc.libs.Process),"paused destroyed onDisposeCb parent");
        Props(typeof(Game),"curCine");
        Props(typeof(Main),"waitToSave curProcess");
        inviteMain=Blank<Main>();
        inviteMain.curProcess=game;
        Stub(typeof(Boot),"get_Class",typeof(SharedLootFix1),nameof(InviteBootClass));
        Stub(typeof(_Boot),"get_ME",typeof(SharedLootFix1),nameof(InviteBoot));
        Stub(typeof(Boot),"returnToMainMenu",typeof(SharedLootFix1),nameof(LeaveNow));
        inviteSeat=seat; Me(seat);
        var scene=Blank<dc.cine.LevelTransition>();
        game.curCine=scene;
        var kept=AccessTools.Field(typeof(LobbySession),"_pendingOverlayJoinLobbyId");
        var until=AccessTools.Field(typeof(LobbySession),"_pendingOverlayJoinUntil");
        int gone=quitTransitions;
        void Accept() { Me(seat); LobbySession.HandleSteamOverlayJoinRequest(731); }
        double Left() => ((long)until.GetValue(null)-Environment.TickCount64)/1000.0;
        Accept(); Want(quitTransitions==gone && kept.GetValue(null)==null,"one accept must not end a run");
        Accept();
        Want(quitTransitions==gone && Told("ApartNotice")==1 && TitleNotice()==null,"the first way out apart must stay in the run and tell how to save");
        Want(!game.paused && game.curCine==scene && !scene.destroyed,"B invite held apart must leave the world and scene running");
        Console.WriteLine($"  held: kept={kept.GetValue(null)} for {Left():F0} s");
        Want(Equals(kept.GetValue(null),731UL) && Left() is > 15 and <= 20,"the invite must not wait for a title minutes later");
        Accept();
        Want(quitTransitions==gone+1 && Told("ApartNotice")==1,"the same invite again must leave");
        Want(game.paused && game.curCine==null && scene.destroyed,"B accepted invite retires the outgoing scene");
        game.paused=false;
        Want(Equals(kept.GetValue(null),731UL) && Left()>60,"and take the invite along");
        // Another player reads the hint, and quits from the pause menu.
        quitTransitions=gone; Me(seat);
        AccessTools.Field(typeof(SharedLootRun),"apartWarned").SetValue(live.GetValue(null),null); QuietQuit();
        Accept(); Accept();
        Want(quitTransitions==gone && Told("ApartNotice")==1,"held again");
        Want(Quit(seat) && Equals(kept.GetValue(null),731UL) && Left() is > 15 and <= 20,"Quit from the pause menu goes on with it");
        // And one stays. Twenty seconds later no title may join it.
        until.SetValue(null,Environment.TickCount64-1);
        LobbySession.ProcessPendingOverlayJoinRequest(null);
        Want(kept.GetValue(null)==null && AccessTools.Field(typeof(LobbySession),"_steamJoinLobbyResolvePending").GetValue(null) is false,"an invite that was given up must not end the next lobby");
    }
    static Seat inviteSeat;
    static Main inviteMain;
    public static bool InviteBootClass(ref _Boot __result) { __result=Blank<_Boot>(); return false; }
    public static bool InviteBoot(ref Boot __result) { __result=Blank<Boot>(); return false; }
    public static bool NoScene(ref bool __result) { __result=false; return false; }
    // Boot.returnToMainMenu calls Main.transition in the frame of the save.
    public static bool LeaveNow() { Quit(inviteSeat); return false; }

    static void QuitCase(string row)
    {
        Props(typeof(dc.User),"mainGame mainGameData");
        Props(typeof(GameData),"gameSeed curRunId");
        var user=Blank<dc.User>();
        PairNativeFixture.Set(game,user,"user");
        PairNativeFixture.Set(user,game,"mainGame");
        foreach(var seat in new[]{server,peer})
        {
            Me(seat);
            PairNativeFixture.Set(game.data,123,"gameSeed");
            PairNativeFixture.Set(game.data,9,"curRunId");
        }
        quitEntry=Blank<ModEntry>();
        Set(quitEntry,"<Logger>k__BackingField",Serilog.Log.Logger);
        AccessTools.Field(typeof(ModEntry),"<Instance>k__BackingField").SetValue(null,quitEntry);
        if(!row.StartsWith("TxQuitInvite"))
            Stub(typeof(LobbySession),"ForceExitToMainMenu",typeof(SharedLootFix1),nameof(ReturnToMenu));
        Stub(typeof(LobbySession),"IsInActualRun",typeof(SharedLootFix1),nameof(InWorld));
        Stub(typeof(TwinCells.UI.GameLanguage),"IsRussian",typeof(SharedLootFix1),nameof(NoticeLanguage));
        Stub(typeof(SharedLootRun),"RetrySave",typeof(SharedLootFix1),nameof(WriteDeparture));
        Stub(typeof(NativeHero),"Capture",typeof(SharedLootFix1),nameof(FreezeDeparture));
        Stand(server,"fixture",0); Stand(peer,"fixture",0);
        for(int i=0;i<4;i++) WireTurn();
        QuietQuit();
        long captures=server.Pair.Captures;
        void Settle() { for(int n=0;n<64 && server.Pair.Captures==captures;n++) WireTurn(); }
        // PAIR_EXIT of the host reaches the guest, who still stands in the world.
        void HostLeaves(bool unsaved)
        {
            Me(peer); QuietQuit(); int exits=guestExits;
            LobbySession.PairReturnToTitle();
            Want(guestExits==exits+1 && (TitleNotice()!=null)==unsaved,unsaved ? "the guest lost his floor without a word" : "the guest was warned about a saved floor");
        }
        switch(row)
        {
            case "TxQuitGuestApart":
                Stand(peer,"fixture",3); CloseWire();
                Want(!Quit(peer) && Told("ApartNotice")==1 && TitleNotice()==null,"the first quit apart must stay in the run and tell how to save");
                Want(Outbound(peer).All(l=>!l.StartsWith("LOOT_DEPART|")) && guestExits==0,"a held quit asked for a departure");
                Want(Quit(peer) && Told("ApartNotice")==1 && TitleNotice()!=null,"the second quit must leave and say that nothing was saved");
                break;
            case "TxQuitInviteGuest": case "TxQuitInviteHost":
                InviteCase(row=="TxQuitInviteHost" ? server : peer);
                break;
            case "TxQuitHostApart":
                Stand(peer,"fixture",3);
                Want(!Quit(server) && Told("ApartNotice")==1 && TitleNotice()==null,"the host's first quit apart must stay in the run");
                Stand(peer,"fixture",0); Settle();
                Want(server.Pair.Captures==captures+1,"the save the host asked for must follow once both are together");
                Stand(peer,"fixture",3);
                Want(!Quit(server) && Told("ApartNotice")==2,"a later separation needs its own hint");
                Want(Quit(server) && Told("ApartNotice")==2,"the next quit must leave");
                Me(server); SharedLootRun.End("title");
                Want(TitleNotice()!=null,"the title must say that the floor was not saved");
                clockMs+=60000; HostLeaves(true);
                break;
            case "TxQuitAfterGuest":
                // The guest has left from a side room and waits at the title. His last ROOM report stays on the host.
                Stand(peer,"fixture",3); CloseWire();
                Want(!Quit(peer) && Quit(peer),"guest quit");
                AccessTools.Field(typeof(PairExchange),"PartnerLeft").SetValue(server.Net.CurrentPairLink.Worker.Current,true); // his EXIT
                Me(server); LobbySession.PairReturnToTitle();
                Want(hostExits==0 && TitleNotice()!=null,"without a cut the host stays in the run and is told");
                // XFIXA X11. He walks on alone. No floor may wait for an answer of the partner in the lobby, who is still connected.
                SharedLootRun.Frame();
                Want(server.Net.CurrentPairLink!=null && AloneOpen() && AloneStatus(false)==DoorHold.None,"the door of this floor waits for the partner in the lobby");
                Me(server); SharedLootRun.CommitExit(server.Net); PublishNextFloor();
                Want(AloneOpen() && AloneStatus(false)==DoorHold.None && !server.Channel.Faulted,"the door of the next floor waits for him");
                QuietQuit();
                Want(Quit(server) && Told("ApartNotice")==0,"nobody is left to meet: the host's quit must go on at once");
                Me(server); SharedLootRun.End("title");
                Want(server.Pair.Captures==captures && TitleNotice()!=null,"the title must say that the floor was not saved");
                // No save was due, so none has failed. And the partner stands in this lobby, so the title must not say that he is gone.
                Want(TitleNotice()=="You played on alone, so that part was not saved. Continue goes on from the last shared save.","the title says: "+TitleNotice());
                break;
            case "TxQuitOffEarly":
                // The fault comes before the first floor. The run object is gone, but its world still saves nothing.
                foreach(var seat in new[]{server,peer})
                {
                    Me(seat);
                    var run=seat.Run;
                    Set(run,"boundLink",null); seat.Channel.Fault("test");
                    for(int n=0;n<12000 && live.GetValue(null)!=null;n++) SharedLootRun.Frame();
                    Want(live.GetValue(null)==null && !Get<NativeLoot>(run,"native").Enabled,"a run without a floor must leave no owner");
                    seat.Run=null; QuietQuit(); // the notice of the fault expired during the load
                    ModEntry.me=null; var hero=Me(seat); SharedLootRun.Frame();
                    Want(Told("UnsavedNotice")==0,"told before the world has a ready hero");
                    ModEntry.me=hero; SharedLootRun.Frame(); SharedLootRun.Frame();
                    Want(Told("UnsavedNotice")==1,"the first floor must say once that nothing is saved");
                    if(seat==peer) { HostLeaves(true); QuietQuit(); }
                    Want(Quit(seat) && Told("UnsavedNotice")==(seat==peer ? 1 : 2),"the quit must repeat it");
                    Me(seat); SharedLootRun.End("title");
                    Want(seat.Pair.Captures==0 && TitleNotice()!=null,"the title must say it too");
                    QuietQuit(); Quit(seat); SharedLootRun.End("title");
                    Want(TitleNotice()==null && Told("UnsavedNotice")==0,"the ended run must not speak for the next one");
                }
                Console.WriteLine($"PASS {row}");
                return;
            case "TxQuitEnded":
                // The credits retire the run, save and go to the title only once. A held transition would leave them there.
                Stand(peer,"fixture",3); CloseWire();
                PairNativeFixture.Set<Game>(user,null,"mainGame");
                Want(Quit(peer) && Told("ApartNotice")<=0 && TitleNotice()==null,"the end of the credits was held");
                break;
            case "TxQuitUncut":
                Want(!Quit(server) && Told("ApartNotice")<=0 && TitleNotice()==null,"should wait for receipt");
                Me(server); SharedLootRun.Frame(); clockMs+=2100; SharedLootRun.Frame();
                Want(hostExits==0 && Told("CutNotice")==1 && Quit(server),"a warned second quit should leave");
                SharedLootRun.End("title");
                Want(server.Pair.Captures==captures && TitleNotice()!=null,"an unsettled cut was lost without a word");
                HostLeaves(true);
                break;
            case "TxQuitSaved":
                Want(!Quit(server) && TitleNotice()==null,"wait for the full capture");
                Settle(); Me(server); SharedLootRun.Frame();
                Want(hostExits==1 && Told("CutNotice")==0,"exit once on receipt");
                SharedLootRun.End("title");
                Want(server.Pair.Captures==captures+1 && TitleNotice()==null && Told("ApartNotice")<=0,"a settled quit needs no notice");
                HostLeaves(false);
                break;
            case "TxQuitHostFinished":
                // The host's ending finishes and saves the run, and he lands at the title. The guest never plays that ending:
                // his run is still live and his last cut is old.
                clockMs+=60000; HostLeaves(true);
                var summary=new PairSummary("",0,0,2,false,DateTimeOffset.UtcNow.ToString("O"));
                Me(peer);
                var ask=AccessTools.Method(typeof(PairNativeIO),"AnswerConfirmation");
                void Ask(bool run) => ask.Invoke(null,new object[]{new PairConfirmation(Guid.NewGuid(),new string('a',64),"host",peer.Pair.CoopId,1,run,run ? new("fixture",123,9,2,false,summary.SavedUtc) : summary),true,(Action<HeroRecord>)(_=>{})});
                Ask(false); HostLeaves(false);
                Ask(true); HostLeaves(true); // the next run of the same world saves again
                break;
            case "TxQuitOff":
                Me(server); server.Channel.Fault("test");
                Want(Told("OffNotice")==1 && Told("UnsavedNotice")==1,"the fault must say that progress is no longer saved");
                Want(Quit(server) && Told("UnsavedNotice")==2,"the quit must repeat it");
                Me(server); SharedLootRun.End("title");
                Want(server.Pair.Captures==captures && TitleNotice()!=null,"the title must say it too");
                break;
            default: SceneCase(row,captures); break;
        }
        Console.WriteLine($"PASS {row} transitions={quitTransitions} captures={server.Pair.Captures-captures} notice={TitleNotice()!=null}");
    }
}
