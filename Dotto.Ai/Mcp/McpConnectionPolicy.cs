using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Dotto.Ai.Mcp;

/// <summary>
/// One resolved server definition: operator configuration or a caller-owned row.
/// </summary>
public sealed record McpServerDefinition(
    string Name,
    Uri Url,
    string? ApiKey,
    string? AuthHeader,
    bool IsOperator);

public sealed class McpConfigurationException(string message) : Exception(message);

/// <summary>
/// Decides whether an address may be reached for a user-owned server. Only globally routable
/// unicast is allowed; every special-purpose range is rejected, including IPv4-embedding IPv6
/// transition prefixes. Operator servers bypass this policy because the owner already controls
/// the bot's network position.
/// </summary>
public static class McpAddressPolicy
{
    private static readonly Regex ServerName = new(
        @"^[a-z0-9][a-z0-9_-]{0,31}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 32
        && !name.Contains("__", StringComparison.Ordinal)
        && ServerName.IsMatch(name);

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
/// URL, name and connection rules for MCP servers. Operator definitions may use HTTP and private
/// addresses; user definitions are HTTPS-only, public-address-only, proxy-free and redirect-safe.
/// </summary>
public sealed class McpConnectionPolicy
{
    public const string DefaultAuthHeader = "Authorization";

    private static readonly Regex HeaderName = new(
        @"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> RestrictedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Connection", "Transfer-Encoding",
        "Upgrade", "Keep-Alive", "TE", "Trailer", "Proxy-Connection",
        "Proxy-Authorization", "Proxy-Authenticate", "Cookie", "Set-Cookie"
    };

    public static string NormalizeName(string name) => name.Trim().ToLowerInvariant();

    public static void ValidateAuthHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return;

        if (header.Length > 64
            || !HeaderName.IsMatch(header)
            || RestrictedHeaders.Contains(header))
        {
            throw new McpConfigurationException(
                "Header must be a valid HTTP header name and must not be a restricted transport header.");
        }
    }

    public void Validate(McpServerDefinition definition)
    {
        ValidateAuthHeader(definition.AuthHeader);

        if (!McpAddressPolicy.IsValidName(NormalizeName(definition.Name)))
        {
            throw new McpConfigurationException(
                "Server name must match ^[a-z0-9][a-z0-9_-]{0,31}$ and must not contain '__'.");
        }

        var url = definition.Url;
        if (!url.IsAbsoluteUri)
            throw new McpConfigurationException("Server URL must be absolute.");

        if (definition.IsOperator)
        {
            if (url.Scheme is not ("http" or "https"))
                throw new McpConfigurationException("Operator server URL must use http or https.");
            return;
        }

        if (!url.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new McpConfigurationException("User server URL must use https.");

        if (!string.IsNullOrEmpty(url.UserInfo)
            || !string.IsNullOrEmpty(url.Query)
            || !string.IsNullOrEmpty(url.Fragment))
        {
            throw new McpConfigurationException(
                "User server URL must not contain userinfo, a query string or a fragment.");
        }

        if (string.IsNullOrWhiteSpace(url.Host))
            throw new McpConfigurationException("User server URL must name a host.");
    }

    /// <summary>
    /// Creates the socket handler for one connection. User servers get a connect callback that
    /// validates every resolved address and connects only to a validated one, no proxy, and no
    /// framework redirects (the same-origin handler does those explicitly).
    /// </summary>
    public SocketsHttpHandler CreateHandler(McpServerDefinition definition)
    {
        Validate(definition);

        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = definition.IsOperator
        };

        if (!definition.IsOperator)
        {
            handler.UseProxy = false;
            handler.Proxy = null;
            handler.ConnectCallback = ConnectValidatedAsync;
        }

        return handler;
    }

    private static async ValueTask<Stream> ConnectValidatedAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);

        if (addresses.Length == 0)
            throw new HttpRequestException("MCP server host did not resolve to an address.");

        if (addresses.Any(address => !McpAddressPolicy.IsPublic(address)))
        {
            throw new HttpRequestException(
                "MCP server resolved to a non-public address; the connection was refused.");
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
