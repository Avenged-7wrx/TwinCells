using System;
using System.Collections.Generic;
using TwinCells.Difficulty;
using TwinCells.Modes.SharedLoot;

// Lobby strings in the game's language. The current language is read live (dc.Lang.Class.LANG, canonical ids:
// en fr de es-es es pl it ru pt tr zh ko zh-tw ja; workshop ids look like "<code>:<item>"). Our own table has
// en, ru and es; every other language uses en for our own words. Generic words take the game's own translation
// (French msgids, present in all 13 shipped .mo files) so they match the rest of the game's UI.
// Keep every string inside the game fonts' glyph sets: no em dash, ellipsis, NBSP, bullets or check marks.
public static class LobbyText
{
    static readonly Dictionary<string,(string En,string Ru,string Es)> T=new()
    {
        ["title"]=("Co-op lobby","Кооп-лобби","Sala cooperativa"),
        ["players"]=("Players: {0} of 2","Игроков: {0} из 2","Jugadores: {0} de 2"),
        ["hostedBy"]=("Host: {0}","Хост: {0}","Anfitrión: {0}"),
        ["waiting"]=("Waiting for player","Ожидание игрока","Esperando a otro jugador"),
        ["connecting"]=("Connecting","Подключение","Conectando"),
        ["ready"]=("Ready","Готов","Listo"),
        ["playing"]=("In a run","В забеге","En partida"),
        ["notReady"]=("Not ready","Не готов","No listo"),
        ["readyYes"]=("Ready: yes","Готов: да","Listo: sí"),
        ["readyNo"]=("Ready: no","Готов: нет","Listo: no"),
        ["host"]=("Host","Хост","Anfitrión"),
        ["hostYou"]=("Host (you)","Хост (вы)","Anfitrión (tú)"),
        ["you"]=("You","Вы","Tú"),
        ["player2"]=("Player 2","Игрок 2","Jugador 2"),
        ["color"]=("Colour","Цвет","Color"),
        ["colorTaken"]=("Colour taken by {0}","Цвет занят: {0}","{0} ya usa este color"),
        ["colorPending"]=("Waiting for the host","Ждём ответа хоста","Esperando al anfitrión"),
        ["colorUnsupported"]=("Your partner's game has no colour choice","У друга нет выбора цвета","Tu compañero no puede elegir el color"),
        ["lobbyFull"]=("Lobby is full","Лобби заполнено","Sala llena"),
        ["lobbyFullText"]=("Only 2 players can play in this game.","В этой игре могут играть только 2 игрока.","Solo pueden jugar dos personas."),
        ["lobbyFullHost"]=("A third player tried to join: the lobby is full","Третий игрок пытался подключиться: лобби заполнено","Un tercer jugador intentó entrar en la sala llena"),
        ["newGame"]=("New game","Новая игра","Nueva partida"),
        ["disconnect"]=("Disconnect","Отключиться","Desconectar"),
        ["invite"]=("Invite friends","Пригласить друзей","Invitar"),
        ["hostMode"]=("Host mode: {0}","Режим хоста: {0}","Modo del anfitrión: {0}"),
        ["allReady"]=("Both players are ready","Оба готовы, можно запускать","Ambos estáis listos"),
        ["notAllReady"]=("Launch unlocks when both players are ready","Запуск откроется, когда оба будут готовы","Para empezar, ambos debéis estar listos"),
        ["waitHost"]=("Waiting for the host to launch","Ждём, пока хост запустит игру","Esperando a que el anfitrión empiece"),
        ["hostPlays"]=("The host is in a run. You go on together when he is back.","Хост в забеге. Вы продолжите вместе, когда он вернётся.","El anfitrión está jugando. Podréis seguir juntos cuando vuelva."),
        ["hostSlot"]=("The host plays without pair progress. Leave for manual slots to join him.","Хост играет без прогресса пары. Чтобы войти к нему, выйдите к ручным слотам.","El anfitrión juega sin progreso en pareja. Ve a las ranuras manuales para unirte."),
        ["hostSave"]=("The host continues his own save alone. Ask him for a new run or pair progress.","Хост один продолжает своё сохранение. Нужен новый забег или прогресс пары.","El anfitrión sigue su partida en solitario. Pídele una nueva o progreso en pareja."),
        ["hostJoin"]=("The host is in a run. You join him as soon as his world is ready.","Хост в забеге. Вы войдёте, как только его мир будет готов.","El anfitrión está jugando. Te unirás cuando su mundo esté listo."),
        ["toggleReady"]=("Toggle your ready state","Переключить свою готовность","Cambiar tu estado"),
        ["saveSlotHelp"]=("Co-op save slot","Слот сохранения для кооператива","Ranura de guardado cooperativo"),
        ["backHelp"]=("Close the lobby","Закрыть лобби","Cerrar la sala"),
        ["disconnectHelp"]=("Leave and return to join options","Выйти и вернуться к подключению","Salir y volver a las opciones de conexión"),
        ["continueHelp"]=("Continue the shared run","Продолжить общий забег","Continuar la partida compartida"),
        ["customHelp"]=("Configure and launch custom mode","Настроить и запустить особый режим","Configurar e iniciar el modo personalizado"),
        ["inviteHelp"]=("Open the Steam friends list","Открыть список друзей Steam","Ver los amigos de Steam"),
        ["codeHelp"]=("Click to copy the code","Нажмите, чтобы скопировать код","Haz clic para copiar el código"),
        // gamepad and keyboard
        ["codeCopy"]=("Copy the lobby code","Скопировать код лобби","Copiar el código de la sala"),
        ["leaveHow"]=("{0}: confirm, or hold Cancel","{0}: подтвердите или удерживайте отмену","{0}: confirma o mantén pulsado Cancelar"),
        ["padEdit"]=("Up and down change the character, left and right move. A blank is removed.",
            "Вверх и вниз меняют символ, влево и вправо двигают. Пустой символ удаляется.","Arriba y abajo cambian el carácter. Izquierda y derecha mueven el cursor. El espacio borra."),
        ["colorUnavailable"]=("Colour not available now","Цвет сейчас недоступен","Color no disponible"),
        ["code"]=("Lobby code: {0}","Код лобби: {0}","Código: {0}"),
        ["codeCopied"]=("Code copied","Код скопирован","Código copiado"),
        ["color.ember"]=("Orange","Оранжевый","Naranja"),
        ["color.ice"]=("Turquoise","Бирюзовый","Turquesa"),
        ["color.violet"]=("Violet","Фиолетовый","Violeta"),
        ["color.moss"]=("Green","Зелёный","Verde"),
        ["color.rose"]=("Pink","Розовый","Rosa"),
        ["color.azure"]=("Blue","Синий","Azul"),
        // the other Multiplayer pages (UI part, LobbyUiPageRules keys)
        ["mpTitle"]=("Co-op multiplayer","Кооператив","Multijugador cooperativo"),
        ["mpSub"]=("Host a game or join a friend over LAN or Steam","Создайте игру или подключитесь к другу по LAN или Steam","Crea una partida o únete a un amigo por LAN o Steam"),
        ["hostGame"]=("Host game","Создать игру","Crear partida"),["hostGameHelp"]=("Start a co-op session","Начать кооперативную сессию","Iniciar una sesión cooperativa"),
        ["joinGame"]=("Join game","Подключиться","Unirse"),["joinGameHelp"]=("Join a friend's game","Войти в игру друга","Unirse a la partida de un amigo"),
        ["backToTitle"]=("Return to the main menu","Вернуться в главное меню","Volver al menú principal"),
        ["hostOptions"]=("Host a game","Создание игры","Crear partida"),
        ["hostOptionsSub"]=("LAN uses IP and port. Steam uses friends or a lobby code.","LAN: по IP и порту. Steam: друзья или код лобби.","Usa IP y puerto por LAN. En Steam, usa amigos o un código de sala."),
        ["lanHost"]=("LAN","LAN","LAN"),["lanHostHelp"]=("Host by IP and port","Игра по IP и порту","Crear partida con IP y puerto"),
        ["steamHost"]=("Steam","Steam","Steam"),["steamHostHelp"]=("Choose who can find the lobby","Выбрать, кто найдёт лобби","Elegir quién puede ver la sala"),
        ["backToMp"]=("Back to the co-op menu","Назад в меню кооператива","Volver al menú cooperativo"),
        ["steamVis"]=("Steam lobby","Лобби в Steam","Sala de Steam"),
        ["steamVisSub"]=("Friends only stays private. Public gives a lobby code to share.","Только друзья: закрытое лобби. Публичное: с кодом для входа.","Solo amigos limita el acceso. Una sala pública da un código para compartir."),
        ["steamFriends"]=("Friends only","Только друзья","Solo amigos"),["steamFriendsHelp"]=("Your Steam friends can see it","Лобби видят только друзья в Steam","Solo tus amigos de Steam pueden ver la sala"),
        ["steamPublic"]=("Public","Публичное","Pública"),["steamPublicHelp"]=("Open lobby with a code to share","Открытое лобби с кодом для входа","Abrir una sala con un código para compartir"),
        ["backToHost"]=("Back to the hosting options","Назад к способам создания","Volver a las opciones de creación"),
        ["joinTitle"]=("Join a game","Подключение","Unirse a una partida"),
        ["joinSubFriends"]=("Friends hosting right now are listed below","Ниже друзья, которые сейчас создали игру","Aquí tienes a los amigos con partidas abiertas"),
        ["joinSubNone"]=("No friend is hosting right now. The list refreshes by itself.","Сейчас никто из друзей не создал игру. Список обновляется сам.","Ningún amigo tiene una partida abierta. La lista se actualiza sola."),
        ["lanJoin"]=("LAN","LAN","LAN"),["lanJoinHelp"]=("Connect by IP and port","По IP и порту","Conectar por IP y puerto"),
        ["steamOverlay"]=("Steam friends","Друзья Steam","Amigos de Steam"),["steamOverlayHelp"]=("Open the Steam friends list","Открыть друзей в Steam","Abrir la lista de amigos de Steam"),
        ["codeJoin"]=("Lobby code","Код лобби","Código de sala"),["codeJoinHelp"]=("Code from the clipboard","Код из буфера обмена","Usar el código del portapapeles"),
        ["joinFriend"]=("Join","Войти","Unirse"),["joinFriendHelp"]=("Join this friend's Steam lobby","Войти в лобби друга в Steam","Unirse a la sala de este amigo en Steam"),
        ["noFriendLobbies"]=("No friend lobbies yet","Пока нет лобби друзей","No hay salas de amigos"),
        ["pageOf"]=("{0} / {1}","{0} / {1}","{0} / {1}"),["pagePrev"]=("Previous page","Предыдущая страница","Página anterior"),["pageNext"]=("Next page","Следующая страница","Página siguiente"),
        ["backToJoin"]=("Back to the join options","Назад к способам подключения","Volver a las opciones de conexión"),
        ["lanHostTitle"]=("LAN game: host","Игра по LAN: хост","Crear partida por LAN"),
        ["lanHostSub"]=("Tell the other player your IP and port (same network)","Сообщите другому игроку свой IP и порт (одна сеть)","Indica tu IP y puerto al otro jugador de la misma red"),
        ["lanJoinTitle"]=("LAN game: join","Игра по LAN: подключение","Unirse por LAN"),
        ["lanJoinSub"]=("Enter the host's IP and port, then connect","Введите IP и порт хоста и подключитесь","Introduce la IP y el puerto del anfitrión y conecta"),
        ["fieldUser"]=("Player name","Имя игрока","Nombre del jugador"),["fieldIp"]=("IP address","IP-адрес","Dirección IP"),["fieldPort"]=("Port","Порт","Puerto"),
        ["editUser"]=("Change your name","Изменить имя","Cambiar tu nombre"),["editIp"]=("Change the IP address","Изменить IP-адрес","Cambiar la dirección IP"),["editPort"]=("Change the port","Изменить порт","Cambiar el puerto"),
        ["startHost"]=("Host","Создать","Crear"),["startHostHelp"]=("Start hosting","Начать игру как хост","Crear la partida"),
        ["connect"]=("Connect","Подключиться","Conectar"),["connectHelp"]=("Connect to the host","Подключиться к хосту","Conectar con el anfitrión"),
        // fallbacks for the game words below, used only when the game has no translation
        ["back"]=("Back","Назад","Atrás"),["continue"]=("Continue","Продолжить","Continuar"),["normalMode"]=("Normal mode","Нормальный режим","Modo normal"),
        ["customMode"]=("Custom mode","Особый режим","Modo personalizado"),["slot"]=("Slot {0}","Слот {0}","Ranura {0}"),
    };
    // our key -> the game's French msgid
    static readonly Dictionary<string,string> Game=new()
    {
        ["back"]="Retour",["continue"]="Continuer",["normalMode"]="Mode normal",["customMode"]="Mode personnalisé",
    };

