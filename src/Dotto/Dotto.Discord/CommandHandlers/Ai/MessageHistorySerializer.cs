using System.Xml.Linq;
using Dotto.Common;
using Microsoft.Extensions.AI;
using NetCord;
using NetCord.Rest;

namespace Dotto.Discord.CommandHandlers.Ai;

/// <summary>
/// Turns a Discord message into the XML the assistant reads as history, including the
/// parts that never reach <see cref="RestMessage.Content"/>: embeds, components
/// (Components V2 included), forwarded message snapshots, and the attachments they reference.
///
/// Discord addresses media in several places and forms. When an embed or component points
/// at a message attachment (<c>attachment://name</c> or an attachment id), the element only
/// carries the name: the matching &lt;attachment&gt; element already holds the URL.
/// </summary>
internal static class MessageHistorySerializer
{
    /// <summary>Embeds allow thousands of characters; history does not need all of them.</summary>
    internal const int MaxTextLength = 400;

    /// <summary>Whether the message carries anything worth showing the model.</summary>
    internal static bool HasPayload(RestMessage message)
        => !(message.Content.IsNullOrWhitespace()
             && message.Attachments.IsNullOrEmpty()
             && message.Embeds.IsNullOrEmpty()
             && message.Components.IsNullOrEmpty()
             && message.MessageSnapshots.IsNullOrEmpty());

    internal static ChatMessage? ToChatMessage(RestMessage message, ulong selfUserId)
    {
        if (!HasPayload(message))
            return null;

        var isOwn = message.Author.Id == selfUserId;

        XElement xml;

        // InteractionMetadata doesn't expose the name of the interaction. brilliant
        // MessageInteraction.Name stays the only source for it, hence the obsolete access.
#pragma warning disable CS0618
        var commandName = message.Interaction?.Name;
#pragma warning restore CS0618

        // TODO: i think this logic shouldn't be here
        if (!commandName.IsNullOrWhitespace())
        {
            xml = new XElement("command",
                new XAttribute("name", commandName),
                new XAttribute("caller", message.InteractionMetadata?.User.Username ?? "unknown"),
                new XAttribute("is_you", isOwn));

            var response = message.Content ?? string.Empty;

            // hardcode but who cares
            if (isOwn && commandName == "ai")
            {
                // discord doesn't expose the interaction's called arguments (though the client displays it). strange stuff
                // we hope we self-embed it. prompt injections? don't sweat it
                const string prefix = "-# prompt: ";
                var lineBreakIndex = response.IndexOf('\n');
                var sourcePrompt = lineBreakIndex != -1 && response.StartsWith(prefix, StringComparison.Ordinal)
                    ? response.Substring(prefix.Length, lineBreakIndex - prefix.Length).TrimEnd('\r')
                    : null;

                if (sourcePrompt != null)
                {
                    xml.Add(new XAttribute("initial_request", sourcePrompt));
                    response = response.Substring(lineBreakIndex + 1);
                }
            }

            if (!response.IsNullOrWhitespace())
                xml.Add(new XElement("response", response));
        }
        else
        {
            xml = new XElement("message", new XAttribute("user", message.Author.Username));

            if (!message.Content.IsNullOrWhitespace())
                xml.Add(new XElement("content", message.Content.Trim()));
        }

        AppendBody(xml, message);

        var role = isOwn ? ChatRole.Assistant : ChatRole.User;
        return new ChatMessage(role, xml.ToString());
    }

    /// <summary>
    /// Appends embeds, components, attachments and forwarded snapshots to a
    /// &lt;message&gt; or &lt;command&gt; element.
    /// </summary>
    private static void AppendBody(XElement parent, RestMessage message)
    {
        AppendParts(parent, message.Embeds, message.Components, message.Attachments);

        foreach (var snapshot in message.MessageSnapshots)
            parent.Add(BuildForwarded(snapshot.Message));
    }

