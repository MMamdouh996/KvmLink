using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using KvmLink.Core.Protocol;

namespace KvmLink.Core.Net;

/// <summary>
/// Authenticated, encrypted, length-prefixed message channel over TCP.
///
/// Handshake (plaintext), server first, client replies the same: "KVML" + version + 16 random bytes + [u16 length][ephemeral P-256 public key].
/// Keys = HKDF-SHA256(PBKDF2(secret) || ECDH, salt = SHA-256(both handshake messages)): 32 bytes for TCP, 32 bytes for UDP.
/// The secret authenticates both sides; the ephemeral keys mean that recorded traffic stays unreadable even if the secret leaks later.
///
/// Every frame: [u32 length][AES-256-GCM ciphertext][16-byte tag]; the nonce is
/// [direction byte][3 zero bytes][u64 counter] and is implicit, so replayed, reordered
/// or dropped frames fail authentication. A wrong secret fails on the first frame (Hello).
/// </summary>
public sealed class SecureChannel : IAsyncDisposable, IDisposable
{
    private static readonly byte[] Magic = "KVML"u8.ToArray();
    private const byte HandshakeVersion = 2;
    private const int MaxFrame = 64 * 1024;
    internal const int TagSize = 16;
    private static readonly ConcurrentDictionary<string, byte[]> MasterKeyCache = new();

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly AesGcm _aes;
    private readonly byte _sendDir, _recvDir;
    private ulong _sendCounter, _recvCounter;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public string RemoteName { get; private set; } = "?";
    public string RemoteAddress { get; }

    /// <summary>Encrypts/decrypts this session's UDP datagrams (master -> slave only).</summary>
    public UdpSealer Udp { get; }

    private SecureChannel(TcpClient client, byte[] keys, bool isServer)
    {
        _client = client;
        _stream = client.GetStream();
        _aes = new AesGcm(keys.AsSpan(0, 32), TagSize);
        Udp = new UdpSealer(keys.AsSpan(32, 32));
        _sendDir = isServer ? (byte)0x53 : (byte)0x43; // 'S' / 'C'
        _recvDir = isServer ? (byte)0x43 : (byte)0x53;
        RemoteAddress = FormatAddress((client.Client.RemoteEndPoint as IPEndPoint)?.Address);
    }

    /// <summary>Shows IPv4 addresses that arrive on a dual-stack socket in the normal form.</summary>
    public static string FormatAddress(IPAddress? a) => a is null ? "?" : (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();

    /// <summary>Master side.</summary>
    public static async Task<SecureChannel> ConnectAsync(TcpClient client, string secret, string myName, CancellationToken ct)
    {
        var s = client.GetStream();
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var server = await ReadHandshakeAsync(s, ct);
        var mine = BuildHandshake(ecdh);
        await s.WriteAsync(mine, ct);

        var ch = new SecureChannel(client, DeriveKeys(secret, ecdh, peer: server, server, mine), isServer: false);
        try
        {
            await ch.SendAsync(new HelloMsg(MsgCodec.ProtocolVersion, myName), ct);
            ch.RemoteName = await ch.ExpectHelloAsync(ct);
            return ch;
        }
        catch { ch.Dispose(); throw; }
    }

    /// <summary>Slave side.</summary>
    public static async Task<SecureChannel> AcceptAsync(TcpClient client, string secret, string myName, CancellationToken ct)
    {
        var s = client.GetStream();
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var mine = BuildHandshake(ecdh);
        await s.WriteAsync(mine, ct);
        var peer = await ReadHandshakeAsync(s, ct);

        var ch = new SecureChannel(client, DeriveKeys(secret, ecdh, peer, mine, peer), isServer: true);
        try
        {
            ch.RemoteName = await ch.ExpectHelloAsync(ct); // throws on wrong secret
            await ch.SendAsync(new HelloMsg(MsgCodec.ProtocolVersion, myName), ct);
            return ch;
        }
        catch { ch.Dispose(); throw; }
    }

    public async Task SendAsync(Msg msg, CancellationToken ct = default)
    {
        var plain = MsgCodec.Encode(msg);
        var frame = new byte[4 + plain.Length + TagSize];
        if (frame.Length - 4 > MaxFrame) throw new ArgumentException("Message too large");
        await _sendLock.WaitAsync(ct);
        try
        {
            var nonce = MakeNonce(_sendDir, _sendCounter++);
            _aes.Encrypt(nonce, plain, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(plain.Length + TagSize));
            await _stream.WriteAsync(frame, ct);
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>Not thread-safe: call from a single reader loop.</summary>
    public async Task<Msg> ReceiveAsync(CancellationToken ct = default)
    {
        var header = new byte[4];
        await _stream.ReadExactlyAsync(header, ct);
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (len is < TagSize + 1 or > MaxFrame) throw new InvalidDataException($"Bad frame length {len}");

        var body = new byte[len];
        await _stream.ReadExactlyAsync(body, ct);
        var plain = new byte[len - TagSize];
        var nonce = MakeNonce(_recvDir, _recvCounter++);
        _aes.Decrypt(nonce, body.AsSpan(0, plain.Length), body.AsSpan(plain.Length, TagSize), plain); // throws AuthenticationTagMismatchException
        return MsgCodec.Decode(plain);
    }

    private async Task<string> ExpectHelloAsync(CancellationToken ct)
    {
        Msg first;
        try { first = await ReceiveAsync(ct); }
        catch (AuthenticationTagMismatchException) { throw new UnauthorizedAccessException("Shared secret mismatch"); }
        // The side with the wrong secret only sees the other one hang up instead of answering.
        catch (EndOfStreamException) { throw new UnauthorizedAccessException("The other PC refused the connection (different shared secret?)"); }
        if (first is not HelloMsg hello) throw new InvalidDataException("Expected Hello");
        if (hello.Version != MsgCodec.ProtocolVersion) throw new InvalidDataException("The other PC runs a different KvmLink version");
        return hello.MachineName;
    }

    internal static byte[] MakeNonce(byte dir, ulong counter)
    {
        var n = new byte[12];
        n[0] = dir;
        BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), counter);
        return n;
    }

    /// <summary>Slow-to-guess key made from the shared secret (cached, because deriving it is slow on purpose).</summary>
    internal static byte[] SecretKey(string secret) => MasterKeyCache.GetOrAdd(secret, s =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(s), "KvmLink.v2.salt"u8.ToArray(), 600_000, HashAlgorithmName.SHA256, 32));

