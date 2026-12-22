using System.Runtime.CompilerServices;
using Serilog;
using TgChannelBackup.Core;
using TgChannelLib.Model;
using TL;

namespace TgChannelRecognize.Parsing;

public class NetworkParser(ILogger logger, RunOptions runOptions, ChannelContext context, TelegramService telegramService, MessageProcessor messageProcessor) : MetadataParser(logger, context)
{
    protected override bool IgnoreMismatch => true;

    public override async Task Init()
    {
        await telegramService.LogIn();
        await SaveChannelUsername();
    }

    private async Task SaveChannelUsername()
    {
        var username = await telegramService.GetChannelUsername(runOptions.ChannelId);

        if (string.IsNullOrEmpty(username))
            Logger.Information("Channel {channelId} has no public username", runOptions.ChannelId);
        else
            Logger.Information("Channel {channelId} username is @{username}", runOptions.ChannelId, username);

        var metadata = await Context.ChannelMetadata.FindAsync(runOptions.ChannelId);
        if (metadata is not null && metadata.Username == username)
            return;

        if (metadata is null)
        {
            metadata = new ChannelMetadata { ChannelId = runOptions.ChannelId };
            Context.ChannelMetadata.Add(metadata);
        }

        metadata.Username = username;
        await Context.SaveChangesAsync();
    }

    protected override async IAsyncEnumerable<Media> ParseChannel(IReadOnlyCollection<CommentChain> comments, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = await telegramService.GetChannelById(runOptions.ChannelId);
        var startId = Context.Posts.Any() ? Context.Posts.Select(p => p.TelegramId).Max() : 0;
        var postParser = new PostParser(Logger, runOptions, comments);

        string lastDayPath = null;
        await foreach (var result in ProcessMessages(channel, startId, ct))
        {
            ct.ThrowIfCancellationRequested();

            if (result is null || !result.Success)
                continue;

            var postPath = Path.GetDirectoryName(result.Path);
            var dayPath = Path.GetDirectoryName(postPath);

            if (lastDayPath == dayPath)
                continue;

            if (lastDayPath is null)
            {
                lastDayPath = dayPath;
                continue;
            }

            if (lastDayPath != dayPath)
            {
                await foreach (var media in ParseDay<Post>(postParser, lastDayPath, ct))
                    yield return media;

                if (TryDeleteTempDay(lastDayPath))
                    Logger.Information("Day {day} recognized, deleted", lastDayPath);

                lastDayPath = dayPath;
            }
        }

        if (lastDayPath != null)
        {
            await foreach (var media in ParseDay<Post>(postParser, lastDayPath, ct))
                yield return media;

            TryDeleteTempDay(lastDayPath);
        }
    }

    private bool TryDeleteTempDay(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Logger.Error("Refusing to delete empty day path");
            return false;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), Program.PROJECT_NAME);
        var fullPath = Path.GetFullPath(path);
        var fullTempRoot = Path.GetFullPath(tempRoot);
        var tempRootPrefix = fullTempRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullTempRoot
            : fullTempRoot + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!fullPath.StartsWith(tempRootPrefix, comparison))
        {
            Logger.Error("Refusing to delete day path {path}: it is outside of {root}", fullPath, fullTempRoot);
            return false;
        }

        if (!Directory.Exists(fullPath))
            return false;

        Directory.Delete(fullPath, recursive: true);
        return true;
    }

    private async IAsyncEnumerable<DownloadResult> ProcessMessages(InputPeerChannel channel, long startId, [EnumeratorCancellation] CancellationToken ct)
    {
        var basePath = Path.Combine(Path.GetTempPath(), Program.PROJECT_NAME);

        await foreach (var messageBase in telegramService.ScrollHistory(channel, (int)startId))
        {
            ct.ThrowIfCancellationRequested();

            if (messageBase is not Message message)
                continue;
            
            var postPath = MessageProcessor.BuildPath(basePath, message);

            DownloadResult result;
            try
            {
                result = await messageProcessor.ProcessMessage(message, postPath, false, ct);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to fetch {message_id}", message.ID);
                result = new DownloadResult() { Success = false };
            }

            yield return result;
        }
    }

    private async Task<InputPeerChannel> GetDiscussionGroup(InputPeerChannel channel)
    {
        InputPeerChannel discussionGroup = null;
       
        if (runOptions.HasDiscussionGroup)
        {
            discussionGroup = await telegramService.GetCommentsGroup(channel);
            if (discussionGroup is null)
            {
                Logger.Error("Failed to get discussion group of channel {channelId}", runOptions.ChannelId);
            }
            else if (discussionGroup.ID != runOptions.DiscussionGroupId)
            {
                Logger.Error("Discussion group of channel has ID={groupId}, but user specified {userId}", discussionGroup.ID, runOptions.DiscussionGroupId);
                discussionGroup = null;
            }
        }

        return discussionGroup;
    }

    protected override async Task<IReadOnlyCollection<CommentChain>> ParseComments(CancellationToken ct)
    {
        // Comments parsing is not implemented yet: it must not fail the run and must not
        // touch Telegram unless the discussion group was explicitly requested.
        if (!runOptions.HasDiscussionGroup)
            return [];

        var channel = await telegramService.GetChannelById(runOptions.ChannelId);
        var discussionGroup = await GetDiscussionGroup(channel);

        if (discussionGroup is null)
        {
            Logger.Warning("Discussion group is unavailable, comments are not parsed");
            return [];
        }

        Logger.Warning("Comments parsing is yet to implemented");
        return [];
    }

    protected override MetadataCache BuildCache(string file, out FileInfo fileInfo)
    {
        fileInfo = null;

        try
        {
            fileInfo = new FileInfo(file);
        }
        catch (Exception e)
        {
            Logger.Error(e.Message);
            Logger.Error("Failed to read file {file}, skipping", file);
            return null;
        }

        return new MetadataCache
        {
            Path = file,
        };
    }

}

