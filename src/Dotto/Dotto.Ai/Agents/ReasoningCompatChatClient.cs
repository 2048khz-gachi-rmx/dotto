using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Dotto.Ai.Agents;

/// <summary>
/// Bridges the provider-specific reasoning fields that Microsoft.Extensions.AI's OpenAI adapter
/// does not handle: reading <c>reasoning</c> alongside <c>reasoning_content</c>, and replaying
/// assistant reasoning on later turns.
/// </summary>
#pragma warning disable SCME0001
internal sealed class ReasoningCompatChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<AiChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in InnerClient.GetStreamingResponseAsync(
            WithReplayedReasoning(messages), options, cancellationToken))
        {
            if (update.RawRepresentation is StreamingChatCompletionUpdate raw &&
                GetReasoning(raw.Patch, "$.choices[0].delta.reasoning"u8, "$.choices[0].delta.reasoning_content"u8) is { } reasoning)
            {
                update.Contents.Add(new TextReasoningContent(reasoning));
            }

            yield return update;
        }
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<AiChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await InnerClient.GetResponseAsync(
            WithReplayedReasoning(messages), options, cancellationToken);

        if (response.RawRepresentation is ChatCompletion raw &&
            GetReasoning(raw.Patch, "$.choices[0].message.reasoning"u8, "$.choices[0].message.reasoning_content"u8) is { } reasoning)
        {
            foreach (var message in response.Messages)
            {
                if (message.Contents.All(content => content is not TextReasoningContent))
                    message.Contents.Add(new TextReasoningContent(reasoning));
            }
        }

        return response;
    }

    private static string? GetReasoning(
        JsonPatch patch, ReadOnlySpan<byte> reasoningPath, ReadOnlySpan<byte> reasoningContentPath)
    {
        // MEAI already turns reasoning_content into TextReasoningContent.
        if (patch.TryGetValue(reasoningContentPath, out string? existing) && !string.IsNullOrEmpty(existing))
            return null;

        return patch.TryGetValue(reasoningPath, out string? reasoning) && !string.IsNullOrEmpty(reasoning)
            ? reasoning
            : null;
    }

    private static List<AiChatMessage> WithReplayedReasoning(IEnumerable<AiChatMessage> messages) =>
        messages.Select(message =>
        {
            if (message.Role != ChatRole.Assistant)
                return message;

            var reasoning = string.Concat(
                message.Contents.OfType<TextReasoningContent>().Select(content => content.Text));
            if (reasoning.Length == 0)
                return message;

            var copy = message.Clone();
            copy.RawRepresentation = CreateAssistantMessage(message, reasoning);
            return copy;
        }).ToList();

    private static AssistantChatMessage CreateAssistantMessage(AiChatMessage message, string reasoning)
    {
        var parts = message.Contents
            .Select(content => content is TextContent text
                ? text.RawRepresentation as ChatMessageContentPart ?? ChatMessageContentPart.CreateTextPart(text.Text)
                : content.RawRepresentation as ChatMessageContentPart)
            .OfType<ChatMessageContentPart>()
            .ToList();
        var toolCalls = message.Contents
            .OfType<FunctionCallContent>()
            .Select(call => ChatToolCall.CreateFunctionToolCall(
                call.CallId,
                call.Name,
                new BinaryData(JsonSerializer.SerializeToUtf8Bytes(
                    call.Arguments,
                    AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object>))))))
            .ToList();

        var assistant = parts.Count > 0
            ? new AssistantChatMessage(parts)
            : toolCalls.Count > 0
                ? new AssistantChatMessage(toolCalls)
                : new AssistantChatMessage(string.Empty);

        if (parts.Count > 0)
        {
            foreach (var toolCall in toolCalls)
                assistant.ToolCalls.Add(toolCall);
        }

        assistant.ParticipantName = message.AuthorName;
        assistant.Refusal = message.Contents.OfType<ErrorContent>()
            .FirstOrDefault(error => error.ErrorCode == "Refusal")?.Message;
        assistant.Patch.Set("$.reasoning"u8, reasoning);
        return assistant;
    }
}
#pragma warning restore SCME0001
