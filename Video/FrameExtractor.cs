using System.Diagnostics;
using System.Globalization;
using Serilog;
using TgChannelLib.Model;

namespace TgChannelRecognize.Video;

public record FfmpegResult(int ExitCode, string Output, string Error);

public class FrameExtractor(ILogger logger)
{
    public async Task<IReadOnlyCollection<string>> ExtractFrames(Media media)
    {
        if (media.Type != MediaType.Document)
        {
            logger.Error("Can't extract frames from media of type {type}", media.Type.ToString());
            return [];
        }

        if (!File.Exists(media.FilePath))
        {
            logger.Error("File {filepath} does not exist", media.FilePath);
            return [];
        }

        // One ffprobe run tells both whether the file is a video in a supported container and how long it is.
        var probe = await Probe(media.FilePath);

        if (!probe.IsVideo)
            return [];

        if (probe.Duration is null)
        {
            logger.Error("Can't parse duration as double: \"{duration}\"", probe.DurationRaw ?? string.Empty);
            return [];
        }

        var frames = await ExtractFrames(media.FilePath, probe.Duration.Value);
        return frames;
    }

    private readonly record struct MediaProbe(bool IsVideo, double? Duration, string DurationRaw);

    // Probes container, streams and duration in a single ffprobe call. -select_streams V keeps the
    // previous behaviour: attached pictures (cover art) do not count as a video stream.
    private async Task<MediaProbe> Probe(string filepath)
    {
        var result = await RunFfprobe(
            "-v", "error",
            "-select_streams", "V",
            "-show_entries", "format=format_name,duration:stream=codec_type",
            "-of", "default=nw=1",
            filepath);

        if (result.ExitCode != 0)
        {
            logger.Information("{path}: Can't check container: ffprobe returned {exitCode}", filepath, result.ExitCode);
            return new MediaProbe(false, null, null);
        }

        var formatNames = new List<string>();
        var hasVideoStream = false;
        string durationRaw = null;
        double? duration = null;

        foreach (var line in result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("codec_type=", StringComparison.OrdinalIgnoreCase))
            {
                if (line["codec_type=".Length..].Trim().Equals("video", StringComparison.OrdinalIgnoreCase))
                    hasVideoStream = true;
            }
            else if (line.StartsWith("format_name=", StringComparison.OrdinalIgnoreCase))
            {
                formatNames.AddRange(line["format_name=".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            else if (line.StartsWith("duration=", StringComparison.OrdinalIgnoreCase))
            {
                durationRaw = line["duration=".Length..].Trim();

                if (double.TryParse(durationRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    duration = parsed;
            }
        }

        var isMovOrMp4Family = formatNames.Any(n =>
            n.Equals("mov", StringComparison.OrdinalIgnoreCase) ||
            n.Equals("mp4", StringComparison.OrdinalIgnoreCase));

        return new MediaProbe(isMovOrMp4Family && hasVideoStream, duration, durationRaw);
    }

    private async Task<IReadOnlyCollection<string>> ExtractFrames(string filepath, double duration, int frameCount = 5)
    {
        if (frameCount <= 0)
        {
            logger.Error("Can't extract {frameCount} frames", frameCount);
            return [];
        }

        var step = duration / (frameCount + 1);

        List<string> frames = [];

        for (int i = 0; i < frameCount; ++i)
        {
            var timestamp = step * (i + 1);
            var framePath = Path.ChangeExtension(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName().Replace(".", string.Empty)), ".png");

            var timestampArg = timestamp.ToString(CultureInfo.InvariantCulture);
            var result = await RunFfmpeg(
                "-hide_banner", "-y", "-ss", timestampArg, "-i", filepath, "-frames:v", "1", framePath);

            if (result.ExitCode != 0)
            {
                logger.Error("{file}: couldn't extract frame at {timestamp}, ffmpeg returned {exitCode}", filepath, timestampArg, result.ExitCode);
                DeleteFiles(frames.Append(framePath));
                return [];
            }

            if (File.Exists(framePath))
                frames.Add(framePath);
            else
                logger.Warning("{path}: ffmpeg returned 0, but frame [{i}] at {ts} '{framePath}' does not exist", filepath, i, timestampArg, framePath);
        }

        return frames;
    }

    private void DeleteFiles(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "Failed to delete frame {path}", file);
            }
        }
    }

    private static Task<FfmpegResult> RunFfmpeg(params string[] arguments) => RunTool("ffmpeg", arguments);

    private static Task<FfmpegResult> RunFfprobe(params string[] arguments) => RunTool("ffprobe", arguments);

    private static async Task<FfmpegResult> RunTool(string toolName, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = toolName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };

        try
        {
            if (!p.Start())
                return new FfmpegResult(-1, string.Empty, $"Failed to start process: {toolName}");
        }
        catch (Exception ex)
        {
            return new FfmpegResult(-1, string.Empty, ex.Message);
        }

        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();

        await p.WaitForExitAsync(CancellationToken.None);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new FfmpegResult(p.ExitCode, stdout, stderr);
    }
}
