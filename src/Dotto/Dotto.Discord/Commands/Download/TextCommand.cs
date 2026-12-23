using Dotto.Common;
using Dotto.Discord.CommandHandlers.Download;
using Microsoft.Extensions.DependencyInjection;
using NetCord.Rest;
using NetCord.Services.Commands;

namespace Dotto.Discord.Commands.Download;

public class TextCommand(IServiceProvider serviceProvider, RestClient client) : CommandModule<CommandContext>
{
    private readonly DownloadCommandHandler _downloadHandler = serviceProvider.GetRequiredService<DownloadCommandHandler>();
    
    [Command("dl")]
    public async Task InvokeMessage(string uriString, bool audioOnly = false)
    {
        if (!uriString.TryParseUrl(out var uri))
        {
            await ReplyAsync(new() { Content = "No URL matched" });
            return;
        }

        // capture the typing state resource
        var typingTask = client.EnterTypingScopeAsync(Context.Message.ChannelId).AsTask();
        
        try
        {
            var uploadLimit = DownloadCommandHandler.GetMaxDiscordFileSize(Context.Guild);
            var msg = await _downloadHandler.CreateMessage<ReplyMessageProperties>(uri, audioOnly, uploadLimit);
            await using var _ = msg;
            var replyTask = ReplyAsync(msg.Message);
            
            await Context.Message.SuppressEmbeds();
            var newMessage = await replyTask;
            await _downloadHandler.LogDownloadedMedia(newMessage, msg, Context.User.Id);
        }
        finally
        {
            _ = typingTask.ContinueWith(task => task.Result.Dispose());
        }
    }
}