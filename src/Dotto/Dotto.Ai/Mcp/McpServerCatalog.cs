using Dotto.Ai.Settings;
using Dotto.Domain.Entities;
using Dotto.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace Dotto.Ai.Mcp;

/// <summary>
/// One entry of the caller's effective server set. A definition that fails validation keeps its
/// name and the reason so the caller can report it rather than fail the run.
/// </summary>
public sealed record McpServerCandidate(
    string Name,
    McpServerDefinition? Definition,
    string? Error);

/// <summary>
/// The one place that decides which servers apply to a run: operator definitions first, then the
/// caller's rows, with an operator server shadowing a same-named row and every definition
/// validated before use. Discovery and <c>/mcp test</c> both go through it.
/// </summary>
public interface IMcpServerCatalog
{
    Task<IReadOnlyList<McpServerCandidate>> LoadAsync(
        AiSettings settings, ulong userId, CancellationToken ct);

    Task<McpServerCandidate?> ResolveAsync(
        AiSettings settings, ulong userId, string name, CancellationToken ct);
}

internal sealed class McpServerCatalog(
    DottoDbContext dbContext,
    McpConnectionPolicy policy) : IMcpServerCatalog
{
    public async Task<IReadOnlyList<McpServerCandidate>> LoadAsync(
        AiSettings settings, ulong userId, CancellationToken ct)
    {
        var candidates = new List<McpServerCandidate>();
        var operatorNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (configuredName, server) in settings.Mcp.Servers)
        {
            if (!server.Enabled)
                continue;

            var name = McpConnectionPolicy.NormalizeName(configuredName);
            operatorNames.Add(name);
            candidates.Add(Validate(
                name, server.Url, server.ApiKey, server.AuthHeader, isOperator: true));
        }

        if (!settings.Mcp.UserServersEnabled)
            return candidates;

        foreach (var row in await UserServersAsync(userId, ct))
        {
            if (!row.Enabled || operatorNames.Contains(row.Name))
                continue;

            candidates.Add(Validate(
                row.Name, ParseUrl(row.Url), row.ApiKey, row.AuthHeader, isOperator: false));
        }

        return candidates;
    }

    public async Task<McpServerCandidate?> ResolveAsync(
        AiSettings settings, ulong userId, string name, CancellationToken ct)
    {
        var normalized = McpConnectionPolicy.NormalizeName(name);

        if (settings.Mcp.FindServer(normalized) is { Enabled: true } configured)
        {
            return Validate(
                normalized,
                configured.Url,
                configured.ApiKey,
                configured.AuthHeader,
                isOperator: true);
        }

        if (!settings.Mcp.UserServersEnabled)
            return null;

        var row = await dbContext.McpServers
            .AsNoTracking()
            .FirstOrDefaultAsync(
                server => server.UserId == userId && server.Name == normalized, ct);

        if (row is null || !row.Enabled)
            return null;

        return Validate(
            row.Name, ParseUrl(row.Url), row.ApiKey, row.AuthHeader, isOperator: false);
    }

    private Task<List<McpServer>> UserServersAsync(ulong userId, CancellationToken ct) =>
        dbContext.McpServers
            .AsNoTracking()
            .Where(server => server.UserId == userId)
            .OrderBy(server => server.Name)
            .ToListAsync(ct);

    private McpServerCandidate Validate(
        string name, Uri? url, string? apiKey, string? authHeader, bool isOperator)
    {
        if (url is null)
            return new(name, null, "configuration has no URL.");

        try
        {
            var definition = new McpServerDefinition(name, url, apiKey, authHeader, isOperator);
            policy.Validate(definition);
            return new(name, definition, null);
        }
        catch (McpConfigurationException exception)
        {
            return new(name, null, exception.Message);
        }
    }

    private static Uri? ParseUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) ? url : null;
}
