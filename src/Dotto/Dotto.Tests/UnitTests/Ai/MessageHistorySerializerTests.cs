using Dotto.Discord.CommandHandlers.Ai;
using Microsoft.Extensions.AI;
using NetCord;
using NetCord.JsonModels;
using NetCord.Rest;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Pins what a Discord message becomes in the assistant's history: content, embeds,
/// components, forwarded snapshots, and the attachments they reference.
/// </summary>
public class MessageHistorySerializerTests
{
    private const ulong SelfId = 999;

    /// <summary>
    /// <see cref="RestMessage"/> dereferences every collection it receives, while Discord
    /// omits some of them, so tests must supply the arrays the API would.
    /// </summary>
    private static RestMessage Message(JsonMessage json)
    {
        json.MentionedUsers ??= [];
        json.MentionedRoleIds ??= [];
        json.MentionedChannels ??= [];
        json.Reactions ??= [];
        json.Stickers ??= [];
        json.Embeds ??= [];
        json.Attachments ??= [];
        json.Components ??= [];
        json.MessageSnapshots ??= [];

        return new RestMessage(json, client: null!);
    }

    private static JsonUser User(string username, ulong id = 30) => new() { Id = id, Username = username };

    [Test]
    public void ToChatMessage_ShouldKeepEmbedOnlyMessage()
    {
        var message = Message(new JsonMessage
        {
            Id = 10,
            ChannelId = 20,
            Author = User("alice"),
            Embeds =
            [
                new JsonEmbed
                {
                    Type = EmbedType.Rich,
                    Title = "Article",
                    Description = "Something happened",
                    Url = "https://example.com/article",
                    Author = new JsonEmbedAuthor { Name = "Author", Url = "https://example.com/author" },
                    Footer = new JsonEmbedFooter { Text = "Footer" },
                    Fields = [new JsonEmbedField { Name = "Field", Value = "Value", Inline = true }],
                    Image = new JsonEmbedImage { Url = "https://cdn.example.com/image.png", Width = 640, Height = 480 },
                    Thumbnail = new JsonEmbedThumbnail { Url = "https://cdn.example.com/thumb.png" },
                }
            ],
        });

        var chat = MessageHistorySerializer.ToChatMessage(message, SelfId);

        chat.ShouldNotBeNull();
        chat!.Role.ShouldBe(ChatRole.User);

        var text = chat.Text;
        text.ShouldContain("<embed type=\"rich\" title=\"Article\" url=\"https://example.com/article\"");
        text.ShouldContain("<author name=\"Author\" url=\"https://example.com/author\" />");
        text.ShouldContain("<description>Something happened</description>");
        text.ShouldContain("<field name=\"Field\" inline=\"true\">Value</field>");
        text.ShouldContain("<footer>Footer</footer>");
        text.ShouldContain("<media kind=\"image\" url=\"https://cdn.example.com/image.png\" width=\"640\" height=\"480\" />");
        text.ShouldContain("<media kind=\"thumbnail\" url=\"https://cdn.example.com/thumb.png\" />");
    }

