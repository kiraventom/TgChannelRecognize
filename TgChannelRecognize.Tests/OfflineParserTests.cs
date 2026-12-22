using Microsoft.EntityFrameworkCore;
using Serilog.Events;
using TgChannelLib.Model;
using TgChannelRecognize.Parsing;
using Xunit;

namespace TgChannelRecognize.Tests;

/// <summary>
/// Интеграционные проверки OfflineParser на временной SQLite-базе с настоящими миграциями:
/// (а) 60 постов с распознаваниями сохраняются целиком (регрессия D1: Recognizer больше не
/// очищает общий ChangeTracker), (б) лишние файлы в папке поста не ломают разбор,
/// (в) битые metadata пропускаются без записи в Cache, (г) повторный прогон идемпотентен,
/// (д) кэш читается одним батчевым SELECT'ом на день (P4), а не по запросу на пост.
/// </summary>
public class OfflineParserTests
{
    private const int Posts = 60;

    [Fact]
    public async Task All_Posts_Media_And_Recognitions_Are_Saved()
    {
        using var fixture = new OfflineBackupFixture(Posts);
        var events = new List<LogEvent>();

        var yielded = await RunParserAsync(fixture, events, addRecognitions: true);

        Assert.Equal(Posts, yielded);
        Assert.Empty(events.WithLevel(LogEventLevel.Error));
        Assert.Empty(events.WithLevel(LogEventLevel.Warning));

        using var check = new ChannelContext(fixture.Options);
        Assert.Equal(Posts, check.Posts.Count());
        Assert.Equal(Posts, check.Media.Count());
        Assert.Equal(Posts, check.Recognitions.Count());
        Assert.Equal(Posts, check.Cache.Count());

        var post1 = check.Posts
            .Include(p => p.Media)
            .ThenInclude(m => m.Recognitions)
            .Single(p => p.TelegramId == 1);

        Assert.Equal(fixture.PostDir(1), post1.DirPath);
        Assert.Equal("Пост номер 1, сообщение 1", post1.Text);
        Assert.Equal(OfflineBackupFixture.PostDate(1), post1.DT);
        Assert.False(post1.IsAlbum);

        var media1 = Assert.Single(post1.Media);
        // У Media.TelegramId — id поста, а не файла (файл — <fileId>.jpg из media.photo.id)
        Assert.Equal(1, media1.TelegramId);
        Assert.Equal(MediaType.Photo, media1.Type);
        Assert.Equal(fixture.MediaPath(1), media1.FilePath);
        Assert.Equal(OfflineBackupFixture.PostDate(1), media1.DT);

        var recognition1 = Assert.Single(media1.Recognitions);
        Assert.Equal("распознано " + media1.TelegramId, recognition1.Text);
        Assert.Equal(0.9f, recognition1.Confidence);

        // Каждый пост сохранил своё медиа и своё распознавание (D1: ничего не потеряно).
        var all = check.Posts
            .Include(p => p.Media)
            .ThenInclude(m => m.Recognitions)
            .ToList();
        Assert.Equal(Posts, all.Count);
        Assert.All(all, p =>
        {
            var media = Assert.Single(p.Media);
            Assert.Single(media.Recognitions);
        });
    }

    [Fact]
    public async Task Extra_Files_In_Post_Directory_Are_Ignored()
    {
        using var fixture = new OfflineBackupFixture(Posts);
        var events = new List<LogEvent>();

        File.WriteAllText(Path.Combine(fixture.PostDir(1), "notes.txt"), "заметка");
        File.WriteAllBytes(Path.Combine(fixture.PostDir(1), "thumb.jpg"), [1, 2, 3]);

        var yielded = await RunParserAsync(fixture, events, addRecognitions: true);

        Assert.Equal(Posts, yielded);
        Assert.Empty(events.WithLevel(LogEventLevel.Error));
        Assert.Equal(2, events.WithLevel(LogEventLevel.Warning).Count);

        using var check = new ChannelContext(fixture.Options);
        Assert.Equal(Posts, check.Posts.Count());
        Assert.Equal(Posts, check.Media.Count());
        Assert.Equal(Posts, check.Recognitions.Count());
        Assert.Equal(Posts, check.Cache.Count());

        var post1 = check.Posts.Include(p => p.Media).Single(p => p.TelegramId == 1);
        Assert.Equal(fixture.MediaPath(1), Assert.Single(post1.Media).FilePath);
    }