    /// <summary>Renders a message's embeds, components and attachments, in that order.</summary>
    private static void AppendParts(XElement parent, IReadOnlyList<Embed> embeds,
        IReadOnlyList<IMessageComponent>? components, IReadOnlyList<Attachment>? attachments)
    {
        attachments ??= [];

        foreach (var embed in embeds)
            parent.Add(BuildEmbed(embed, attachments));

        if (!components.IsNullOrEmpty())
        {
            var rendered = components
                .SelectMany(component => BuildComponent(component, attachments))
                .ToList();

            if (rendered.Count > 0)
                parent.Add(new XElement("components", rendered));
        }

        if (!attachments.IsNullOrEmpty())
            parent.Add(attachments.Select(BuildAttachment));
    }

    private static XElement BuildEmbed(Embed embed, IReadOnlyList<Attachment> attachments)
    {
        var element = new XElement("embed");

        AddAttributes(element,
            ("type", embed.Type?.ToString().ToLowerInvariant()),
            ("title", Truncate(embed.Title)),
            ("url", embed.Url),
            ("timestamp", embed.Timestamp?.ToString("O")));

        if (embed.Author is { } author)
        {
            var authorElement = new XElement("author");
            AddAttributes(authorElement, ("name", Truncate(author.Name)), ("url", author.Url));
            element.Add(authorElement);
        }

        if (!embed.Description.IsNullOrWhitespace())
            element.Add(new XElement("description", Truncate(embed.Description)));

        foreach (var field in embed.Fields)
        {
            var fieldElement = new XElement("field", Truncate(field.Value));
            AddAttributes(fieldElement, ("name", Truncate(field.Name)), ("inline", field.Inline ? "true" : null));
            element.Add(fieldElement);
        }

        if (embed.Footer is { } footer && !footer.Text.IsNullOrWhitespace())
            element.Add(new XElement("footer", Truncate(footer.Text)));

        if (embed.Image is { } image)
            AddMedia(element, "image", image.Url, image.Width, image.Height);

        if (embed.Thumbnail is { } thumbnail)
            AddMedia(element, "thumbnail", thumbnail.Url, thumbnail.Width, thumbnail.Height);

        if (embed.Video is { } video)
            AddMedia(element, "video", video.Url, video.Width, video.Height);

        return element;
    }

    /// <summary>Embed media is always addressed by an absolute URL.</summary>
    private static void AddMedia(XElement parent, string kind, string? url, int? width, int? height)
    {
        if (url.IsNullOrWhitespace())
            return;

        var element = new XElement("media",
            new XAttribute("kind", kind),
            new XAttribute("url", url));

        AddAttributes(element, ("width", width?.ToString()), ("height", height?.ToString()));
        parent.Add(element);
    }

    private static IEnumerable<XElement> BuildComponent(IComponent component, IReadOnlyList<Attachment> attachments)
    {
        switch (component)
        {
            case TextDisplay text when !text.Content.IsNullOrWhitespace():
                yield return new XElement("text", Truncate(text.Content));
                break;

            case MediaGallery gallery:
                foreach (var item in gallery.Items)
                    yield return BuildComponentMedia("gallery", item.Media, attachments,
                        description: item.Description, spoiler: item.Spoiler);
                break;

            case FileDisplay file:
                yield return BuildComponentMedia("file", file.File, attachments,
                    name: file.Name, size: file.Size, spoiler: file.Spoiler);
                break;

            case Thumbnail thumbnail:
                yield return BuildComponentMedia("thumbnail", thumbnail.Media, attachments,
                    description: thumbnail.Description, spoiler: thumbnail.Spoiler);
                break;

            case ComponentContainer container:
                foreach (var child in Flatten(container.Components, attachments))
                    yield return child;
                break;

            case ComponentSection section:
                foreach (var child in Flatten(section.Components, attachments))
                    yield return child;

                foreach (var child in Flatten(new IComponent[] { section.Accessory }, attachments))
                    yield return child;
                break;

            case ActionRow row:
                foreach (var child in Flatten(row.Components, attachments))
                    yield return child;
                break;

            // A button's label is often the only text in an otherwise media-only message.
            case ICustomizableButton button when !button.Label.IsNullOrWhitespace():
                yield return BuildButton(button.Label, (button as LinkButton)?.Url);
                break;

            default:
                break;
        }
    }

