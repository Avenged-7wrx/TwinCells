namespace DeadCellsMultiplayerMod
{
    internal sealed class WorkerCommand
    {
        [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
        public long ReplayReceipt { get; set; }
        public string Type { get; set; } = string.Empty;
        public ulong SteamId { get; set; }
        public int Channel { get; set; }
        public string SendType { get; set; } = string.Empty;
        public string Payload { get; set; } = string.Empty;
    }

    // Local pipe only. One delta per reporting interval or ordered fence.
    internal sealed class WorkerTraffic
    {
        public long SentLines, SentPackets, SentBytes, ReceivedLines, ReceivedBytes;
    }

    internal sealed class WorkerEvent
    {
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public WorkerTraffic? Traffic { get; set; }
        public string Type { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string Error { get; set; } = string.Empty;
        public ulong SteamId { get; set; }
        public int Channel { get; set; }
        public string Payload { get; set; } = string.Empty;
        public ulong LobbyId { get; set; }
        public string LobbyCode { get; set; } = string.Empty;
        public string HostIp { get; set; } = string.Empty;
        public int HostPort { get; set; }
        public string PersonaName { get; set; } = string.Empty;
    }

    internal static class WorkerCommandTypes
    {
        public const string Send = "send";
        public const string ConfirmWrites = "confirmWrites";
        public const string ClosePeer = "closePeer";
        public const string SetRichPresence = "setRichPresence";
        public const string ClearRichPresence = "clearRichPresence";
        public const string Stop = "stop";
        public const string JoinLobby = "joinLobby";
    }

    internal static class WorkerEventTypes
    {
        public const string Traffic = "traffic";
        public const string ReliableWriteFailed = "reliableWriteFailed";
        public const string WritesConfirmed = "writesConfirmed";
        public const string ReplayProgress = "replayProgress";
        public const string Ready = "ready";
        public const string Packet = "packet";
        public const string PeerClosed = "peerClosed";
        public const string SessionFail = "sessionFail";
        public const string LobbyLost = "lobbyLost";
        public const string Warning = "warn";
        public const string Error = "error";
    }
}
