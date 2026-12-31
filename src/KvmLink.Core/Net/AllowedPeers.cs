using System.Net;
using System.Net.Sockets;
using KvmLink.Core.Config;

namespace KvmLink.Core.Net;

/// <summary>
/// The PCs that may control this one, as IP addresses or host names. An empty list allows every PC that knows the secret.
/// Names are looked up for each new connection, so a PC stays allowed when its address changes.
/// The list only narrows down who may try: the shared secret still has to match.
/// </summary>
public sealed class AllowedPeers
{
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(2); // the master waits 6 seconds for the whole handshake

    private readonly HashSet<IPAddress> _addresses = new();
    private readonly List<string> _names = new();

    public AllowedPeers(string? list)
    {
        foreach (var e in ConfigValidator.SplitList(list))
            // Something invalid stays in the list as a name that is never found: dropping it could leave the list empty, which means "everyone".
            if (IPAddress.TryParse(e, out var ip)) _addresses.Add(Normalize(ip)); else _names.Add(e);
    }

    public bool IsEmpty => _addresses.Count == 0 && _names.Count == 0;

    public override string ToString() => string.Join(", ", _addresses.Select(a => a.ToString()).Concat(_names));

    /// <summary>True for an IP address or a host name. A mistyped address such as 192.168.1.300 is not taken for a name.</summary>
    public static bool IsValidEntry(string e) =>
        IPAddress.TryParse(e, out _) || (Uri.CheckHostName(e) == UriHostNameType.Dns && !e.TrimEnd('.').Split('.')[^1].All(char.IsAsciiDigit));

    public async Task<bool> AllowsAsync(IPAddress remote, CancellationToken ct)
    {
        if (IsEmpty) return true;
        remote = Normalize(remote);
        if (_addresses.Contains(remote)) return true;
        var found = await Task.WhenAll(_names.Where(IsValidEntry).Select(n => LookUpAsync(n, ct)));
        return found.Any(all => all.Any(a => Normalize(a).Equals(remote)));
    }

    private static async Task<IPAddress[]> LookUpAsync(string name, CancellationToken ct)
    {
        try { return await Dns.GetHostAddressesAsync(name, ct).WaitAsync(LookupTimeout, ct); }
        catch (Exception ex) when (ex is SocketException or TimeoutException) { return []; }
    }

    /// <summary>IPv4 inside IPv6 becomes IPv4, and the network card number of a link-local address is dropped: it differs per PC.</summary>
    private static IPAddress Normalize(IPAddress a) =>
        a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(a.GetAddressBytes()) : a;
}
