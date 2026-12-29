using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Dotto.Ai.Agents;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using Shouldly;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins the reasoning alias handling around MEAI's OpenAI adapter: providers such as neuralwatt
/// return reasoning in <c>reasoning</c>, not <c>reasoning_content</c>, and expect it replayed on
/// assistant messages in later turns.
/// </summary>
public class ReasoningCompatChatClientTests
{
    [Test]
    public async Task StreamingReasoningAlias_BecomesReasoningContent()
    {
        var raw = StreamingUpdate("""{"reasoning":"think"}""");
        var inner = new FakeChatClient(new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            RawRepresentation = raw
        });
        var client = new ReasoningCompatChatClient(inner);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);

        var reasoning = updates.ToChatResponse().Messages
            .Single().Contents.OfType<TextReasoningContent>().Single();
        reasoning.Text.ShouldBe("think");
    }

    [Test]
    public async Task StreamingReasoningContent_IsNotDuplicatedByAlias()
    {
        var raw = StreamingUpdate("""{"reasoning":"think","reasoning_content":"think"}""");
        var update = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            RawRepresentation = raw
        };
        // What MEAI itself already adds when reasoning_content is present.
        update.Contents.Add(new TextReasoningContent("think"));
        var client = new ReasoningCompatChatClient(new FakeChatClient(update));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var received in client.GetStreamingResponseAsync([new AiChatMessage(ChatRole.User, "hi")]))
            updates.Add(received);

        updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>()
            .ShouldHaveSingleItem().Text.ShouldBe("think");
    }

    [Test]
    public async Task NonStreamingReasoningAlias_BecomesReasoningContent()
    {
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString("""
            {
              "id": "chatcmpl-1",
              "object": "chat.completion",
              "created": 0,
              "model": "model",
              "choices": [{
                "index": 0,
                "message": {"role": "assistant", "content": "answer", "reasoning": "think"},
                "finish_reason": "stop"
              }]
            }
            """))!;
        var inner = new FakeChatClient(response: new ChatResponse(
            new AiChatMessage(ChatRole.Assistant, "answer"))
        {
            RawRepresentation = raw
        });
        var client = new ReasoningCompatChatClient(inner);

        var response = await client.GetResponseAsync([new AiChatMessage(ChatRole.User, "hi")]);

        var message = response.Messages.Single();
        message.Contents.OfType<TextReasoningContent>().Single().Text.ShouldBe("think");
        message.Contents.OfType<TextContent>().Single().Text.ShouldBe("answer");
    }

    [Test]
    public async Task AssistantReasoning_IsReplayedOnTheOpenAiAssistantMessage()
    {
        var inner = new FakeChatClient();
        var client = new ReasoningCompatChatClient(inner);
        var assistant = new AiChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("think"),
            new TextContent("answer"),
            new FunctionCallContent("call_1", "Tool", new Dictionary<string, object?> { ["x"] = 1 })
        ]);

        await foreach (var _ in client.GetStreamingResponseAsync(
            [new AiChatMessage(ChatRole.User, "hi"), assistant]))
        {
        }

        var sent = inner.Request.Last();
        var raw = sent.RawRepresentation.ShouldBeOfType<AssistantChatMessage>();
        raw.ToolCalls.ShouldHaveSingleItem().FunctionName.ShouldBe("Tool");

        var json = ModelReaderWriter.Write(raw, new ModelReaderWriterOptions("W")).ToString();
        json.ShouldContain("\"reasoning\":\"think\"");
        json.ShouldContain("\"answer\"");
        json.ShouldContain("\"tool_calls\"");
    }

    private static StreamingChatCompletionUpdate StreamingUpdate(string deltaJson)
    {
        var json = $$"""
            {
              "id": "chatcmpl-1",
              "object": "chat.completion.chunk",
              "created": 0,
              "model": "model",
              "choices": [{"index": 0, "delta": {{deltaJson}}, "finish_reason": null}]
            }
            """;
        return ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(json))!;
    }

    private sealed class FakeChatClient(
        ChatResponseUpdate? update = null,
        ChatResponse? response = null) : IChatClient
    {
        public List<AiChatMessage> Request { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Request.AddRange(messages);
            await Task.CompletedTask;
            if (update is not null)
                yield return update;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Request.AddRange(messages);
            return Task.FromResult(response ?? new ChatResponse());
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
