using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TgChannelLib.Model;

namespace TgChannelRecognize.Tests;

/// <summary>
/// Синтетический офлайн-бэкап канала для проверок OfflineParser:
/// временный каталог channel_&lt;id&gt;/&lt;yyyy-MM-dd&gt;/post_&lt;n&gt;_&lt;HH-mm-ss&gt;/ с metadata_&lt;id&gt;.json
/// и файлом &lt;fileId&gt;.jpg, плюс временная SQLite-база с настоящими миграциями (включая FTS).
/// Без Telegram, tesseract и ffmpeg.
/// </summary>
internal sealed class OfflineBackupFixture : IDisposable
{
    public const long ChannelId = 123456789L;
    public const string DayName = "2026-01-01";

    public string Root { get; }
    public string ChannelDir { get; }
    public string DayDir { get; }
    public string DbPath { get; }

    public CacheQueryCounter CacheCounter { get; } = new();

    public DbContextOptions<ChannelContext> Options { get; }

    public OfflineBackupFixture(int posts)
    {
        Root = TempFiles.NewTempDir("tgchannelrecognize_tests");
        ChannelDir = Path.Combine(Root, $"channel_{ChannelId}");
        DayDir = Path.Combine(ChannelDir, DayName);
        DbPath = Path.Combine(Root, "test.db");

        Directory.CreateDirectory(DayDir);

        Options = new DbContextOptionsBuilder<ChannelContext>()
            .UseSqlite($"Data Source={DbPath};")
            .AddInterceptors(CacheCounter)
            .Options;

        using (var ctx = new ChannelContext(Options))
            ctx.Database.Migrate();

        for (var i = 1; i <= posts; i++)
            WritePost(i);

        CacheCounter.Reset();
    }

    public static DateTime PostDate(int i) =>
        new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc).AddMinutes(i);

    public static long FileId(int i) => 100000L + i;

    public static string FormatDate(int i) =>
        PostDate(i).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public string PostDir(int i) =>
        Path.Combine(DayDir, $"post_{i}_{PostDate(i).ToString("HH-mm-ss", CultureInfo.InvariantCulture)}");

    public string MetadataPath(int i) => Path.Combine(PostDir(i), $"metadata_{i}.json");

    public string MediaPath(int i) => Path.Combine(PostDir(i), $"{FileId(i)}.jpg");

    public void WritePost(int i)
    {
        Directory.CreateDirectory(PostDir(i));

        if (!File.Exists(MediaPath(i)))
            File.WriteAllBytes(MediaPath(i), Enumerable.Repeat((byte)0xAB, 64).ToArray());

        File.WriteAllText(MetadataPath(i), FormatMetadata(i));
    }

    public static string FormatMetadata(int i) => $$"""
        {
          "id": {{i}},
          "date": "{{FormatDate(i)}}",
          "message": "Пост номер {{i}}, сообщение {{i}}",
          "grouped_id": 0,
          "media": { "photo": { "id": {{FileId(i)}} } }
        }
        """;

    public void Dispose()
    {
        TempFiles.DeleteDatabase(DbPath);
        TempFiles.TryDeleteDir(Root);
    }
}
