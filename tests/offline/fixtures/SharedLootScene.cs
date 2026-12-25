using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using HaxeProxy.Runtime;
using dc;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod;
using TwinCells.Modes.SharedLoot;
using TwinCells.Pairs;

// NET13 XFIX2B Y4. No shared save while a scene, a dialog or a popup is open: native code would refuse it (Game.prepareSave),
// and a world kept inside a boss intro has a boss that nobody can fight. Rows of SharedLootQuit, on the same two seats. The
// lines between the PCs are the product's. New product members are looked up by name, so the rows also run on an older build.
public static partial class SharedLootFix1
{
    static readonly HashSet<Seat> scenes=new(); // seats with a scene, a dialog or a popup open
    static bool nativeSaves=true; static int nativeAsked;
    static int fences,resumes;
    static bool SeatScene(ref bool __result) { __result=scenes.Contains(activeSeat); return false; }
    static readonly HashSet<Seat> popups=new(); // seats with a popup beside a downed scene, which Hook_Game_hasCinematic hides
    static bool PopupClass(ref dc.ui._ModalPopUp __result) { __result=Blank<dc.ui._ModalPopUp>(); return false; }
    static bool PopupMe(ref dc.ui.ModalPopUp __result) { __result=popups.Contains(activeSeat) ? Blank<dc.ui.ModalPopUp>() : null; return false; }
    static bool NativePrepare(ref bool __result) { nativeAsked++; __result=nativeSaves; return false; }
    static bool NativeSaveClass(ref _Save __result) { __result=Blank<_Save>(); return false; }
    // Save.save goes through the product's own hook, which takes the proven cut.
    static bool NativeSave(ref HlAction<dc.User,bool> __result) { __result=(user,only)=>WriteDeparture(user,only); return false; }

