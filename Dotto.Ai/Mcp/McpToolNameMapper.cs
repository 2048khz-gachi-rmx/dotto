using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;

namespace Dotto.Ai.Mcp;

public sealed record McpNamedTool(
    string ServerName,
    bool IsOperator,
    McpClientTool Tool,
    string Name);

/// <summary>
/// Derives provider-safe tool names in a total order. Names are
/// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>, lowercased and sanitized; the result is at most 64
/// characters. If two different tools derive the same name, the later one gets a stable hash
/// suffix (8 hex chars, then 16 on the extremely unlikely second collision). The total order makes
/// the result independent of the order in which parallel discoveries finished.
/// </summary>
public sealed class McpToolNameMapper
{
    private const int MaxNameLength = 64;
    private const int ShortHashChars = 8;
    private const int LongHashChars = 16;
    private static readonly Regex Invalid = new("[^a-z0-9_-]+", RegexOptions.Compiled);
    private static readonly Regex RepeatedUnderscore = new("_{2,}", RegexOptions.Compiled);

    public IReadOnlyList<McpNamedTool> Map(IEnumerable<McpConnection> connections)
    {
        var ordered = connections
            .OrderBy(connection => connection.IsOperator ? 0 : 1)
            .ThenBy(connection => connection.Name, StringComparer.Ordinal)
            .Select(connection => (Connection: connection, Tools: connection.Tools
                .OrderBy(tool => tool.ProtocolTool.Name, StringComparer.Ordinal)
                .ToList()))
            .ToList();

        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<McpNamedTool>();

        foreach (var (connection, tools) in ordered)
        {
            foreach (var tool in tools)
            {
                var name = Derive(connection.Name, tool.ProtocolTool.Name);
                if (used.Contains(name))
                    name = AppendHashSuffix(name, connection.Name, tool.ProtocolTool.Name, ShortHashChars);

                if (used.Contains(name))
                    name = AppendHashSuffix(name, connection.Name, tool.ProtocolTool.Name, LongHashChars);

                used.Add(name);
                result.Add(new McpNamedTool(
                    connection.Name, connection.IsOperator, tool, name));
            }
        }

        return result;
    }

    private static string Derive(string server, string tool)
    {
        var name = $"mcp__{Sanitize(server, "server")}__{Sanitize(tool, "tool")}";
        return name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    private static string AppendHashSuffix(string name, string server, string tool, int hashChars)
    {
        var hash = Hash(server, tool)[..hashChars];

        // Keep the part of the name that fits, then "_" plus the hash, for exactly 64 chars.
        var nameBudget = MaxNameLength - hashChars - 1;
        return $"{name[..Math.Min(name.Length, nameBudget)]}_{hash}";
    }

    private static string Sanitize(string value, string fallback)
    {
        var sanitized = Invalid.Replace(value.ToLowerInvariant(), "_");
        sanitized = RepeatedUnderscore.Replace(sanitized, "_").Trim('_');
        return sanitized.Length == 0 ? fallback : sanitized;
    }

    private static string Hash(string server, string tool)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(server + "\0" + tool));
        return Convert.ToHexStringLower(bytes);
    }
}
