using System.Text.Json;
using Serilog.Events;
using TgChannelLib.Model;
using TgChannelRecognize.Parsing;
using Xunit;

namespace TgChannelRecognize.Tests;

/// <summary>
/// PostParser.ParseItem: привязка комментариев к посту по replies.max_id.
/// Нечисловой max_id — это Warning и выход, а не исключение; 0 — «комментариев нет».
/// </summary>
public class PostParserTests
{
    private ConstChannelWithDiscussion _options = new();

    private const long ChannelId = 123456789L;
    private const long DiscussionGroupId = 987654321L;

    private sealed class ConstChannelWithDiscussion
    {
        public RunOptions WithDiscussion { get; } =
            new RunOptions(ChannelId, DiscussionGroupId);

        public RunOptions WithoutDiscussion { get; } =
            new RunOptions(ChannelId);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1]")]
    public void Non_Integer_MaxId_Logs_Warning_And_Returns(string maxIdJson)
    {
        var events = new List<LogEvent>();
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, []);
        var post = NewPost();

        using var doc = JsonDocument.Parse($$"""{ "id": 1, "replies": { "max_id": {{maxIdJson}} } }""");

        var ex = Record.Exception(() => parser.ParseItem(post, doc.RootElement));

        Assert.Null(ex);
        Assert.Empty(post.Comments);
        var warnings = events.WithLevel(LogEventLevel.Warning);
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.RenderMessage().Contains("non-integer max_id", StringComparison.Ordinal));
    }

    [Fact]
    public void Zero_MaxId_Means_No_Comments_And_No_Warning()
    {
        var events = new List<LogEvent>();
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, []);
        var post = NewPost();

        using var doc = JsonDocument.Parse("""
            { "id": 1, "replies": { "max_id": 0 } }
            """);

        parser.ParseItem(post, doc.RootElement);

        Assert.Empty(post.Comments);
        Assert.Empty(events);
    }

    [Fact]
    public void MaxId_Matches_CommentChain_And_Attaches_All_Chain_Comments()
    {
        var events = new List<LogEvent>();
        var comments = new[]
        {
            new CommentChain(42, new Dictionary<int, Comment>
            {
                [42] = new Comment { TelegramId = 42, Text = "корневой" },
                [43] = new Comment { TelegramId = 43, Text = "ответ" },
            }),
            new CommentChain(7, new Dictionary<int, Comment>
            {
                [7] = new Comment { TelegramId = 7, Text = "другая ветка" },
            }),
        };
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, comments);
        var post = NewPost();

        using var doc = JsonDocument.Parse("""
            { "id": 1, "replies": { "max_id": 42 } }
            """);

        parser.ParseItem(post, doc.RootElement);

        Assert.Equal(new[] { 42, 43 }, post.Comments.Select(c => c.TelegramId).OrderBy(id => id).ToArray());
        Assert.Empty(events);
    }

    [Fact]
    public void MaxId_Without_Matching_Chain_Logs_Warning_And_Attaches_Nothing()
    {
        var events = new List<LogEvent>();
        var comments = new[]
        {
            new CommentChain(7, new Dictionary<int, Comment>
            {
                [7] = new Comment { TelegramId = 7 },
            }),
        };
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, comments);
        var post = NewPost();

        using var doc = JsonDocument.Parse("""
            { "id": 1, "replies": { "max_id": 42 } }
            """);

        parser.ParseItem(post, doc.RootElement);

        Assert.Empty(post.Comments);
        Assert.NotEmpty(events.WithLevel(LogEventLevel.Warning));
    }

    [Fact]
    public void Already_Parsed_Album_Comments_Are_Not_Touched()
    {
        var events = new List<LogEvent>();
        var comments = new[]
        {
            new CommentChain(42, new Dictionary<int, Comment>
            {
                [42] = new Comment { TelegramId = 42 },
            }),
        };
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, comments);
        var post = NewPost();
        post.Comments.Add(new Comment { TelegramId = 100 });

        using var doc = JsonDocument.Parse("""
            { "id": 1, "replies": { "max_id": 42 } }
            """);

        parser.ParseItem(post, doc.RootElement);

        Assert.Equal(new[] { 100 }, post.Comments.Select(c => c.TelegramId).ToArray());
        Assert.Empty(events);
    }

    [Fact]
    public void Without_Discussion_Group_Replies_Are_Ignored()
    {
        var events = new List<LogEvent>();
        var comments = new[]
        {
            new CommentChain(42, new Dictionary<int, Comment>
            {
                [42] = new Comment { TelegramId = 42 },
            }),
        };
        var parser = new PostParser(TestLogger.Create(events), _options.WithoutDiscussion, comments);
        var post = NewPost();

        using var doc = JsonDocument.Parse("""{ "id": 1, "replies": { "max_id": 42 } }""");

        parser.ParseItem(post, doc.RootElement);

        Assert.Empty(post.Comments);
        Assert.Empty(events);
    }

    [Fact]
    public void Missing_Or_NonObject_Replies_Are_Ignored()
    {
        var events = new List<LogEvent>();
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, []);
        var post = NewPost();

        foreach (var json in new[]
                 {
                     """{ "id": 1 }""",
                     """{ "id": 1, "replies": null }""",
                     """{ "id": 1, "replies": true }""",
                     """{ "id": 1, "replies": [ { "max_id": 42 } ] }""",
                 })
        {
            using var doc = JsonDocument.Parse(json);
            parser.ParseItem(post, doc.RootElement);
        }

        Assert.Empty(post.Comments);
        Assert.Empty(events);
    }

    [Fact]
    public void Comment_Item_Is_Ignored()
    {
        var events = new List<LogEvent>();
        var parser = new PostParser(TestLogger.Create(events), _options.WithDiscussion, []);
        var comment = new Comment { TelegramId = 1 };

        using var doc = JsonDocument.Parse("""{ "id": 1, "replies": { "max_id": "abc" } }""");

        parser.ParseItem(comment, doc.RootElement);

        Assert.Empty(events);
    }

    private static Post NewPost() => new Post { TelegramId = 1 };
}
