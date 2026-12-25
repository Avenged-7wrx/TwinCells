using TwinCells.Network;

public sealed partial class NetNode
{
    // Frozen with the session. A handler that becomes ready later cannot leave the two ends with different sets.
    private readonly Extension113 _extensionOffer = Extensions113.Offer(BuildWelcomeLine);

    // Guest only. The host keeps each guest's set on its connection object.
    private volatile Extension113 _hostExtensions;

    private string HelloOffer() => Extensions113.Append(BuildHelloLine(), _extensionOffer);
    private string WelcomeOffer() => Extensions113.Append(BuildWelcomeLine(), _extensionOffer);

    // The CSF prefixes on TryValidateHandshakeLine check the end of the build field, so the tail has to go first.
    // `line` itself stays as received: the capability observers behind RejectIncompatiblePeer read it again.
    private bool TryAcceptHandshake(string line, string expectedTag, out int remoteProtocol, out string remoteBuild, out string failure)
    {
        var core = line;
        var offered = Extensions113.Strip(ref core);
        if (!TryValidateHandshakeLine(core, expectedTag, out remoteProtocol, out remoteBuild, out failure)) return false;
        if (Extensions113.Refusal(_extensionOffer, offered, core, out var shown) is not { } reason) return true;
        failure = reason;
        // The product build matches here. The notice cuts a long build field, so it gets the one token that differs.
        remoteBuild += shown;
        return false;
    }

    // Game thread, for a line RejectIncompatiblePeer has just accepted and before the seat completes. Steam can repeat a
    // handshake on the same record, also from a restarted game, so the latest accepted line always replaces the set.
    private void RememberExtensions(string line, int? senderId)
    {
        var offered = Extensions113.Strip(ref line);
        var agreed = offered & _extensionOffer;
        bool news = false;
        if (_role != NetRole.Host)
        {
            news = !_pairWelcome || _hostExtensions != agreed;
            _hostExtensions = agreed;
        }
        else if (senderId.HasValue)
            lock (_clientsLock)
            {
                if (_useSteamTransport)
                {
                    if (_steamClients.TryGetValue(senderId.Value, out var steam))
                    {
                        news = !steam.HandshakeComplete || steam.Extensions != agreed;
                        steam.Extensions = agreed;
                    }
                }
                else if (_clients.TryGetValue(senderId.Value, out var tcp))
                {
                    news = !tcp.HandshakeComplete || tcp.Extensions != agreed;
                    tcp.Extensions = agreed;
                }
            }
        // One line per handshake. A repeated one of the same game says nothing new.
        if (news)
            _log.Information("[NetNode] Extensions with seat {Seat}: own={Own:l} peer={Peer:l} active={Active:l}",
                senderId ?? 1, Extensions113.Tokens(_extensionOffer), Extensions113.Tokens(offered), Extensions113.Tokens(agreed));
    }

    // May this session use the extension with the direct peer `id`? A host asks for a guest seat, which is also the
    // source of a relay. A guest has one direct peer, the host (1), whoever the line is about. Both queries take
    // _clientsLock on the host. Ask before entering _sync or _hostCacheSync, the readers take those inside it.
    internal bool PeerSupports(int id, Extension113 extension)
    {
        if (_role != NetRole.Host)
            return id == 1 && !_disposed && Volatile.Read(ref _receiveClientClosed) == 0 && (_hostExtensions & extension) == extension;
        lock (_clientsLock)
            return _useSteamTransport
                ? _steamClients.TryGetValue(id, out var steam) && steam.Supports(extension)
                : _clients.TryGetValue(id, out var tcp) && tcp.Supports(extension);
    }

    // May one shared copy to every current recipient use the extension? A seat that is still joining has no set yet and
    // keeps the common form. False without recipients. A relay leaves out its source with `except`.
    internal bool AllPeersSupport(Extension113 extension, int except = 0)
    {
        if (_role != NetRole.Host) return PeerSupports(1, extension);
        bool any = false;
        lock (_clientsLock)
        {
            if (_useSteamTransport)
            {
                foreach (var peer in _steamClients.Values)
                {
                    if (peer.AssignedId == except || peer.Retired) continue;
                    if (!peer.Supports(extension)) return false;
                    any = true;
                }
            }
            else
            {
                foreach (var peer in _clients.Values)
                {
                    if (peer.AssignedId == except || peer.Refused) continue;
                    if (!peer.Supports(extension)) return false;
                    any = true;
                }
            }
        }
        return any;
    }
}