    static int ToldOfScene(bool partner)
    {
        var text=(string)AccessTools.Method(typeof(SharedLootLobby),"SceneNotice")?.Invoke(null,new object[]{false,partner});
        var queue=(System.Collections.IEnumerable)AccessTools.Field(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI),"PendingSystemMessages").GetValue(null);
        return text==null ? -1 : queue.Cast<object>().Count(m=>Get<string>(m,"Text")==text);
    }
    static void Act(Seat seat) { Me(seat); Set(quitEntry,"_netRole",seat==server ? NetRole.Host : NetRole.Client); }

    // One frame on each PC. Beside the loot lines the host's scene events reach the guest, and his frame reads them.
    static void SceneFrame(bool guest=true)
    {
        clockMs+=100;
        Act(server); SharedLootRun.Frame();
        var lines=readWire(true).Where(l=>l.StartsWith("LOOT_") || l.StartsWith("BOSSCINE|")).ToArray();
        fences+=lines.Count(l=>l.StartsWith("LOOT_FENCE|") && l.Contains("|save|")); resumes+=lines.Count(l=>l.StartsWith("LOOT_FENCE|") && l.Contains("|resume|"));
        if(!guest) return;
        Act(peer);
        foreach(var line in lines)
        {
            Deliver(peer,new[]{line});
            // A loot line waits behind an event of the world until the frame of that event has read it.
            if(line.StartsWith("BOSSCINE|")) AccessTools.Method(typeof(ModEntry),"ApplyReceivedBossCine").Invoke(quitEntry,null);
        }
        SharedLootRun.Frame();
        lines=readWire(false).Where(l=>l.StartsWith("LOOT_")).ToArray();
        Act(server); Deliver(server,lines);
    }
    static void SceneFrames(int count,bool guest=true) { for(int i=0;i<count;i++) SceneFrame(guest); }

    // Save & Quit from a pause menu that was open before the scene. The game puts the save off (Main.waitToSave), so the mod's
    // save hook never runs, and goes to the title all the same.
    static bool QuitPutOff(Seat seat,bool forced=false)
    {
        Act(seat);
        var frame=AccessTools.Field(typeof(ModEntry),"_presenceFrameStamp");
        frame.SetValue(null,(long)frame.GetValue(null)+1);
        var main=Blank<dc.Main>(); PairNativeFixture.Set(main,true,"waitToSave");
        AccessTools.Field(typeof(LobbySession),"_forcedExit")?.SetValue(null,forced);
        int before=quitTransitions;
        Hook_Main.orig_transition original=(_,_,_,_,_,_)=>quitTransitions++;
        try
        {
            AccessTools.Method(typeof(LobbySession),"OnClientLaunchTransition").CreateDelegate<Hook_Main.hook_transition>()
                (original,main,null,null,Ref<bool>.Null,null,default);
        }
        finally { AccessTools.Field(typeof(LobbySession),"_forcedExit")?.SetValue(null,false); }
        return quitTransitions!=before;
    }

    static void SceneCase(string row,long captures)
    {
        Stub(typeof(Game),"hasCinematic",typeof(SharedLootFix1),nameof(SeatScene));
        Stub(typeof(dc.ui.ModalPopUp),"get_Class",typeof(SharedLootFix1),nameof(PopupClass));
        Stub(typeof(dc.ui._ModalPopUp),"get_ME",typeof(SharedLootFix1),nameof(PopupMe));
        Props(typeof(dc.Main),"waitToSave curProcess");
        Set(quitEntry,"levelId","fixture");
        foreach(var name in new[]{"_pendingBossCineApplyByLevel","_suppressBossCineEchoByLevel","_completedBossCineLevels","_appliedBossHeroTeleportLevels"})
        {
            var field=AccessTools.Field(typeof(ModEntry),name);
            field.SetValue(quitEntry,Activator.CreateInstance(field.FieldType));
        }
        long Taken() => server.Pair.Captures-captures;
        bool Leaving(Seat seat) => Get<object>(seat.Run,"departure")!=null;
        object Tx(Seat seat) => Get<object>(seat.Run,"candidate");
        void OneSaveAfterwards(string why)
        {
            scenes.Clear(); popups.Clear(); SceneFrames(40);
            Console.WriteLine($"  scene over: captures={Taken()} fences={fences}");
            Want(Taken()==1,"exactly one save must follow the scene: "+why);
            SceneFrames(20); Want(Taken()==1,"and no second one");
        }
        // The host walks into a door in the moment of the quit. The fade is a scene, and at its end he stands in another room.
        void QuitAtTheDoor(string why)
        {
            scenes.Add(server);
            Want(!Quit(peer) && Leaving(peer),"the quit waits for the host's answer");
            SceneFrames(5); Want(Taken()==0 && Leaving(peer),"nothing is decided during the fade");
            scenes.Clear(); HostGoes(true); SceneFrames(3);
            Console.WriteLine($"  behind the door: captures={Taken()} exits={guestExits} told={Told("ApartNotice")} title={TitleNotice()!=null}");
            Want(guestExits==0 && TitleNotice()==null,why);
            Want(!Leaving(peer) && !Leaving(server) && !Get<bool>(Tx(peer),"Departing") && !Get<bool>(Tx(peer),"intakeClosed"),"he must be able to play on and pick things up");
        }
        switch(row)
        {
            case "TxQuitSceneDoor":
                SetupRooms(true);
                QuitAtTheDoor("a quit out of the shared room was lost because the host walked through a door");
                Want(Told("ApartNotice")==1 && ToldOfScene(true)==0,"and he must read once how to save");
                HostGoes(false); Meet();
                Want(!Quit(peer),"the next quit asks again"); SceneFrames(40);
                Want(Taken()==1 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && guestExits==0 && TitleNotice()==null,"together again his quit must save");
                break;
            case "TxQuitSceneDoorTwice":
                // He was warned before and has met his partner since, as he was told. The second door is no answer to a quit.
                SetupRooms(true); HostGoes(true);
                Want(!Quit(peer) && Told("ApartNotice")==1,"the first quit apart is held");
                HostGoes(false); Meet();
                QuitAtTheDoor("a player who did what the hint says was thrown out without a save");
                Want(Told("ApartNotice")==2,"he must read again how to save");
                Want(Quit(peer) && Told("ApartNotice")==2 && TitleNotice()!=null && Taken()==0,"a quit from another room leaves, as the hint says");
                break;
            case "TxQuitSceneGuestDoor":
                // The guest himself walks through a door while his quit still waits.
                SetupRooms(true); scenes.Add(server);
                Want(!Quit(peer),"the quit waits for the host's answer"); SceneFrames(3);
                GuestGoes(true); SceneFrames(3);
                Want(guestExits==0 && TitleNotice()==null && Told("ApartNotice")==1 && !Leaving(peer),"his quit out of the shared room threw him out");
                scenes.Clear(); GuestGoes(false); Meet();
                Want(!Quit(peer),"the next quit asks again"); SceneFrames(40);
                Want(Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && TitleNotice()==null,"together again his quit must save");
                break;
            case "TxQuitSceneCrossing": case "TxQuitSceneCrossingAway":
                // The host has saved, but the guest walks through a door before he reads it. He plays on, and so does the host.
                SetupRooms(true);
                Want(!Quit(peer),"the quit waits for the host's answer");
                Act(peer); Deliver(server,readWire(false).Where(l=>l.StartsWith("LOOT_")).ToArray());
                for(int i=0;i<40 && Taken()==0;i++)
                {
                    clockMs+=100; Act(server); SharedLootRun.Frame();
                    var lines=readWire(true).Where(l=>l.StartsWith("LOOT_")).ToArray();
                    if(Taken()!=0) break; // the answer is on its way
                    Act(peer); Deliver(peer,lines); SharedLootRun.Frame();
                    lines=readWire(false).Where(l=>l.StartsWith("LOOT_")).ToArray(); Act(server); Deliver(server,lines);
                }
                Want(Taken()==1 && Get<bool>(Get<object>(server.Run,"departure"),"Saved") && !Get<bool>(Get<object>(peer.Run,"departure"),"Saved"),"the host has saved and the guest does not know");
                GuestGoes(true); SceneFrames(3);
                Want(guestExits==0 && !Leaving(peer) && TitleNotice()==null,"the guest stays in the run");
                if(row=="TxQuitSceneCrossingAway")
                {
                    // And he stays in the other room. The host must not stand before loot that he cannot take for as long.
                    SceneFrames(100);
                    Console.WriteLine($"  apart: departure={Leaving(server)} pickups held={Get<bool>(Tx(server),"Departing")}");
                    Want(!Leaving(server) && !Get<bool>(Tx(server),"Departing"),"the host still waits for the exit of a guest who plays on");
                }
                GuestGoes(false); Meet(); SceneFrames(3);
                Act(server); PairNativeIO.Save((_,_)=>throw new Exception("unsettled native save"),game.user,false); SceneFrames(40);
                Console.WriteLine($"  a later checkpoint: captures={Taken()}");
                Want(Taken()==2,"the host could not save any more after the answer that nobody read");
                Want(!Quit(peer),"the next quit asks again"); SceneFrames(40);
                Want(Taken()==3 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && guestExits==0 && TitleNotice()==null,"and it must save");
                break;
            case "TxQuitSceneBack":
                // He was told to meet his partner. He comes back through the door and quits at once, and the link hands over all of it together.
                SetupRooms(true); GuestGoes(true); SceneFrames(3);
                Want(server.Channel.Alone,"the host plays alone");
                GuestStands(false); SeatOn(peer); OpenWire(); Act(peer); SharedLootRun.Frame();
                Want(!Quit(peer) && Leaving(peer),"the quit waits for the host's answer");
                Act(peer); SharedLootRun.Frame();
                var together=readWire(false).Where(l=>l.StartsWith("LOOT_")).ToArray();
                Console.WriteLine($"  together: {string.Join(" ",together.Select(l=>l.Split((char)124)[0]))}");
                Marker(peer); Act(server); Deliver(server,together);
                Want(Leaving(server) && server.Channel.Alone,"the quit is there before the host has counted him in again");
                SceneFrames(40);
                Want(Taken()==1 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && TitleNotice()==null,"both stand in one room, and the quit was lost");
                break;
            case "TxQuitScenePopup":
                // The host lies on the floor. That is no scene (Hook_Game_hasCinematic), but the game saves nothing beside a popup.
                popups.Add(server);
                Want(!Quit(peer),"the quit waits for the host's answer"); SceneFrames(30);
                Console.WriteLine($"  popup open: captures={Taken()} told={ToldOfScene(true)}");
                Want(Taken()==0,"a world was saved beside an open popup");
                Want(guestExits==0 && ToldOfScene(true)==1,"the guest must stay in the run and read why");
                OneSaveAfterwards("the guest asked for it");
                break;
            case "TxQuitSceneAlone":
                // The guest has left without a cut. No save can follow the scene, so there is nothing to wait for.
                Stand(peer,"fixture",3); CloseWire();
                Want(!Quit(peer) && Quit(peer),"the guest has left");
                AccessTools.Field(typeof(PairExchange),"PartnerLeft").SetValue(server.Net.CurrentPairLink.Worker.Current,true);
                Me(server); LobbySession.PairReturnToTitle(); SharedLootRun.Frame(); QuietQuit();
                Want(hostExits==0,"the host plays on alone");
                scenes.Add(server);
                Want(QuitPutOff(server) && ToldOfScene(false)==0,"a host without a partner was told to wait for a save that cannot come");
                Me(server); SharedLootRun.End("title");
                Want(TitleNotice()!=null && Taken()==0,"the title must say that nothing was saved");
                break;
            case "TxPickerMenuQuitHost":
                Want(!Quit(peer),"the guest waits for the host");
                SceneFrames(65); // longer than the old five-second forced exit, no cinematic or popup
                Console.WriteLine($"LAST3 open swap captures={Taken()} exits={guestExits} told={ToldOfScene(true)}");
                Want(!pickerMenu.destroyed && Taken()==0 && guestExits==0 && TitleNotice()==null && ToldOfScene(true)==1 &&
                    !Leaving(peer) && !Leaving(server) && !Get<bool>(Tx(peer),"Departing") && !Get<bool>(Tx(peer),"intakeClosed"),
                    "first quit must warn and restore control");
                Want(SharedLootLobby.SceneNotice(false,true).Contains("swap"),"warning must mention the swap");
                Quit(peer); SceneFrames(32);
                Want(Taken()==0 && guestExits==1 && TitleNotice()!=null && ToldOfScene(true)==1,"second quit leaves unsaved once");
                break;
            case "TxQuitSceneHost":
                // The guest has read his boss intro, the host still reads. Every step the guest needs is on the wire.
                scenes.Add(server);
                Want(!Quit(peer),"the quit waits for the host's answer");
                SceneFrames(30);
                Console.WriteLine($"  scene open: captures={Taken()} exits={guestExits} told={ToldOfScene(true)} departing={Leaving(peer)} clock={clockMs}");
                Want(Taken()==0,"a world was saved in the middle of the host's scene");
                Want(guestExits==0 && TitleNotice()==null && ToldOfScene(true)==1,"the guest must stay in the run and read why");
                Want(!Leaving(peer) && !Leaving(server) && !Get<bool>(Tx(peer),"Departing") && !Get<bool>(Tx(peer),"intakeClosed"),"he must be able to play on and pick things up");
                OneSaveAfterwards("the guest asked for it");
                Want(!Quit(peer),"the next quit asks again");
                SceneFrames(40);
                Want(Taken()==2 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && ToldOfScene(true)==1 && TitleNotice()==null,"after the scene his quit must save");
                break;
            case "TxQuitSceneShort":
                // The fade between two rooms is a scene too. The quit just waits for it.
                scenes.Add(server);
                Want(!Quit(peer),"the quit waits for the host's answer");
                SceneFrames(12); Want(Taken()==0,"a world was saved inside a scene");
                scenes.Clear(); SceneFrames(30);
                Want(Taken()==1 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved") && ToldOfScene(true)<=0 && guestExits==0 && TitleNotice()==null,"the same quit must save as soon as the scene is over");
                break;
            case "TxQuitSceneTwice":
                scenes.Add(server);
                Quit(peer); SceneFrames(30);
                Want(guestExits==0 && ToldOfScene(true)==1,"the first quit is held");
                Quit(peer); SceneFrames(30);
                Console.WriteLine($"  second quit: captures={Taken()} exits={guestExits} clock={clockMs}");
                Want(guestExits==1 && TitleNotice()!=null && ToldOfScene(true)==1,"the second quit must leave before the 5 s limit and say that nothing was saved");
                Want(Taken()==0,"without a save");
                // His EXIT. Nobody is left who could answer a cut, so none may open after the scene.
                AccessTools.Field(typeof(PairExchange),"PartnerLeft").SetValue(server.Net.CurrentPairLink.Worker.Current,true);
                RefusedExit();
                scenes.Clear(); fences=0; SceneFrames(20,guest:false);
                Want(Taken()==0 && fences==0,"the host alone opened a cut");
                break;
            case "TxQuitSceneBegins":
                // The scene opens between the host's cut and the guest's answer to it.
                Want(!Quit(peer),"the quit waits for the host's answer");
                for(int i=0;i<20 && fences==0;i++) SceneFrame();
                Want(fences==1 && Taken()==0,"the host has asked for the guest's hero");
                scenes.Add(server); SceneFrames(30);
                Console.WriteLine($"  scene open: captures={Taken()} resumes={resumes} told={ToldOfScene(true)}");
                Want(Taken()==0,"a cut that began before the scene saved a world inside it");
                Want(resumes==1 && !Get<bool>(Tx(server),"closingSave") && !Get<bool>(Tx(peer),"closingSave"),"the open cut must let the pickups go");
                Want(guestExits==0 && ToldOfScene(true)==1,"and the guest must read why");
                OneSaveAfterwards("the request outlives the scene");
                break;
            case "TxQuitSceneCheckpoint":
                // The game asked for this save just before the scene (Main.writeSave, for example at the entry of a floor).
                Act(server); PairNativeIO.Save((_,_)=>throw new Exception("unsettled native save"),game.user,false);
                Want(Get<bool>(server.Run,"saveRequested"),"the checkpoint is asked for");
                scenes.Add(server); SceneFrames(40);
                Console.WriteLine($"  scene open: captures={Taken()} fences={fences}");
                Want(Taken()==0,"a checkpoint settled in the middle of the host's scene");
                Want(fences==0 && !Get<bool>(Tx(server),"closingSave"),"no cut may stand open and hold the pickups back");
                Want(ToldOfScene(true)==0 && ToldOfScene(false)==0,"nobody quits, so nobody is told");
                OneSaveAfterwards("the game asked for it");
                break;
            case "TxQuitSceneOwnGuest": case "TxQuitSceneOwnHost":
                var seat=row=="TxQuitSceneOwnHost" ? server : peer;
                scenes.Add(seat);
                Stand(seat==server ? peer : server,"fixture",3); // one hint is enough, whatever else stands in the way
                Want(!QuitPutOff(seat) && ToldOfScene(false)==1 && TitleNotice()==null,"the game puts the save off, so the first quit must stay in the run and say how to save");
                Want(QuitPutOff(seat) && ToldOfScene(false)==1 && Told("ApartNotice")==0,"the second one must leave");
                if(seat==server) { Me(server); SharedLootRun.End("title"); }
                Want(TitleNotice()!=null && Taken()==0,"and say that nothing was saved");
                break;
            case "TxQuitSceneBoth":
                // He has waited for the end of his own scene, as he was told. Then he reads about the one of his partner.
                scenes.Add(peer); scenes.Add(server);
                Want(!QuitPutOff(peer) && ToldOfScene(false)==1,"the first quit is held");
                scenes.Remove(peer);
                Want(!Quit(peer),"the next quit waits for the host's answer"); SceneFrames(30);
                Want(guestExits==0 && ToldOfScene(true)==1 && TitleNotice()==null,"a quit that nobody has warned him about took him out without a save");
                Quit(peer); SceneFrames(30);
                Want(guestExits==1 && TitleNotice()!=null && Taken()==0,"the third one leaves");
                break;
            case "TxQuitSceneForced":
                // A lost link or a restart that failed takes the player out. An autosave that waits for the end of a scene is no quit.
                scenes.Add(peer);
                Want(QuitPutOff(peer,forced:true) && ToldOfScene(false)<=0,"an exit of the mod was held");
                break;
            case "TxQuitSceneNative":
                // Every save of a cut asks the game once more. No scene is open, and the game still refuses.
                Stub(typeof(Save),"get_Class",typeof(SharedLootFix1),nameof(NativeSaveClass));
                Stub(typeof(_Save),"get_save",typeof(SharedLootFix1),nameof(NativeSave));
                Stub(typeof(dc.User),"prepareSave",typeof(SharedLootFix1),nameof(NativePrepare));
                Hooks.Unpatch(AccessTools.Method(typeof(SharedLootRun),"RetrySave"),HarmonyPatchType.Prefix,Hooks.Id); // last: it keeps the getters it inlines
                nativeSaves=false;
                Quit(peer); SceneFrames(40);
                Console.WriteLine($"  refused: captures={Taken()} asked={nativeAsked} fences={fences} told={ToldOfScene(true)}");
                Want(Taken()==0,"a world was saved that the game had refused");
                Want(nativeAsked==1 && ToldOfScene(true)==1 && guestExits==0,"one question, one answer to the guest");
                nativeSaves=true;
                Quit(peer); SceneFrames(40);
                Want(Taken()==1 && nativeAsked==2 && Get<bool>(Get<object>(peer.Run,"departure"),"Saved"),"the next quit must save, prepared by the game");
                break;
            default: throw new Exception(row);
        }
    }
}