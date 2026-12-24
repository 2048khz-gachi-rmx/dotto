using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Images;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The image inbox: images that leave it exactly once.
/// </summary>
public class ImageInboxTests
{
    private static LoadedImage Image(string label) => new(
        label,
        new DataContent(new ReadOnlyMemory<byte>([1, 2, 3]), "image/png"),
        new ImageInfo(ImageFormat.Png, 10, 10, false, 1),
        3,
        false,
        1);

    [Test]
    public void Drain_TakesEverythingOnce()
    {
        var inbox = new ImageInbox();
        inbox.Enqueue(Image("cat.png"));
        inbox.Enqueue(Image("dog.png"));

        inbox.Drain().Count.ShouldBe(2);
        inbox.Drain().ShouldBeEmpty();
    }

    [Test]
    public void Message_CarriesTextAndEveryImage()
    {
        var message = ImageMessages.Build([Image("cat.png"), Image("dog.png")]);

        message.Role.ShouldBe(ChatRole.User);
        message.Contents.OfType<DataContent>().Count().ShouldBe(2);
        message.Text.ShouldContain("cat.png");
        message.Text.ShouldContain("dog.png");
    }

    [Test]
    public void Message_SaysWhenAnImageIsOnlyItsFirstFrame()
    {
        var animated = new LoadedImage(
            "loop.gif",
            new DataContent(new ReadOnlyMemory<byte>([1]), "image/png"),
            new ImageInfo(ImageFormat.Png, 8, 8, true, 4),
            1,
            true,
            4);

        var message = ImageMessages.Build([animated]);

        message.Text.ShouldContain("animated");
        message.Text.ShouldContain("first frame");
        message.Text.ShouldContain("4 frames");
    }

    [Test]
    public void Hook_AddsNothingWhenTheInboxIsEmpty()
    {
        var inbox = new ImageInbox();
        var hook = new ImageDeliveryHooks(inbox);

        hook.OnTurnCompleted(new AgentRun(), CancellationToken.None).ShouldBeNull();
    }

    [Test]
    public async Task Hook_AppendsTheImagesAfterTheToolMessage()
    {
        var inbox = new ImageInbox();
        var hook = new ImageDeliveryHooks(inbox);
        var run = new AgentRun();
        run.Append(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "loaded")]));
        inbox.Enqueue(Image("cat.png"));

        var step = hook.OnTurnCompleted(run, CancellationToken.None);
        step.ShouldNotBeNull();
        await step(run, CancellationToken.None);

        run.Messages.Length.ShouldBe(2);
        run.Messages[0].Role.ShouldBe(ChatRole.Tool);
        run.Messages[1].Role.ShouldBe(ChatRole.User);
        run.Messages[1].Contents.OfType<DataContent>().Count().ShouldBe(1);
        inbox.Pending.ShouldBeEmpty();

        // A second delivery point in the same turn must not append the same image again.
        hook.OnTurnCompleted(run, CancellationToken.None).ShouldBeNull();
        run.Messages.Length.ShouldBe(2);
    }
}
