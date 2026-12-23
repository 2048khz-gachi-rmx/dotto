using System.ComponentModel.DataAnnotations;
using Dotto.Ai.Mcp;
using Microsoft.Extensions.Options;

namespace Dotto.Ai.Settings;

/// <summary>
/// Validates the nested <see cref="McpSettings"/> and <see cref="ChatAssistantSettings"/> graphs.
/// <see cref="Validator.TryValidateObject(object, ValidationContext, ICollection{ValidationResult}?, bool)"/>
/// does not recurse into object-valued properties, and <c>[ValidateObjectMembers]</c> is ignored by
/// the options pipeline, so the walk is explicit.
/// </summary>
internal sealed class AiSettingsValidator : IValidateOptions<AiSettings>
{
    public ValidateOptionsResult Validate(string? name, AiSettings options)
    {
        var errors = new List<string>();

        ValidateObject(options.ChatAssistant, "Ai:ChatAssistant", errors);
        ValidateObject(options.Mcp, "Ai:Mcp", errors);

        if (options.Mcp is { } mcp)
        {
            if (mcp.DiscoveryTimeout <= TimeSpan.Zero)
                errors.Add("Ai:Mcp:DiscoveryTimeout must be greater than zero.");

            if (mcp.ToolTimeout <= TimeSpan.Zero)
                errors.Add("Ai:Mcp:ToolTimeout must be greater than zero.");

            foreach (var (serverName, server) in mcp.Servers ?? [])
            {
                ValidateObject(server, $"Ai:Mcp:Servers:{serverName}", errors);

                try
                {
                    McpConnectionPolicy.ValidateAuthHeader(server.AuthHeader);
                }
                catch (McpConfigurationException exception)
                {
                    errors.Add($"Ai:Mcp:Servers:{serverName}: {exception.Message}");
                }
            }
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }

    private static void ValidateObject(object? instance, string prefix, List<string> errors)
    {
        if (instance == null)
            return;

        var results = new List<ValidationResult>();
        Validator.TryValidateObject(
            instance,
            new ValidationContext(instance),
            results,
            validateAllProperties: true);

        errors.AddRange(results
            .Select(result => result.ErrorMessage)
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => $"{prefix}: {message}"));

        // Recurse into the object-valued members this graph actually uses.
        switch (instance)
        {
            case ChatAssistantSettings chat:
                ValidateObject(chat.Steering, $"{prefix}:Steering", errors);
                break;
            case McpServerSettings server when server.Url is { IsAbsoluteUri: false }:
                errors.Add($"{prefix}:Url must be an absolute URI.");
                break;
        }
    }
}
