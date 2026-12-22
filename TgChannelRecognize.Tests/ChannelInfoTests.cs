using Serilog.Events;
using TgChannelLib;
using Xunit;

namespace TgChannelRecognize.Tests;

/// <summary>
/// RunOptions/ChannelInfo: id канала и группы обсуждения берутся либо из каталогов
/// офлайн-бэкапа (channel_&lt;id&gt;, group_&lt;id&gt;), либо из аргументов сетевого режима.
/// </summary>
public class ChannelInfoTests
{
    [Fact]
    public void Offline_ChannelDir_Parses_ChannelId()
    {
        var events = new List<LogEvent>();
        var options = new RunOptions(Path.Combine("/backup", "channel_123456789"));

        var info = new ChannelInfo(TestLogger.Create(events), options);

        Assert.Equal(123456789L, info.ChannelId);
        Assert.Null(info.DiscussionGroupId);
        Assert.False(info.HasDiscussionGroup);
        Assert.Equal(RunMode.Offline, options.RunMode);
        Assert.Empty(events);
    }

    [Fact]
    public void Offline_ChannelDir_With_Trailing_Separator_Parses_ChannelId()
    {
        var options = new RunOptions(Path.Combine("/backup", "channel_123456789") + Path.DirectorySeparatorChar);

        var info = new ChannelInfo(new LoggerStub(), options);

        Assert.Equal(123456789L, info.ChannelId);
    }

    [Theory]
    [InlineData("group_987654321")]
    [InlineData("discussion_987654321")]
    [InlineData("chat_987654321")]
    public void Offline_DiscussionGroupDir_Parses_GroupId_After_Underscore(string discussionDirName)
    {
        var events = new List<LogEvent>();
        var options = new RunOptions(
            Path.Combine("/backup", "channel_123456789"),
            Path.Combine("/backup", discussionDirName));

        var info = new ChannelInfo(TestLogger.Create(events), options);

        Assert.Equal(123456789L, info.ChannelId);
        Assert.Equal(987654321L, info.DiscussionGroupId);
        Assert.True(info.HasDiscussionGroup);
        Assert.True(options.HasDiscussionGroup);
        Assert.Empty(events);
    }

    [Fact]
    public void Offline_DiscussionGroupDir_Without_Underscore_Logs_Error_And_Leaves_GroupId_Null()
    {
        var events = new List<LogEvent>();
        var options = new RunOptions(
            Path.Combine("/backup", "channel_123456789"),
            Path.Combine("/backup", "group"));

        var info = new ChannelInfo(TestLogger.Create(events), options);

        Assert.Equal(123456789L, info.ChannelId);
        Assert.Null(info.DiscussionGroupId);
        Assert.False(info.HasDiscussionGroup);
        Assert.NotEmpty(events.WithLevel(LogEventLevel.Error));
    }

    [Fact]
    public void Offline_DiscussionGroupDir_With_NonNumeric_Id_Logs_Error_And_Leaves_GroupId_Null()
    {
        var events = new List<LogEvent>();
        var options = new RunOptions(
            Path.Combine("/backup", "channel_123456789"),
            Path.Combine("/backup", "group_abc"));

        var info = new ChannelInfo(TestLogger.Create(events), options);

        Assert.Equal(123456789L, info.ChannelId);
        Assert.Null(info.DiscussionGroupId);
        Assert.NotEmpty(events.WithLevel(LogEventLevel.Error));
    }

    [Fact]
    public void Offline_ChannelDir_With_NonNumeric_Id_Throws()
    {
        var options = new RunOptions(Path.Combine("/backup", "channel_abc"));

        Assert.Throws<NotSupportedException>(() => new ChannelInfo(new LoggerStub(), options));
    }

    [Fact]
    public void Network_Mode_Takes_Ids_From_RunOptions()
    {
        var options = new RunOptions(123456789L, 987654321L);

        var info = new ChannelInfo(new LoggerStub(), options);

        Assert.Equal(RunMode.Network, options.RunMode);
        Assert.Equal(123456789L, info.ChannelId);
        Assert.Equal(987654321L, info.DiscussionGroupId);
        Assert.True(info.HasDiscussionGroup);
        Assert.True(options.HasDiscussionGroup);
        Assert.Equal(123456789L, options.ChannelId);
    }

    [Fact]
    public void Network_Mode_Without_DiscussionGroup()
    {
        var options = new RunOptions(123456789L);

        var info = new ChannelInfo(new LoggerStub(), options);

        Assert.Equal(123456789L, info.ChannelId);
        Assert.Null(info.DiscussionGroupId);
        Assert.False(info.HasDiscussionGroup);
        Assert.False(options.HasDiscussionGroup);
    }

    [Fact]
    public void ChannelTag_Is_Not_Set_Offline()
    {
        var options = new RunOptions(Path.Combine("/backup", "channel_123456789"));
        var info = new ChannelInfo(new LoggerStub(), options);

        Assert.Null(((IChannelInfo)info).ChannelTag);
    }
}
