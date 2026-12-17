using Dotto.Application.Configuration;
using Dotto.Discord.CommandHandlers.Mcp;
using Microsoft.Extensions.Logging;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;

namespace Dotto.Discord.Commands.Mcp;

/// <summary>
/// Slash-only MCP server management. Every response is ephemeral: a prefix command would put an
/// API key into the channel, so no text variant exists.
/// </summary>
[SlashCommand("mcp", "Manage your Model Context Protocol servers")]
public class ApplicationCommand(
    McpCommandHandler handler,
    IInteractionConfiguration configuration,
    ILogger<ApplicationCommand> logger)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SubSlashCommand("add", "Register or replace one of your MCP servers")]
    public Task Add(
        [SlashCommandParameter(Name = "name", Description = "Server name", MaxLength = 32)]
        string name,
        [SlashCommandParameter(Name = "url", Description = "Streamable HTTP endpoint (https)", MaxLength = 2048)]
        string url,
        [SlashCommandParameter(Name = "api_key", Description = "Optional credential", MaxLength = 4096)]
        string? apiKey = null,
        [SlashCommandParameter(Name = "clear_api_key", Description = "Remove the stored credential")]
        bool clearApiKey = false,
        [SlashCommandParameter(Name = "header", Description = "Header for the key (default Authorization)", MaxLength = 64)]
        string? header = null,
        [SlashCommandParameter(Name = "enabled", Description = "Whether the server is used")]
        bool? enabled = null)
        => Execute(() => WithScope(() => handler.AddAsync(
            Context.User.Id, name, url, apiKey, clearApiKey, header, enabled)));

    [SubSlashCommand("remove", "Remove one of your MCP servers")]
    public Task Remove(
        [SlashCommandParameter(Name = "name", Description = "Server name", MaxLength = 32)]
        string name)
        => Execute(() => WithScope(() => handler.RemoveAsync(Context.User.Id, name)));

    [SubSlashCommand("list", "List your MCP servers")]
    public Task List()
        => Execute(() => WithScope(() => handler.ListAsync(Context.User.Id)));

    [SubSlashCommand("test", "Connect to a server and report its tools without invoking the model")]
    public Task Test(
        [SlashCommandParameter(Name = "name", Description = "Server name", MaxLength = 32)]
        string name)
        => Execute(() => WithScope(() => handler.TestAsync(Context.User.Id, name)));

    private Task<T> WithScope<T>(Func<Task<T>> action)
    {
        configuration.SetScope(new InteractionScope(
            Context.Interaction.GuildId,
            Context.Channel.Id,
            Context.User.Id));

        return action();
    }

    private async Task Execute(Func<Task<InteractionMessageProperties>> action)
    {
        InteractionMessageProperties result;
        try
        {
            result = await action();
        }
        catch (Exception exception)
        {
            // Never let a management failure reach the public result handler.
            logger.LogWarning(exception, "MCP command failed");
            result = new InteractionMessageProperties
            {
                Content = "⚠️ The MCP command failed. The server was not changed."
            };
        }

        result.Flags = MessageFlags.Ephemeral;
        await RespondAsync(InteractionCallback.Message(result));
    }
}
