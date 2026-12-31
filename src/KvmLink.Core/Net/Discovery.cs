using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;

namespace KvmLink.Core.Net;

/// <param name="SameSecret">The other PC proved that it has the same shared secret.</param>
public sealed record DiscoveredPeer(string Name, string Address, Role Role, int Port, bool SameSecret);

/// <summary>
/// Finds KvmLink PCs on the LAN. Query (UDP broadcast): "KVMQ" + 16-byte nonce, padded to 256 bytes.
/// Answer: "KVMR" + JSON with name, role, port and an HMAC over nonce and content, made with the shared secret.
/// Queries are padded so an answer is never larger than its question (useless for traffic amplification).
/// </summary>
public static class Discovery
{
    public const int DefaultPort = 47111;
    private const int QuerySize = 256;

    private sealed record Answer(string Name, Role Role, int Port, string Proof);

    /// <summary>Answers queries until cancelled.</summary>
    public static async Task RespondAsync(KvmConfig cfg, CancellationToken ct, int port = DefaultPort)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            while (true)
            {
                UdpReceiveResult q;
                try { q = await udp.ReceiveAsync(ct); }
                catch (SocketException) { await Task.Delay(100, ct); continue; } // e.g. the previous asker is gone
                if (q.Buffer.Length != QuerySize || !q.Buffer.AsSpan(0, 4).SequenceEqual("KVMQ"u8)) continue;

                var name = Environment.MachineName;
                var a = new Answer(name, cfg.Role, cfg.Port, Proof(cfg.SharedSecret, q.Buffer.AsSpan(4, 16), name, cfg.Role, cfg.Port));
                var data = "KVMR"u8.ToArray().Concat(JsonSerializer.SerializeToUtf8Bytes(a)).ToArray();
                if (data.Length > QuerySize) continue;
                try { await udp.SendAsync(data, q.RemoteEndPoint, ct); } catch (SocketException) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException ex) { Log.Warn($"This PC cannot be discovered: {ex.Message}"); }
    }

    public static async Task<List<DiscoveredPeer>> FindAsync(string secret, TimeSpan timeout, CancellationToken ct,
        int port = DefaultPort, bool includeSelf = false, IPAddress? only = null)
    {
        var found = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);
        var query = new byte[QuerySize];
        "KVMQ"u8.CopyTo(query);
        RandomNumberGenerator.Fill(query.AsSpan(4, 16));

        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var targets = only is null ? BroadcastAddresses() : new List<IPAddress> { only };
        async Task AskAsync()
        {
            for (int i = 0; i < 2; i++) // twice: broadcasts get lost on Wi-Fi
            {
                foreach (var t in targets)
                    try { await udp.SendAsync(query, new IPEndPoint(t, port), cts.Token); } catch (SocketException) { }
                await Task.Delay(300, cts.Token);
            }
        }
        var asking = AskAsync();
        try
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(cts.Token); } catch (SocketException) { continue; }
                if (Parse(r.Buffer, r.RemoteEndPoint.Address, secret, query.AsSpan(4, 16)) is not { } p) continue;
                if (!includeSelf && p.Name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) continue;
                found.TryAdd(p.Name, p); // a PC with several network cards answers more than once
            }
        }
        catch (OperationCanceledException) { }
        try { await asking; } catch (OperationCanceledException) { }
        ct.ThrowIfCancellationRequested();
        return found.Values.OrderBy(p => p.Name).ToList();
    }

    private static DiscoveredPeer? Parse(byte[] data, IPAddress from, string secret, ReadOnlySpan<byte> nonce)
    {
        if (data.Length < 5 || !data.AsSpan(0, 4).SequenceEqual("KVMR"u8)) return null;
        try
        {
            var a = JsonSerializer.Deserialize<Answer>(data.AsSpan(4));
            if (a is null || string.IsNullOrWhiteSpace(a.Name) || a.Port is < 1 or > 65535) return null;
            bool same = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(a.Proof ?? ""), Encoding.ASCII.GetBytes(Proof(secret, nonce, a.Name, a.Role, a.Port)));
            return new DiscoveredPeer(a.Name, from.ToString(), a.Role, a.Port, same);
        }
        catch (JsonException) { return null; }
    }

    private static string Proof(string secret, ReadOnlySpan<byte> nonce, string name, Role role, int port)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, SecureChannel.SecretKey(secret), 32, null, "KvmLink discovery"u8.ToArray());
        return Convert.ToBase64String(HMACSHA256.HashData(key, nonce.ToArray().Concat(Encoding.UTF8.GetBytes($"|{name}|{role}|{port}")).ToArray()));
    }

    private static List<IPAddress> BroadcastAddresses()
    {
        var list = new HashSet<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                foreach (var u in nic.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    var ip = u.Address.GetAddressBytes();
                    var mask = u.IPv4Mask.GetAddressBytes();
                    list.Add(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
                }
        }
        catch (NetworkInformationException) { }
        return list.ToList();
    }
}
