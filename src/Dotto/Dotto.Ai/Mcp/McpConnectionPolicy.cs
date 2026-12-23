using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Dotto.Ai.Http;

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
/// Name rules for an MCP server. Address classification lives in
/// <see cref="PublicAddressPolicy"/>, shared with every other untrusted destination.
/// </summary>
public static class McpAddressPolicy
{
    private static readonly Regex ServerName = new(
        @"^[a-z0-9][a-z0-9_-]{0,31}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 32
        && !name.Contains("__", StringComparison.Ordinal)
        && ServerName.IsMatch(name);
}

/// <summary>
/// URL, name and connection rules for MCP servers. Operator definitions may use HTTP and private
/// addresses; user definitions are HTTPS-only, public-address-only, proxy-free and redirect-safe.
/// Address classification and the validated connect come from <see cref="PublicAddressPolicy"/>
/// and <see cref="ValidatedConnectHandler"/>, which the image fetcher uses too.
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
    /// Creates the socket handler for one connection. User servers get the shared validated-connect
    /// handler (no proxy, no framework redirects — the same-origin handler does those explicitly);
    /// operator servers connect normally and may use private addresses.
    /// </summary>
    public SocketsHttpHandler CreateHandler(McpServerDefinition definition)
    {
        Validate(definition);

        if (definition.IsOperator)
        {
            return new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true
            };
        }

        return ValidatedConnectHandler.Create();
    }
}
