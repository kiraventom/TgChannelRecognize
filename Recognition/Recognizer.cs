using Serilog;
using TgChannelLib.Model;
using TgChannelRecognize.Video;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TgChannelRecognize.Recognition;

public class Recognizer(ILogger logger, Config config, FrameExtractor frameExtractor)
{
    private const string DEFAULT_TESSERACT_FILENAME = "tesseract";
    private const string TSV_TYPE = "tsv";
    private const string TSV_EXTENSION = $".{TSV_TYPE}";
    private const float CONFIDENCE_THRESHOLD = 0.75f;

    // Tesseract language codes: "eng", "rus", "osd", "chi_sim" (no script/ components)
    private static readonly Regex LANGUAGE_PATTERN = new("^[a-z]{2,3}([_-][A-Za-z0-9]+)?$", RegexOptions.Compiled);

    // Progress log step: report every N recognized files
    private const int RECOGNIZED_LOG_STEP = 50;

    private string TesseractFile => string.IsNullOrEmpty(config.TesseractFile) ? DEFAULT_TESSERACT_FILENAME : config.TesseractFile;

    private int _totalRecognizedCount = 0;

    private async Task RecognizeMedia(Media media, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        switch (media.Type)
        {
            case MediaType.Photo:
                await RecognizeImage(media.FilePath, media, ct);
                break;

            case MediaType.Document:
                var frames = await frameExtractor.ExtractFrames(media);

                try
                {
                    foreach (var frame in frames)
                    {
                        ct.ThrowIfCancellationRequested();
                        await RecognizeImage(frame, media, ct);

                        File.Delete(frame);
                    }
                }
                finally
                {
                    DeleteFrames(frames);
                }
                break;

            default:
                logger.Warning("Media {id} has type {type}", media.TelegramId, media.Type.ToString());
                break;
        }

        logger.Information("Media {path} recognized", media.FilePath);
    }

    public async Task Recognize(IAsyncEnumerable<Media> medias, CancellationToken ct)
    {
        logger.Information("Starting to recognize media");

        await foreach (var media in medias)
        {
            ct.ThrowIfCancellationRequested();
            await RecognizeMedia(media, ct);
        }

        logger.Information("Media recognized");
    }

    private async Task RecognizeImage(string filepath, Media media, CancellationToken ct)
    {
        var token = await RecognizeText(filepath, ct);
        media.Recognitions.Add(new TgChannelLib.Model.Recognition() { Text = token.Text, Confidence = token.Confidence });
        IncreaseRecognizedCount();
    }

    public static bool IsValidLanguage(string language) =>
        !string.IsNullOrEmpty(language) && LANGUAGE_PATTERN.IsMatch(language);

    private bool TryGetLanguageArg(out string languageArg)
    {
        languageArg = null;

        if (config.Languages is null || config.Languages.Count == 0)
        {
            logger.Error("No tesseract languages configured, can't run Tesseract");
            return false;
        }

        var invalidLanguages = config.Languages.Where(l => !IsValidLanguage(l)).ToArray();
        if (invalidLanguages.Length > 0)
        {
            logger.Error("Invalid tesseract language code(s) in config: {languages}", string.Join(", ", invalidLanguages));
            return false;
        }

        languageArg = string.Join('+', config.Languages);
        return true;
    }

    private void DeleteFrames(IEnumerable<string> frames)
    {
        foreach (var frame in frames)
        {
            try
            {
                if (File.Exists(frame))
                    File.Delete(frame);
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "Failed to delete frame {path}", frame);
            }
        }
    }

    private void IncreaseRecognizedCount()
    {
        ++_totalRecognizedCount;

        if (_totalRecognizedCount % RECOGNIZED_LOG_STEP == 0)
            logger.Information("Recognized {count} files, still going...", _totalRecognizedCount);
    }

    private async Task<OcrToken> RecognizeText(string filepath, CancellationToken ct)
    {
        var tokens = await RunTesseract(filepath, ct);
        if (tokens.Count == 0)
            return new OcrToken(string.Empty, 100);

        var text = string.Join(' ', tokens.Select(t => t.Text));
        var meanConfidence = tokens.Average(t => t.Confidence);

        return new OcrToken(text, meanConfidence);
    }

    private async Task<IReadOnlyCollection<OcrToken>> RunTesseract(string filepath, CancellationToken ct)
    {
        if (!File.Exists(filepath))
        {
            logger.Error("Can't run Tesseract, file '{path}' does not exist", filepath);
            return [];
        }

        var tsvBaseName = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName().Replace(".", string.Empty));
        var tsvFile = Path.ChangeExtension(tsvBaseName, TSV_EXTENSION);

        if (!TryGetLanguageArg(out var languageArg))
            return [];

        var psi = new ProcessStartInfo
        {
            FileName = TesseractFile,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add(filepath);
        psi.ArgumentList.Add(tsvBaseName);
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add(languageArg);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add("300");
        psi.ArgumentList.Add(TSV_TYPE);

        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                logger.Error("Failed to start tesseract process");
                return [];
            }

            // Read both pipes before waiting, otherwise a chatty process can fill a pipe and deadlock
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);

            await outputTask;
            var error = await errorTask;

            if (process.ExitCode != 0)
            {
                logger.Error("Tesseract failed with exit code {code}: {error}", process.ExitCode, error);
                return [];
            }

            if (!File.Exists(tsvFile))
            {
                logger.Error("Tesseract output file not found: {file}", tsvFile);
                return [];
            }

            using var stream = File.OpenText(tsvFile);
            return await ParseTsv(stream, ct);
        }
        finally
        {
            try
            {
                if (File.Exists(tsvFile))
                    File.Delete(tsvFile);
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "Failed to delete tesseract output file {path}", tsvFile);
            }
        }
    }

    private async Task<IReadOnlyCollection<OcrToken>> ParseTsv(StreamReader stream, CancellationToken ct)
    {
        Dictionary<string, OcrToken> tokens = [];

        int lineNumber = -1;
        string line;

        while ((line = await stream.ReadLineAsync(ct)) != null)
        {
            ++lineNumber;

            if (lineNumber == 0)
                continue;

            var parts = line.Split('\t');
            if (parts.Length < 12)
                continue;

            var level = parts[0];
            if (level != "5")
                continue;

            if (!int.TryParse(parts[6], out var x) ||
                !int.TryParse(parts[7], out var y) ||
                !int.TryParse(parts[8], out var width) ||
                !int.TryParse(parts[9], out var height) ||
                !float.TryParse(parts[10], CultureInfo.InvariantCulture, out var confidence))
            {
                continue;
            }

            if (confidence < CONFIDENCE_THRESHOLD)
                continue;

            var text = parts[11];
            if (string.IsNullOrWhiteSpace(text))
                continue;

            text = text.Trim().ToLowerInvariant();
            tokens[text] = new OcrToken(text, confidence / 100f);
        }

        return tokens.Values;
    }
}
