using System.Runtime.CompilerServices;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Prompts;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Tests.Mocks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The overview record is filled inside the assistant, on every path that has a session id; the
/// command handler only persists it. These tests pin that split, including the failure paths where
/// the record cannot be derived from the returned response.
/// </summary>
public class ChatAssistantOverviewTests
{
    private static readonly AiSettings Settings = new()
    {
        BaseUrl = new Uri("http://localhost"),
        ApiKey = "test",
        AssistantModel = "test",
        ChatAssistant = new ChatAssistantSettings()
    };

    [Test]
    public async Task Invoke_FillsTheOverviewWithTheAnswerAndCalls()
    {
        var context = CreateContext();
        var assistant = CreateAssistant(new ScriptedClient("hello there"));

        var response = await assistant.Invoke(context, CancellationToken.None);

        var overview = context.Overview.ShouldNotBeNull();
        overview.Answer.ShouldBe("hello there");
        overview.Prompt.ShouldBe("hello");
        overview.Outcome.ShouldBe(SessionOverviewOutcome.Answered);
        overview.SessionId.Length.ShouldBe(6);
        overview.Turns.ShouldBe(1);
        overview.CallerId.ShouldBe(42UL);
        overview.ChannelId.ShouldBe(7UL);

        // The advertised id must be the one `ForkSession` accepts, not the timestamped run id.
        response.SessionId.ShouldBe(overview.SessionId);
    }

    [Test]
    public async Task Invoke_WhenTheProviderThrows_RecordsTheFailureAndKeepsIt()
    {
        var context = CreateContext();
        var assistant = CreateAssistant(new ThrowingClient(new InvalidOperationException("boom")));

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => assistant.Invoke(context, CancellationToken.None));

        thrown.Message.ShouldBe("boom");

        var overview = context.Overview.ShouldNotBeNull();
        overview.Outcome.ShouldBe(SessionOverviewOutcome.ProviderError);
        overview.Error.ShouldNotBeNull();
        overview.Error.ShouldContain("InvalidOperationException");
    }

    [Test]
    public async Task Invoke_WhenCancelled_RecordsCancellationWithoutAnError()
    {
        var context = CreateContext();
        var assistant = CreateAssistant(new ThrowingClient(new OperationCanceledException()));

        await Should.ThrowAsync<OperationCanceledException>(
            () => assistant.Invoke(context, CancellationToken.None));

        var overview = context.Overview.ShouldNotBeNull();
        overview.Outcome.ShouldBe(SessionOverviewOutcome.Cancelled);
        overview.Error.ShouldBeNull();
    }

    [Test]
    public async Task Invoke_FailureBeforeTheAssistant_LeavesNoOverview()
    {
        var context = CreateContext();
        var assistant = CreateAssistant(new ScriptedClient("unused"), new ThrowingPrompt("prompt broke"));

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => assistant.Invoke(context, CancellationToken.None));

        thrown.Message.ShouldBe("prompt broke");
        context.Overview.ShouldBeNull();
    }

    private static ChatAssistantContext CreateContext() => new()
    {
        CallerId = 42,
        CallerName = "tester",
        ChannelId = 7,
        GuildId = 9,
        Messages = [new ChatMessage(ChatRole.User, "hello")]
    };

    private static ChatAssistant CreateAssistant(
        IChatClient client,
        IPromptProvider? prompt = null)
    {
        var configuration = new StubInteractionConfiguration().With(Settings);
        configuration.SetScope(new InteractionScope(null, 7, 42));

        var factory = Substitute.For<IAiAgentFactory>();
        factory.CreateChatClient(Arg.Any<AiSettings>()).Returns(client);
        factory.BuildTools(Arg.Any<AgentRun>(), Arg.Any<ulong>()).Returns([]);

        var sandbox = Substitute.For<ISandbox>();
        sandbox.InitializeAsync(Arg.Any<string>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SandboxMetadata>(null!));

        var store = Substitute.For<ISessionHistoryStore>();
        store.ExistsAsync(Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        store.SaveAsync(
                Arg.Any<ulong>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        prompt ??= PromptReturning("You are a test assistant.");

        return new ChatAssistant(
            new ContextAccessor(),
            configuration,
            Options.Create(new SandboxOptions { Enabled = true }),
            NullLogger<ChatAssistant>.Instance,
            prompt,
            sandbox,
            factory,
            store,
            new SteeringRegistry());
    }

    private static IPromptProvider PromptReturning(string text)
    {
        var prompt = Substitute.For<IPromptProvider>();
        prompt.RenderAsync(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(text));
        return prompt;
    }

    private sealed class ThrowingPrompt(string message) : IPromptProvider
    {
        public Task<string?> RenderAsync(string key, object context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(message);
    }

    /// <summary>Streams one assistant text response, then a clean stop.</summary>
    private sealed class ScriptedClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingClient(Exception exception) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromException<ChatResponse>(exception);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (exception is not null)
                throw exception;

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