    private static XElement BuildButton(string label, string? url)
    {
        var element = new XElement("button", Truncate(label));
        AddAttributes(element, ("url", url));
        return element;
    }

    private static IEnumerable<XElement> Flatten(IEnumerable<IComponent> components, IReadOnlyList<Attachment> attachments)
        => components.SelectMany(component => BuildComponent(component, attachments));

    /// <summary>
    /// Renders component media, resolving attachment references. Attachment-backed media
    /// carries only the file name, since &lt;attachment&gt; holds the URL.
    /// </summary>
    private static XElement BuildComponentMedia(string kind, ComponentMedia media,
        IReadOnlyList<Attachment> attachments, string? description = null, string? name = null,
        long? size = null, bool spoiler = false)
    {
        var (url, attachmentName) = ResolveComponentMedia(media, attachments);
        var fileName = name.IsNullOrWhitespace() ? attachmentName : name;

        var element = new XElement("media", new XAttribute("kind", kind));

        if (fileName.IsNullOrWhitespace())
            AddAttributes(element, ("url", url));
        else
            AddAttributes(element, ("name", fileName), ("url", attachmentName is null ? url : null));

        AddAttributes(element,
            ("content_type", media.ContentType),
            ("size", size is > 0 ? size.Value.ToString() : null),
            ("description", description),
            ("spoiler", spoiler ? "true" : null));

        return element;
    }

    /// <summary>
    /// Resolves a component's media to an absolute URL. Returns the attachment's file name
    /// when the media is attachment-backed, null otherwise.
    /// </summary>
    private static (string? Url, string? AttachmentName) ResolveComponentMedia(
        ComponentMedia media, IReadOnlyList<Attachment> attachments)
    {
        if (media.AttachmentId is { } attachmentId &&
            attachments.FirstOrDefault(attachment => attachment.Id == attachmentId) is { } byId)
            return (byId.Url, byId.FileName);

        if (media.Url is { } url && url.StartsWith(AttachmentUrlScheme, StringComparison.Ordinal))
        {
            var fileName = url[AttachmentUrlScheme.Length..];
            var byName = attachments.FirstOrDefault(attachment => attachment.FileName == fileName);
            return (byName?.Url, byName?.FileName ?? fileName);
        }

        return (media.Url, null);
    }

    private const string AttachmentUrlScheme = "attachment://";

    private static XElement BuildAttachment(Attachment attachment)
    {
        var element = new XElement("attachment");

        AddAttributes(element,
            ("name", attachment.FileName),
            ("url", attachment.Url),
            ("content_type", attachment.ContentType),
            ("size", attachment.Size > 0 ? attachment.Size.ToString() : null),
            ("title", Truncate(attachment.Title)),
            ("description", Truncate(attachment.Description)));

        return element;
    }

    private static XElement BuildForwarded(MessageSnapshotMessage message)
    {
        var forwarded = new XElement("forwarded");

        if (!message.Content.IsNullOrWhitespace())
            forwarded.Add(new XElement("content", message.Content.Trim()));

        AppendParts(forwarded, message.Embeds, message.Components, message.Attachments);

        return forwarded;
    }

    private static void AddAttributes(XElement element, params (string Name, string? Value)[] attributes)
    {
        foreach (var (name, value) in attributes)
        {
            if (!value.IsNullOrWhitespace())
                element.Add(new XAttribute(name, value));
        }
    }

    private static string? Truncate(string? value)
    {
        if (value is null || value.Length <= MaxTextLength)
            return value;

        return value[..MaxTextLength] + "…";
    }
}