    private static byte[] DeriveKeys(string secret, ECDiffieHellman mine, byte[] peer, byte[] serverHello, byte[] clientHello)
    {
        using var other = ECDiffieHellman.Create();
        try { other.ImportSubjectPublicKeyInfo(peer.AsSpan(HandshakeFixed), out _); }
        catch (CryptographicException ex) { throw new InvalidDataException("Bad public key in handshake", ex); }
        if (other.KeySize != 256) throw new InvalidDataException("Bad public key in handshake");

        using var otherPublic = other.PublicKey;
        var ikm = SecretKey(secret).Concat(mine.DeriveRawSecretAgreement(otherPublic)).ToArray();
        var salt = SHA256.HashData(serverHello.Concat(clientHello).ToArray());
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 64, salt, "KvmLink session v2"u8.ToArray());
    }

    private const int HandshakeFixed = 4 + 1 + 16 + 2;

    private static byte[] BuildHandshake(ECDiffieHellman ecdh)
    {
        var pub = ecdh.ExportSubjectPublicKeyInfo();
        var buf = new byte[HandshakeFixed + pub.Length];
        Magic.CopyTo(buf, 0);
        buf[4] = HandshakeVersion;
        RandomNumberGenerator.Fill(buf.AsSpan(5, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(21), (ushort)pub.Length);
        pub.CopyTo(buf, HandshakeFixed);
        return buf;
    }

    private static async Task<byte[]> ReadHandshakeAsync(NetworkStream s, CancellationToken ct)
    {
        var head = new byte[HandshakeFixed];
        await s.ReadExactlyAsync(head.AsMemory(0, 5), ct);
        if (!head.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("Not a KvmLink peer");
        if (head[4] != HandshakeVersion) throw new InvalidDataException("The other PC runs a different KvmLink version");
        await s.ReadExactlyAsync(head.AsMemory(5), ct);
        int len = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(21));
        if (len is 0 or > 256) throw new InvalidDataException("Bad public key in handshake");
        var all = new byte[HandshakeFixed + len];
        head.CopyTo(all, 0);
        await s.ReadExactlyAsync(all.AsMemory(HandshakeFixed), ct);
        return all;
    }

    public void Dispose()
    {
        try { _client.Close(); } catch { }
        _aes.Dispose();
        Udp.Dispose();
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

/// <summary>
/// Datagram encryption: [u64 packet number][ciphertext][16-byte tag] with a key of its own.
/// Open() only accepts packet numbers higher than the last one, so replayed and late packets are dropped.
/// </summary>
public sealed class UdpSealer : IDisposable
{
    private const byte Dir = 0x55; // 'U'
    private readonly AesGcm _aes;
    private readonly object _gate = new();
    private ulong _sent, _received;
    private bool _disposed;

    internal UdpSealer(ReadOnlySpan<byte> key) => _aes = new AesGcm(key, SecureChannel.TagSize);

    /// <summary>Highest packet number accepted by Open(); 0 = none yet.</summary>
    public ulong LastReceived { get { lock (_gate) return _received; } }

    public byte[]? Seal(Msg msg, out ulong number)
    {
        var plain = MsgCodec.Encode(msg);
        var packet = new byte[8 + plain.Length + SecureChannel.TagSize];
        lock (_gate)
        {
            number = 0;
            if (_disposed) return null;
            number = ++_sent;
            BinaryPrimitives.WriteUInt64BigEndian(packet, number);
            _aes.Encrypt(SecureChannel.MakeNonce(Dir, number), plain, packet.AsSpan(8, plain.Length), packet.AsSpan(8 + plain.Length));
        }
        return packet;
    }

    /// <summary>Null when the packet is not authentic, damaged or not newer than the last one.</summary>
    public Msg? Open(ReadOnlySpan<byte> packet)
    {
        int len = packet.Length - 8 - SecureChannel.TagSize;
        if (len < 1) return null;
        ulong number = BinaryPrimitives.ReadUInt64BigEndian(packet);
        var plain = new byte[len];
        lock (_gate)
        {
            if (_disposed || number <= _received) return null;
            try { _aes.Decrypt(SecureChannel.MakeNonce(Dir, number), packet.Slice(8, len), packet[(8 + len)..], plain); }
            catch (AuthenticationTagMismatchException) { return null; }
            _received = number;
        }
        return MsgCodec.Decode(plain);
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _aes.Dispose(); }
    }
}
