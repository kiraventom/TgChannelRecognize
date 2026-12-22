using Serilog.Events;
using TgChannelLib.Model;
using TgChannelRecognize.Video;
using Xunit;

namespace TgChannelRecognize.Tests;

/// <summary>
/// FrameExtractor не должен бросать исключения и должен возвращать пустой список на не-видео,
/// отсутствующем или битом файле. Тесты не требуют ffmpeg/ffprobe: без них RunTool возвращает
/// код -1, и извлечение кадров так же даёт пустой список.
/// </summary>
public class FrameExtractorTests : IDisposable
{
    private readonly string _dir;
    private readonly List<LogEvent> _events = new();
    private readonly FrameExtractor _extractor;

    public FrameExtractorTests()
    {
        _dir = TempFiles.NewTempDir("tgchannelrecognize_frames");
        _extractor = new FrameExtractor(TestLogger.Create(_events));
    }

    public void Dispose() => TempFiles.TryDeleteDir(_dir);

    [Fact]
    public async Task Photo_Media_Returns_Empty_List()
    {
        var path = Path.Combine(_dir, "photo.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xD9]);

        var media = new Media { TelegramId = 1, FilePath = path, Type = MediaType.Photo };

        var frames = await _extractor.ExtractFrames(media);

        Assert.Empty(frames);
        Assert.NotEmpty(_events.WithLevel(LogEventLevel.Error));
    }

    [Fact]
    public async Task Missing_File_Returns_Empty_List()
    {
        var media = new Media
        {
            TelegramId = 1,
            FilePath = Path.Combine(_dir, "does-not-exist.mp4"),
            Type = MediaType.Document,
        };

        var frames = await _extractor.ExtractFrames(media);

        Assert.Empty(frames);
        Assert.NotEmpty(_events.WithLevel(LogEventLevel.Error));
    }

    [Fact]
    public async Task Garbage_Document_Returns_Empty_List_Without_Exception()
    {
        var path = Path.Combine(_dir, "broken.mp4");
        File.WriteAllBytes(path, "это не видео, а мусорные байты"u8.ToArray());

        var media = new Media { TelegramId = 1, FilePath = path, Type = MediaType.Document };

        var frames = await _extractor.ExtractFrames(media);

        Assert.Empty(frames);
    }

    [Fact]
    public async Task Non_Video_Container_Returns_Empty_List()
    {
        // Расширение .mp4, но содержимое — не видео; ffprobe (если есть) вернёт ошибку,
        // без ffprobe RunTool вернёт -1 — в обоих случаях кадров нет и исключения нет.
        var path = Path.Combine(_dir, "audio-only.m4a");
        File.WriteAllBytes(path, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x4D, 0x34, 0x41]);

        var media = new Media { TelegramId = 1, FilePath = path, Type = MediaType.Document };

        var frames = await _extractor.ExtractFrames(media);

        Assert.Empty(frames);
    }
}