    [Test]
    public void ToChatMessage_ShouldResolveComponentAttachmentsByNameAndId()
    {
        // Components V2 messages carry no content at all.
        var message = Message(new JsonMessage
        {
            Id = 10,
            ChannelId = 20,
            Author = User("bob"),
            Content = null,
            Attachments =
            [
                new JsonAttachment
                {
                    Id = 7,
                    FileName = "cat.png",
                    Url = "https://cdn.discordapp.com/attachments/1/2/cat.png",
                    ContentType = "image/png",
                    Size = 1234,
                },
                new JsonAttachment
                {
                    Id = 8,
                    FileName = "report.pdf",
                    Url = "https://cdn.discordapp.com/attachments/1/2/report.pdf",
                    ContentType = "application/pdf",
                    Size = 5678,
                },
            ],
            Components =
            [
                new JsonComponentContainerComponent
                {
                    Type = ComponentType.Container,
                    Components =
                    [
                        new JsonTextDisplayComponent { Type = ComponentType.TextDisplay, Content = "Look at these" },
                        new JsonMediaGalleryComponent
                        {
                            Type = ComponentType.MediaGallery,
                            Items =
                            [
                                new JsonMediaGalleryItem
                                {
                                    Media = new JsonComponentMedia { Url = "attachment://cat.png", AttachmentId = 7 },
                                    Description = "a cat",
                                },
                                new JsonMediaGalleryItem
                                {
                                    Media = new JsonComponentMedia { Url = "https://cdn.example.com/external.png" },
                                },
                            ],
                        },
                        new JsonFileDisplayComponent
                        {
                            Type = ComponentType.File,
                            File = new JsonComponentMedia { Url = "report.pdf", AttachmentId = 8 },
                            Name = "report.pdf",
                            Size = 5678,
                        },
                    ],
                }
            ],
        });

        var chat = MessageHistorySerializer.ToChatMessage(message, SelfId);

        chat.ShouldNotBeNull();
        var text = chat!.Text;

        text.ShouldContain("<components>");
        text.ShouldContain("<text>Look at these</text>");

        // Attachment-backed media references the attachment by name; the URL lives on <attachment>.
        text.ShouldContain("<media kind=\"gallery\" name=\"cat.png\" description=\"a cat\" />");
        text.ShouldContain("<media kind=\"file\" name=\"report.pdf\" size=\"5678\" />");

        // External media keeps its own URL.
        text.ShouldContain("<media kind=\"gallery\" url=\"https://cdn.example.com/external.png\" />");

        text.ShouldContain("<attachment name=\"cat.png\" url=\"https://cdn.discordapp.com/attachments/1/2/cat.png\" content_type=\"image/png\" size=\"1234\" />");
        text.ShouldContain("<attachment name=\"report.pdf\" url=\"https://cdn.discordapp.com/attachments/1/2/report.pdf\" content_type=\"application/pdf\" size=\"5678\" />");
    }

    [Test]
    public void ToChatMessage_ShouldRenderForwardedSnapshot()
    {
        var message = Message(new JsonMessage
        {
            Id = 10,
            ChannelId = 20,
            Author = User("carol"),
            Content = null,
            MessageReference = new JsonMessageReference
            {
                Type = MessageReferenceType.Forward,
                MessageId = 5,
                ChannelId = 6,
            },
            MessageSnapshots =
            [
                new JsonMessageSnapshot
                {
                    Message = new JsonMessageSnapshotMessage
                    {
                        Type = MessageType.Default,
                        Content = "the original text",
                        MentionedUsers = [],
                        MentionedRoleIds = [],
                        Stickers = [],
                        Components = [],
                        Attachments =
                        [
                            new JsonAttachment
                            {
                                FileName = "forwarded.png",
                                Url = "https://cdn.discordapp.com/attachments/5/6/forwarded.png",
                                ContentType = "image/png",
                                Size = 42,
                            }
                        ],
                        Embeds = [new JsonEmbed { Title = "forwarded title" }],
                    },
                }
            ],
        });

        var chat = MessageHistorySerializer.ToChatMessage(message, SelfId);

        chat.ShouldNotBeNull();
        var text = chat!.Text;

        text.ShouldContain("<forwarded>");
        text.ShouldContain("<content>the original text</content>");
        text.ShouldContain("<embed title=\"forwarded title\" />");
        text.ShouldContain("<attachment name=\"forwarded.png\" url=\"https://cdn.discordapp.com/attachments/5/6/forwarded.png\" content_type=\"image/png\" size=\"42\" />");
    }

    [Test]
    public void ToChatMessage_ShouldExtractOwnAiPromptFromCommandResponse()
    {
        var message = Message(new JsonMessage
        {
            Id = 10,
            ChannelId = 20,
            Author = User("dotto", SelfId),
            Content = "-# prompt: hello there\nHi!",
            // JsonMessage.Interaction is obsolete in favour of InteractionMetadata, which carries
            // no command name; the serializer still reads Name from the interaction.
#pragma warning disable CS0618
            Interaction = new JsonMessageInteraction { Name = "ai", User = User("alice") },
#pragma warning restore CS0618
            InteractionMetadata = new JsonMessageInteractionMetadata { User = User("alice") },
        });

        var chat = MessageHistorySerializer.ToChatMessage(message, SelfId);

        chat.ShouldNotBeNull();
        chat!.Role.ShouldBe(ChatRole.Assistant);
        chat.Text.ShouldContain("initial_request=\"hello there\"");
        chat.Text.ShouldContain("<response>Hi!</response>");
    }

    [Test]
    public void ToChatMessage_ShouldDropMessageWithNothingToShow()
    {
        var message = Message(new JsonMessage
        {
            Id = 10,
            ChannelId = 20,
            Author = User("dave"),
            Content = "   ",
        });

        MessageHistorySerializer.ToChatMessage(message, SelfId).ShouldBeNull();
    }
}