    public static string Lang
    {
        get
        {
            try
            {
                var s=dc.Lang.Class.LANG?.ToString()??"en";
                int colon=s.IndexOf(':');if(colon>0)s=s.Substring(0,colon);
                return s.ToLowerInvariant();
            }
            catch{return "en";}
        }
    }
    internal static bool Spanish=>Lang is "es" or "es-es";
    public static bool Russian=>Lang=="ru";

    // The rules also run outside the UI. Keep the live language lookup here.
    internal static string LootName(int mode,bool russian) => Spanish
        ? (mode==(int)LootMode.SharedLoot?"Botín compartido":"Estándar") : SharedLootLobby.Name(mode,russian);

    internal static string DifficultyName(CoopDifficulty level,bool russian) => Spanish ? level switch
    {
        CoopDifficulty.Easy=>"Fácil", CoopDifficulty.Normal=>"Normal", CoopDifficulty.Hard=>"Difícil",
        _=>"Fácil (partida antigua)"
    } : CoopDifficultyRules.SavedName(level,russian);

    internal static string DifficultyText(string key,bool russian,params object[] args)
    {
        if(!Spanish)return CoopDifficultyRules.Text(key,russian,args);
        var format=key switch
        {
            "difficulty"=>"Dificultad: {0}",
            "diffNew"=>"Dificultad (nueva partida): {0}",
            "diffHelp"=>"Salud enemiga x{0}, daño enemigo x{1}. Pulsa para cambiar.",
            "diffScope"=>"Los campos de fuerza, pilones y bombas de jefes conservan su salud.",
            "diffSyncOff"=>"El ajuste de salud requiere sincronizar enemigos.",
            "diffContinue"=>"Se conserva la dificultad: {0}",
            "diffClient"=>"El anfitrión elige la dificultad",
            "diffLocked"=>"Fija para esta partida",
            "diffChanged"=>"El anfitrión eligió la dificultad {0}. Pulsa Listo otra vez.",
            "diffRun"=>"Dificultad: {0} (salud enemiga x{1}, daño enemigo x{2})",
            _=>throw new ArgumentOutOfRangeException(nameof(key))
        };
        return string.Format(System.Globalization.CultureInfo.GetCultureInfo("es-ES"),format,args);
    }

    public static string Get(string key)
    {
        if(Game.TryGetValue(key,out var msgid)){var g=GameString(msgid);if(g!=null)return g;}
        if(!T.TryGetValue(key,out var v))return key;
        return Lang switch { "ru" => v.Ru, "es" or "es-es" => v.Es, _ => v.En };
    }
    public static string Format(string key,params object[] args)
    {
        if(key=="slot"&&args.Length==1)
        {
            var g=GameString("Slot ::index::");
            if(g!=null&&g.Contains("::index::"))return g.Replace("::index::",Convert.ToString(args[0]));
        }
        try{return string.Format(Get(key),args);}catch{return Get(key);}
    }
    // The game's translation of a French msgid, or null when this language has none.
    public static string GameString(string msgid)
    {
        try
        {
            var s=ModCore.Modules.GetText.Instance.GetString(msgid);
            if(string.IsNullOrEmpty(s))return null;
            if(s==msgid&&Lang!="fr")return null;    // missing keys come back unchanged
            return s;
        }
        catch{return null;}
    }
}
