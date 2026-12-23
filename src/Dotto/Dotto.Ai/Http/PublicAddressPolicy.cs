using System.Net;
using System.Net.Sockets;

namespace Dotto.Ai.Http;

/// <summary>
/// Decides whether an address may be reached on behalf of untrusted input — a user-owned MCP
/// server, or a URL an image tool was asked to read. Only globally routable unicast is allowed;
/// every special-purpose range is rejected, including the IPv4-embedding IPv6 transition prefixes.
/// </summary>
public static class PublicAddressPolicy
{
    // IPv4 ranges that are not globally routable unicast.
    private static readonly (uint Network, int Prefix)[] BlockedV4 =
    [
        (0x00000000, 8),    // "this network"
        (0x0A000000, 8),    // private
        (0x64400000, 10),   // CGNAT
        (0x7F000000, 8),    // loopback
        (0xA9FE0000, 16),   // link-local
        (0xAC100000, 12),   // private
        (0xC0000000, 24),   // IETF protocol assignments
        (0xC0000200, 24),   // TEST-NET-1
        (0xC0586300, 24),   // 6to4 relay anycast
        (0xC0A80000, 16),   // private
        (0xC6120000, 15),   // benchmarking
        (0xC6336400, 24),   // TEST-NET-2
        (0xCB007100, 24),   // TEST-NET-3
        (0xE0000000, 4),    // multicast
        (0xF0000000, 4)     // reserved / broadcast
    ];

    // IPv6 ranges blocked inside 2000::/3 (the global unicast block).
    private static readonly (string Network, int Prefix)[] BlockedV6 =
    [
        ("2001::", 32),       // Teredo
        ("2001:2::", 48),     // benchmarking
        ("2001:10::", 28),    // ORCHID (deprecated)
        ("2001:db8::", 32),   // documentation
        ("2002::", 16),       // 6to4
        ("64:ff9b::", 96),    // NAT64 well-known prefix
        ("64:ff9b:1::", 48),  // NAT64 local-use prefix
        ("100::", 64)         // discard-only
    ];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return IsPublic(address.MapToIPv4());

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address),
            AddressFamily.InterNetworkV6 => IsPublicV6(address),
            _ => false
        };
    }

    private static bool IsPublicV4(IPAddress address)
    {
        var value = ToUInt32(address);
        return !BlockedV4.Any(range => InRange(value, range.Network, range.Prefix));
    }

    private static bool IsPublicV6(IPAddress address)
    {
        var bytes = address.GetAddressBytes();

        // Must be inside 2000::/3. This alone excludes loopback, ULA, link-local, multicast,
        // IPv4-compatible, and every other non-global prefix.
        if ((bytes[0] & 0xE0) != 0x20)
            return false;

        return !BlockedV6.Any(range => InRange(bytes, IPAddress.Parse(range.Network).GetAddressBytes(), range.Prefix));
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24)
               | ((uint)bytes[1] << 16)
               | ((uint)bytes[2] << 8)
               | bytes[3];
    }

    private static bool InRange(uint value, uint network, int prefix)
    {
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return (value & mask) == (network & mask);
    }

    private static bool InRange(byte[] address, byte[] network, int prefix)
    {
        var fullBytes = prefix / 8;
        var remainingBits = prefix % 8;

        for (var i = 0; i < fullBytes; i++)
        {
            if (address[i] != network[i])
                return false;
        }

        if (remainingBits == 0)
            return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (address[fullBytes] & mask) == (network[fullBytes] & mask);
    }
}

/// <summary>
/// The socket handler for a connection whose destination came from untrusted input: every resolved
/// address is validated, and the socket is connected to one that was validated, so DNS cannot
/// rebind between the check and the connect.
/// </summary>
public static class ValidatedConnectHandler
{
    /// <summary>
    /// A handler that never follows redirects or keeps cookies, and connects only to public
    /// addresses. Callers that must carry a credential add their own redirect policy on top.
    /// </summary>
    public static SocketsHttpHandler Create() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        UseProxy = false,
        Proxy = null,
        ConnectCallback = ConnectValidatedAsync
    };

    /// <summary>
    /// Resolves the host, refuses the connection when any resolved address is not public, and
    /// otherwise connects to a validated address with the caller's original host.
    /// </summary>
    public static async ValueTask<Stream> ConnectValidatedAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);

        if (addresses.Length == 0)
            throw new HttpRequestException($"{context.DnsEndPoint.Host} did not resolve to an address.");

        if (addresses.Any(address => !PublicAddressPolicy.IsPublic(address)))
        {
            throw new HttpRequestException(
                $"{context.DnsEndPoint.Host} resolved to a non-public address; the connection was refused.");
        }

        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            try
            {
                await socket.ConnectAsync(
                    new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                last = exception;
                socket.Dispose();
            }
        }

        throw new HttpRequestException(
            $"Could not connect to any validated address for {context.DnsEndPoint.Host}.", last);
    }
}
