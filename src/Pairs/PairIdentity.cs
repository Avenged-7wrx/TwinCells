using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TwinCells.Pairs;

internal readonly record struct PlayerId
{
    internal string Value { get; }
    private PlayerId(string value) => Value = value;

    internal static PlayerId Lan(Guid guid) => guid != Guid.Empty
        ? new PlayerId("lan:" + guid.ToString("N"))
        : throw new InvalidDataException("Empty LAN identity");

    internal static PlayerId Steam(ulong account)
    {
        // SteamID64: a named universe, individual account, desktop instance and nonzero account ID.
        if (account >> 56 is < 1 or > 5 || ((account >> 52) & 15) != 1 ||
            ((account >> 32) & 0xfffff) != 1 || (uint)account == 0)
            throw new InvalidDataException("Invalid Steam user identity");
        return new PlayerId("steam:" + account.ToString(CultureInfo.InvariantCulture));
    }

    internal static PlayerId FromPeer(ulong claimed, ulong packetSender)
    {
        if (claimed != packetSender) throw new InvalidDataException("Steam peer identity mismatch");
        return Steam(packetSender);
    }

    internal static PlayerId Parse(string value)
    {
        PlayerId id;
        if (value.StartsWith("lan:", StringComparison.Ordinal) && Guid.TryParseExact(value[4..], "N", out var guid))
            id = Lan(guid);
        else if (value.StartsWith("steam:", StringComparison.Ordinal) &&
                 ulong.TryParse(value.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var account))
            id = Steam(account);
        else throw new InvalidDataException("Unknown player identity");
        if (id.Value != value) throw new InvalidDataException("Non-canonical player identity");
        return id;
    }

    internal byte[] Encode()
    {
        if (Value == null) throw new InvalidDataException("Missing player identity");
        if (Value.StartsWith("lan:", StringComparison.Ordinal))
            return [2, ..Convert.FromHexString(Value[4..])];
        var bytes = new byte[9];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(1), ulong.Parse(Value.AsSpan(6), CultureInfo.InvariantCulture));
        return bytes;
    }

    internal string HeroFile => "hero-" + Value.Replace(':', '-') + ".json";
}

internal sealed class PairIdentity
{
    internal PlayerId Local { get; }
    internal PlayerId Peer { get; }
    internal string Key { get; }

    internal PairIdentity(PlayerId local, PlayerId peer)
    {
        var a = local.Encode();
        var b = peer.Encode();
        if (a[0] != b[0] || local == peer) throw new InvalidDataException("Duplicate or mixed pair identity");
        Local = local;
        Peer = peer;
        if (a.AsSpan().SequenceCompareTo(b) > 0) (a,b) = (b,a);
        // uint16 big-endian byte lengths. The two tag encodings are 9 and 17 bytes.
        Key = PairFiles.Hash([.."TwinCells/pair/v1"u8, 0, (byte)a.Length, ..a, 0, (byte)b.Length, ..b]);
    }
}

// One file is the atomic identity unit: a crash cannot leave a GUID without its signing key.
internal sealed class LanIdentity : IDisposable
{
    private sealed record LocalFile(string PlayerId, byte[] PrivateKey);
    private readonly ECDsa signer;
    internal PlayerId Id { get; }
    internal byte[] PublicKey => signer.ExportSubjectPublicKeyInfo();

    private LanIdentity(PlayerId id, ECDsa key) => (Id, signer) = (id, key);

    internal static LanIdentity Open(string directory, string? existingPlayerId)
    {
        Directory.CreateDirectory(directory);
        using var lease = PairFiles.Lock(Path.Combine(directory, "identity.lock"));
        string path = Path.Combine(directory, "identity.json");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            if (File.Exists(path))
            {
                var saved = PairFiles.Decode<LocalFile>(PairFiles.Read(path, 4096));
                var id = PlayerId.Parse(saved.PlayerId);
                if (!id.Value.StartsWith("lan:", StringComparison.Ordinal)) throw new InvalidDataException("Invalid local LAN identity");
                try { key.ImportPkcs8PrivateKey(saved.PrivateKey, out int used);
                    if (used != saved.PrivateKey.Length || key.KeySize != 256) throw new InvalidDataException("Invalid local signing key"); }
                finally { CryptographicOperations.ZeroMemory(saved.PrivateKey); }
                return new LanIdentity(id, key);
            }
            var player = PlayerId.Lan(Guid.TryParse(existingPlayerId, out var old) && old != Guid.Empty ? old : Guid.NewGuid());
            var secret = key.ExportPkcs8PrivateKey();
            try { PairFiles.Atomic(path, JsonSerializer.SerializeToUtf8Bytes(new LocalFile(player.Value, secret)), replace: false, durable:true); }
            finally { CryptographicOperations.ZeroMemory(secret); }
            return new LanIdentity(player, key);
        }
        catch { key.Dispose(); throw; }
    }

    internal static byte[] Nonce() => RandomNumberGenerator.GetBytes(32);

    private static byte[] Transcript(PlayerId sender, PlayerId recipient, byte[] localChallenge, byte[] remoteChallenge)
    {
        if (localChallenge.Length != 32 || remoteChallenge.Length != 32 || localChallenge.SequenceEqual(remoteChallenge))
            throw new InvalidDataException("Invalid LAN challenges");
        return [.."TwinCells/lan-proof/v1"u8, ..sender.Encode(), ..recipient.Encode(), ..localChallenge, ..remoteChallenge];
    }

    internal sealed class Challenge
    {
        private readonly LanIdentity self;
        private readonly PlayerId peer;
        private readonly byte[] nonce;
        private int consumed;
        internal byte[] LocalNonce => nonce.ToArray();
        internal Challenge(LanIdentity self, PlayerId peer, byte[]? announcedNonce = null)
        {
            _ = new PairIdentity(self.Id,peer);
            this.self = self; this.peer = peer;
            nonce = announcedNonce?.ToArray() ?? Nonce();
        }
        internal byte[] Sign(byte[] peerNonce) =>
            self.signer.SignData(Transcript(self.Id,peer,nonce,peerNonce),HashAlgorithmName.SHA256);
        internal PairIdentity Accept(string directory, byte[] publicKey, byte[] peerNonce, byte[] signature)
        {
            if (Interlocked.Exchange(ref consumed,1) != 0) throw new InvalidDataException("Challenge already consumed");
            return self.Verify(directory,peer,publicKey,nonce,peerNonce,signature);
        }
    }

    private PairIdentity Verify(string directory, PlayerId peer, byte[] publicKey, byte[] ownNonce, byte[] peerNonce, byte[] signature)
    {
        var pair = new PairIdentity(Id, peer);
        using var verifier = ECDsa.Create();
        if (publicKey.Length > 256 || signature.Length != 64) throw new InvalidDataException("Invalid LAN proof length");
        verifier.ImportSubjectPublicKeyInfo(publicKey, out int used);
        if (used != publicKey.Length || verifier.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            !verifier.VerifyData(Transcript(peer, Id, peerNonce, ownNonce), signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("LAN peer proof failed");
        Directory.CreateDirectory(directory);
        var pin = Path.Combine(directory, peer.Value[4..] + ".spki");
        using var lease = PairFiles.Lock(pin + ".lock");
        if (!File.Exists(pin)) PairFiles.Atomic(pin, publicKey, replace: false, durable:true);
        else if (!PairFiles.Read(pin, 256).SequenceEqual(publicKey)) throw new InvalidDataException("LAN peer key changed");
        return pair;
    }

    public void Dispose() => signer.Dispose();
}
