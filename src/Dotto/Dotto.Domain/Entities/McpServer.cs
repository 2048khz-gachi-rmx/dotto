namespace Dotto.Domain.Entities;

/// <summary>
/// A Model Context Protocol server registered by one Discord user. It applies to that user's AI
/// runs on the whole instance, so it is not partitioned by bot instance. Credentials are stored in
/// plaintext: database access is part of the credential trust boundary.
/// </summary>
public record McpServer
{
    /// <summary>Discord user the server belongs to; no other user can read or use it.</summary>
    public required ulong UserId { get; init; }

    /// <summary>Lowercase, 1-32 characters, no double underscore.</summary>
    public required string Name { get; init; }

    public required string Url { get; init; }

    public string? ApiKey { get; init; }

    /// <summary>Header the key is sent in; <c>Authorization</c> means a bearer token.</summary>
    public string? AuthHeader { get; init; }

    public bool Enabled { get; init; } = true;

    public DateTime CreatedOn { get; init; }

    public DateTime UpdatedOn { get; init; }
}