    [Fact]
    public async Task Malformed_Metadata_Is_Skipped_Without_Cache_Record()
    {
        using var fixture = new OfflineBackupFixture(Posts);
        var events = new List<LogEvent>();

        const int noIdPost = 2;
        const int brokenPost = 3;

        // metadata без "id"
        File.WriteAllText(fixture.MetadataPath(noIdPost), $$"""
            {
              "date": "{{OfflineBackupFixture.FormatDate(noIdPost)}}",
              "message": "Пост без id",
              "grouped_id": 0,
              "media": { "photo": { "id": {{OfflineBackupFixture.FileId(noIdPost)}} } }
            }
            """);

        // усечённый JSON
        File.WriteAllText(fixture.MetadataPath(brokenPost), "{ \"id\": 5, \"date\": ");

        var brokenMetadata = new[] { fixture.MetadataPath(noIdPost), fixture.MetadataPath(brokenPost) };
        var brokenDirs = new[] { fixture.PostDir(noIdPost), fixture.PostDir(brokenPost) };

        var yielded = await RunParserAsync(fixture, events, addRecognitions: true);

        Assert.Equal(Posts - 2, yielded);
        Assert.Single(events.WithLevel(LogEventLevel.Warning));
        Assert.Single(events.WithLevel(LogEventLevel.Error));

        using var check = new ChannelContext(fixture.Options);
        Assert.Equal(Posts - 2, check.Posts.Count());
        Assert.Equal(Posts - 2, check.Media.Count());
        Assert.Equal(Posts - 2, check.Recognitions.Count());
        Assert.Equal(Posts - 2, check.Cache.Count());

        var cachedPaths = check.Cache.Select(c => c.Path).ToList();
        Assert.All(brokenMetadata, path => Assert.DoesNotContain(path, cachedPaths));

        var postDirs = check.Posts.Select(p => p.DirPath).ToList();
        Assert.All(brokenDirs, dir => Assert.DoesNotContain(dir, postDirs));
        Assert.DoesNotContain(check.Posts.Include(p => p.Media), p => p.TelegramId == noIdPost || p.TelegramId == brokenPost);
    }

    [Fact]
    public async Task Second_Run_Is_Idempotent()
    {
        using var fixture = new OfflineBackupFixture(Posts);

        var firstYielded = await RunParserAsync(fixture, new List<LogEvent>(), addRecognitions: true);
        Assert.Equal(Posts, firstYielded);
        Assert.Equal(1, fixture.CacheCounter.CacheSelects);

        fixture.CacheCounter.Reset();
        var secondEvents = new List<LogEvent>();
        var secondYielded = await RunParserAsync(fixture, secondEvents, addRecognitions: true);

        Assert.Equal(0, secondYielded);
        Assert.Equal(1, fixture.CacheCounter.CacheSelects);
        Assert.Empty(secondEvents.WithLevel(LogEventLevel.Error));

        using var check = new ChannelContext(fixture.Options);
        Assert.Equal(Posts, check.Posts.Count());
        Assert.Equal(Posts, check.Media.Count());
        Assert.Equal(Posts, check.Recognitions.Count());
        Assert.Equal(Posts, check.Cache.Count());
    }

    [Fact]
    public async Task Cache_Is_Read_With_Single_Batched_Select_Per_Day()
    {
        using var fixture = new OfflineBackupFixture(Posts);

        var yielded = await RunParserAsync(fixture, new List<LogEvent>(), addRecognitions: true);

        Assert.Equal(Posts, yielded);
        Assert.Equal(1, fixture.CacheCounter.CacheSelects);
        Assert.Single(fixture.CacheCounter.CacheQueryTexts);
    }

    [Fact]
    public async Task Cache_Reads_Are_Chunked_For_Large_Days()
    {
        // 1200 > CACHE_QUERY_CHUNK_SIZE (500) → ceil(1200 / 500) = 3 SELECT'а на день.
        const int posts = 1200;
        using var fixture = new OfflineBackupFixture(posts);

        var yielded = await RunParserAsync(fixture, new List<LogEvent>(), addRecognitions: false);

        Assert.Equal(posts, yielded);
        Assert.Equal(3, fixture.CacheCounter.CacheSelects);

        using var check = new ChannelContext(fixture.Options);
        Assert.Equal(posts, check.Posts.Count());
        Assert.Equal(posts, check.Media.Count());
        Assert.Equal(posts, check.Cache.Count());
    }

    private static async Task<int> RunParserAsync(OfflineBackupFixture fixture, List<LogEvent> events, bool addRecognitions)
    {
        using var ctx = new ChannelContext(fixture.Options);
        var parser = new OfflineParser(TestLogger.Create(events), new RunOptions(fixture.ChannelDir), ctx);

        await parser.Init();

        var yielded = 0;
        await foreach (var media in parser.GetUnrecognizedMedia(CancellationToken.None))
        {
            // То же, что делает Recognizer.RecognizeImage: вешает распознавание на медиа.
            if (addRecognitions)
                media.Recognitions.Add(new TgChannelLib.Model.Recognition { Text = "распознано " + media.TelegramId, Confidence = 0.9f });

            ++yielded;
        }

        return yielded;
    }
}
