using Dotto.Ai.Mcp;
using Dotto.Ai.Settings;
using Dotto.Application.Configuration;
using Dotto.Common.DateTimeProvider;
using Dotto.Domain.Entities;
using Dotto.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetCord.Rest;
using Npgsql;

namespace Dotto.Discord.CommandHandlers.Mcp;

/// <summary>
/// The four user-facing server operations. Every response is built here and the command module
/// marks it ephemeral; nothing in this handler may echo a credential or a URL query string.
/// </summary>
public class McpCommandHandler(
    DottoDbContext dbContext,
    IInteractionConfiguration configuration,
    McpConnectionPolicy policy,
    IMcpConnectionFactory connectionFactory,
    IMcpServerCatalog catalog,
    IDateTimeProvider dateTimeProvider,
    ILogger<McpCommandHandler> logger)
{
    private const int MaxListRows = 20;
    private const int MaxListChars = 1_500;
    private const int MaxUrlChars = 120;

    public async Task<InteractionMessageProperties> AddAsync(
        ulong userId,
        string name,
        string url,
        string? apiKey,
        bool clearApiKey,
        string? header,
        bool? enabled,
        CancellationToken ct = default)
    {
        var settings = await configuration.GetCurrentAsync<AiSettings>(ct);

        if (!settings.Mcp.Enabled)
            return Error("MCP is disabled on this instance.");

        if (!settings.Mcp.UserServersEnabled)
            return Error("User-registered MCP servers are disabled on this instance.");

        var normalized = McpConnectionPolicy.NormalizeName(name);
        if (!McpAddressPolicy.IsValidName(normalized))
        {
            return Error(
                "Server name must match ^[a-z0-9][a-z0-9_-]{0,31}$ and must not contain '__'.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return Error("Server URL must be an absolute URL.");

        try
        {
            policy.Validate(new McpServerDefinition(normalized, uri, null, header, IsOperator: false));
        }
        catch (McpConfigurationException exception)
        {
            return Error(exception.Message);
        }

        var existing = await dbContext.McpServers
            .AsNoTracking()
            .FirstOrDefaultAsync(
                server => server.UserId == userId && server.Name == normalized, ct);

        // An omitted option preserves the stored value; clear_api_key wins over api_key.
        var finalApiKey = clearApiKey ? null : apiKey ?? existing?.ApiKey;
        var finalHeader = header ?? existing?.AuthHeader ?? McpConnectionPolicy.DefaultAuthHeader;
        var finalEnabled = enabled ?? existing?.Enabled ?? true;
        var finalUrl = uri.ToString();
        var now = dateTimeProvider.UtcNow;

        if (await TryUpdateAsync(
                userId, normalized, finalUrl, finalApiKey, finalHeader, finalEnabled, now, ct) == 0)
        {
            var row = new McpServer
            {
                UserId = userId,
                Name = normalized,
                Url = finalUrl,
                ApiKey = finalApiKey,
                AuthHeader = finalHeader,
                Enabled = finalEnabled,
                CreatedOn = now,
                UpdatedOn = now
            };

            dbContext.McpServers.Add(row);

            try
            {
                await dbContext.SaveChangesAsync(ct);
            }
            catch (DbUpdateException exception)
                when (exception.InnerException is PostgresException
                      { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // A concurrent add won the key. Its row is the current value; apply this update
                // over it exactly once.
                dbContext.ChangeTracker.Clear();

                if (await TryUpdateAsync(
                        userId, normalized, finalUrl, finalApiKey, finalHeader, finalEnabled, now, ct) == 0)
                {
                    throw;
                }
            }
            finally
            {
                // Leave no stale copy behind: a later read in this scope must see the stored row.
                dbContext.Entry(row).State = EntityState.Detached;
            }
        }

        var content = $"Stored MCP server `{normalized}`.";
        if (settings.Mcp.FindServer(normalized) is { } operatorServer)
        {
            content += operatorServer.Enabled
                ? " An operator server already uses this name, so the operator server's tools win."
                : " An operator server uses this name but is disabled; the stored row will be used.";
        }

        return Message(content);
    }

    public async Task<InteractionMessageProperties> RemoveAsync(
        ulong userId, string name, CancellationToken ct = default)
    {
        var normalized = McpConnectionPolicy.NormalizeName(name);
        var deleted = await dbContext.McpServers
            .Where(server => server.UserId == userId && server.Name == normalized)
            .ExecuteDeleteAsync(ct);

        return Message(deleted > 0
            ? $"Removed MCP server `{normalized}`."
            : $"No MCP server named `{normalized}` is registered for you.");
    }

    public async Task<InteractionMessageProperties> ListAsync(
        ulong userId, CancellationToken ct = default)
    {
        var settings = await configuration.GetCurrentAsync<AiSettings>(ct);
        var rows = await dbContext.McpServers
            .AsNoTracking()
            .Where(server => server.UserId == userId)
            .OrderBy(server => server.Name)
            .ToListAsync(ct);

        if (rows.Count == 0)
            return Message("No MCP servers are registered for you.");

        var lines = rows
            .Take(MaxListRows)
            .Select(row =>
            {
                var shadowed = settings.Mcp.FindServer(row.Name) is { Enabled: true }
                    ? " (operator server wins)"
                    : string.Empty;

                var credential = string.IsNullOrEmpty(row.ApiKey) ? "not set" : "set";
                return $"`{row.Name}` — {DisplayUrl(row.Url)} — {(row.Enabled ? "enabled" : "disabled")} — " +
                       $"credential: {credential}{shadowed}";
            })
            .ToList();

        if (rows.Count > MaxListRows)
            lines.Add($"… and {rows.Count - MaxListRows} more.");

        return Message(Truncate(
            $"Your MCP servers:\n{string.Join('\n', lines)}", MaxListChars));
    }

    public async Task<InteractionMessageProperties> TestAsync(
        ulong userId, string name, CancellationToken ct = default)
    {
        var settings = await configuration.GetCurrentAsync<AiSettings>(ct);

        if (!settings.Mcp.Enabled)
            return Error("MCP is disabled on this instance.");

        var normalized = McpConnectionPolicy.NormalizeName(name);
        if (!McpAddressPolicy.IsValidName(normalized))
            return Error("Server name must match ^[a-z0-9][a-z0-9_-]{0,31}$.");

        var candidate = await catalog.ResolveAsync(settings, userId, normalized, ct);
        if (candidate is null)
            return Error($"No MCP server named `{normalized}` is available to you.");

        if (candidate.Definition is not { } definition)
            return Error(candidate.Error ?? $"MCP server `{normalized}` is not usable.");

        var budget = new McpDiscoveryBudget(settings.Mcp.MaxDiscoveryBytes);

        McpConnection? connection = null;
        try
        {
            connection = await connectionFactory.ConnectAsync(
                definition, settings.Mcp, budget, ct);

            var chars = connection.Tools.Sum(McpPromptBudget.ToolChars);

            var sample = connection.Tools
                .Take(10)
                .Select(tool => $"`{tool.Name}`");

            var content =
                $"MCP server `{normalized}` is reachable. {connection.Tools.Count} tool(s), " +
                $"{chars:N0} metadata characters in total.";

            if (connection.Tools.Count > 0)
                content += $"\nTools: {string.Join(", ", sample)}";

            return Message(content);
        }
        catch (McpConfigurationException exception)
        {
            return Error(exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "MCP test failed for server {Server} ({Failure})",
                normalized,
                exception.GetType().Name);
            return Error(
                $"Could not connect to `{normalized}` or list its tools. The server did not " +
                "accept the connection.");
        }
        finally
        {
            if (connection != null)
                await connection.DisposeAsync();
        }
    }

    private Task<int> TryUpdateAsync(
        ulong userId,
        string name,
        string url,
        string? apiKey,
        string authHeader,
        bool enabled,
        DateTime now,
        CancellationToken ct) =>
        dbContext.McpServers
            .Where(server => server.UserId == userId && server.Name == name)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(server => server.Url, url)
                .SetProperty(server => server.ApiKey, apiKey)
                .SetProperty(server => server.AuthHeader, authHeader)
                .SetProperty(server => server.Enabled, enabled)
                .SetProperty(server => server.UpdatedOn, now), ct);

    private static string DisplayUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return Truncate(value, MaxUrlChars);

        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        return Truncate(builder.Uri.ToString(), MaxUrlChars);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static InteractionMessageProperties Message(string content) => new() { Content = content };

    private static InteractionMessageProperties Error(string content) =>
        new() { Content = $"⚠️ {content}" };
}
