using System.Net;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private static int s_menuExitWarmupQueued;

        private IPEndPoint BuildEndpoint(string ipText, int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            if (!IPAddress.TryParse(ipText, out var ip))
            {
                ip = IPAddress.Loopback;
            }
            return new IPEndPoint(ip, port);
        }

        /// <summary>
        /// Hosting binds EVERY interface. Binding the address typed in the menu meant the default
        /// 127.0.0.1 produced a loopback-only listener, so no second machine could ever connect
        /// over LAN, VPN or a forwarded port — the IP field is what a joining CLIENT dials, not
        /// what the host binds. IPAddress.Any covers loopback (same-PC testing), LAN, VPN and WAN
        /// from a single listener.
        /// </summary>
        private static IPEndPoint BuildHostBindEndpoint(int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            return new IPEndPoint(IPAddress.Any, port);
        }

        public void StartHostFromMenu(string ipText, int port)
        {
            var ep = BuildHostBindEndpoint(port);
            StartHostWithEndpoint(ep);
        }

        public void StartClientFromMenu(string ipText, int port)
        {
            var ep = BuildEndpoint(ipText, port);
            StartClientWithEndpoint(ep);
        }

        internal void StartSteamHostFromMenu(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            StartHostWithSteamTransport(hostPort, visibility);
        }

        public void StartSteamClientFromMenu(ulong hostSteamId)
        {
            StartClientWithSteamTransport(hostSteamId);
        }

        internal void DetachForSteamReplacement()
        {
            if (!_ready || _net == null) return;
            LobbySession.EndNetworkSession(LobbySession.SessionExit.Replacement);
        }

        private void StartNetworkNode(NetRole role, Action create)
        {
            if (_net != null || LobbySession.NetRef != null || _netRole != NetRole.None)
                LobbySession.EndNetworkSession(LobbySession.SessionExit.Replacement);
            else
                ResetNetworkState();
            LobbySession.ResetHostDisconnectCountdown();
            try
            {
                create();
                // The factory starts receive loops. Publish before any UI work so early callbacks see their owner.
                LobbySession.NetRef = _net;
                _netRole = role;
                if (role == NetRole.Client) SetClientLevelReadAheadHooks(true);
                LobbySession.SetRole(role);
                ConnectionUI.NotifyConnectionsChanged();
            }
            catch
            {
                LobbySession.EndNetworkSession(LobbySession.SessionExit.RemoteDisconnect);
                throw;
            }
        }

        private void StartHostCore(Action createHost) => StartNetworkNode(NetRole.Host, createHost);

        private void StartHostWithEndpoint(IPEndPoint ep)
        {
            if (TwinCells.Pairs.PairMode.Enabled) LobbySession.OpenPairLanIdentity().Dispose();
            StartHostCore(() => _net = NetNode.CreateHost(Logger, ep));
            var lep = _net?.ListenerEndpoint;
            if (lep != null)
                Logger.Information($"[NetMod] Host listening at {lep.Address}:{lep.Port}");
            LogHostJoinAddresses(ep.Port);
        }

        /// <summary>
        /// Logs exactly what a joining player should type. Without this, a LAN/port-forward host
        /// has no in-game way to discover which address to share or which port to forward.
        /// </summary>
        private void LogHostJoinAddresses(int port)
        {
            try
            {
                var addresses = new List<string>();
                foreach (var addr in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(addr))
                        continue;
                    addresses.Add(addr.ToString());
                }

                if (addresses.Count > 0)
                {
                    Logger.Information(
                        "[NetMod] Same-network players join at: {Addresses} (port {Port})",
                        string.Join(" or ", addresses),
                        port);
                }
                else
                {
                    Logger.Information(
                        "[NetMod] No LAN IPv4 address detected; only same-PC joins (127.0.0.1:{Port}) will work",
                        port);
                }

                Logger.Information(
                    "[NetMod] Over the internet: forward TCP port {Port} to this PC, then share your public IP",
                    port);
            }
            catch (Exception ex)
            {
                Logger.Debug("[NetMod] Could not enumerate local addresses: {Message}", ex.Message);
            }
        }

        private void StartClientCore(Action createClient)
        {
            var main = dc.Main.Class.ME;
            if (main?.user != null)
                GameDataSync.RestoreOriginalUserState(main.user, true);
            StartNetworkNode(NetRole.Client, createClient);
        }

        private void StartClientWithEndpoint(IPEndPoint ep)
        {
            if (TwinCells.Pairs.PairMode.Enabled) LobbySession.OpenPairLanIdentity().Dispose();
            StartClientCore(() => _net = NetNode.CreateClient(Logger, ep));
            Logger.Information($"[NetMod] Client connecting to {ep.Address}:{ep.Port}");
        }

        private void StartHostWithSteamTransport(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam host start rejected: OnGameEndInit not yet run");
                return;
            }
            StartHostCore(() => _net = NetNode.CreateSteamHost(Logger, hostPort, visibility));
            var lobby = _net?.HostLobbyResult;
            if (lobby?.Success == true)
            {
                Logger.Information(
                    "[NetMod] Host started with Steam P2P transport lobbyId={LobbyId}",
                    lobby.LobbyId);
            }
            else
            {
                Logger.Warning(
                    "[NetMod] Steam host worker/lobby did not start: {Error}",
                    lobby?.Error ?? "No worker startup result");
            }
        }

        private void StartClientWithSteamTransport(ulong hostSteamId)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam client start rejected: OnGameEndInit not yet run");
                return;
            }
            StartClientCore(() => _net = NetNode.CreateSteamClient(Logger, hostSteamId));
            Logger.Information("[NetMod] Client connecting via Steam P2P to hostSteamId={HostSteamId}", hostSteamId);
        }

        public void StopNetworkFromMenu() => LobbySession.StopNetworkFromMenu();

        internal static void ReleaseSessionOwner(bool processExit)
        {
            var entry = Instance;
            var entryRole = entry?._netRole ?? NetRole.None;
            var lobbyRole = LobbySession.CurrentRole;
            var node = LobbySession.NetRef ?? _net;
            try
            {
                // Dispose captures the current Steam lobby for the admitted final control write.
                // Its identity fence must remain published until it has sealed the transport.
                node?.Dispose();
            }
            finally
            {
                LobbySession.NetRef = null;
                _net = null;
                if (entry != null)
                {
                    entry._netRole = NetRole.None;
                    entry._levelStructForGraphSync = null;
                    entry._levelStructForGraphSyncLevelId = string.Empty;
                }
                LobbySession.SetRole(NetRole.None);
                // A failed factory or a title handoff can own only a transport. Such a node
                // never installed gameplay state. Touching the hero, mobs and native settings
                // here would initialize them on the menu thread just to tear them down.
                GameDataSync.Seed = 0;
                if (processExit || entry == null || (entryRole == NetRole.None && lobbyRole == NetRole.None))
                    GameDataSync.ClearSessionWorldState();
                else
                {
                    try
                    {
                        if (entryRole == NetRole.Client || lobbyRole == NetRole.Client)
                        {
                            var user = dc.Main.Class?.ME?.user ?? entry.game?.user;
                            if (user != null) GameDataSync.RestoreOriginalUserState(user, clearRemote: true);
                            else MainThreadPump.EnqueueCriticalMainThreadCoalesced("game:restore-original-user", () =>
                            {
                                if (LobbySession.NetRef == null && dc.Main.Class?.ME?.user is { } local)
                                    GameDataSync.RestoreOriginalUserState(local, clearRemote: true);
                            });
                        }
                    }
                    finally
                    {
                        entry.ResetNetworkState();
                    }
                }
            }
        }
    }
}
