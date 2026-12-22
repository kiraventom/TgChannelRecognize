using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Serilog;
using TgChannelLib.Model;

namespace TgChannelRecognize.Parsing;

public abstract class MetadataParser(ILogger logger, ChannelContext context) : IMetadataParser
{
    protected const string METADATA_PATTERN = "metadata*.json";

    // SQLite has a limit on the number of parameters in a single statement (32766 by default),
    // so cache lookups are batched in chunks instead of sending every path of the day at once.
    private const int CACHE_QUERY_CHUNK_SIZE = 500;

    protected ILogger Logger { get; } = logger;
    protected ChannelContext Context { get; } = context;

    protected abstract bool IgnoreMismatch { get; }

    protected int _daysParsed = 0;
    protected int _totalCacheWrites = 0;

    public virtual Task Init()
    {
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<Media> GetUnrecognizedMedia([EnumeratorCancellation] CancellationToken ct)
    {
        Logger.Information("Starting to parse metadata...");

        IReadOnlyCollection<CommentChain> comments = await ParseComments(ct);
        await foreach (var media in ParseChannel(comments, ct))
            yield return media;

        await Context.SaveChangesAsync();

        Logger.Information("Successfully parsed metadata, days parsed: {days}, total cache writes: {writes}", _daysParsed, _totalCacheWrites);
    }

    protected abstract IAsyncEnumerable<Media> ParseChannel(IReadOnlyCollection<CommentChain> comments, CancellationToken ct);
    protected abstract Task<IReadOnlyCollection<CommentChain>> ParseComments(CancellationToken ct);

    protected async IAsyncEnumerable<Media> ParseDay<T>(IItemParser itemParser, string dayDir, [EnumeratorCancellation] CancellationToken ct, IProgress<int> cacheWritesProgress = null) where T : Item, new()
    {
        ct.ThrowIfCancellationRequested();

        Logger.Debug("Starting to parse day {name}", Path.GetFileName(dayDir));

        var itemDirs = Directory.EnumerateDirectories(dayDir)
            .ToHashSet();

        // Collect every metadata file of the day first: the cache is then read in a few batched
        // queries instead of one query per item directory.
        var dayMetadatas = itemDirs
            .Select(itemDir => (ItemDir: itemDir, Metadatas: Directory.EnumerateFiles(itemDir, METADATA_PATTERN).ToHashSet()))
            .ToList();

        var cached = new Dictionary<string, MetadataCache>();

        foreach (var chunk in dayMetadatas.SelectMany(m => m.Metadatas).Chunk(CACHE_QUERY_CHUNK_SIZE))
        {
            var chunkPaths = chunk.ToHashSet();
            var cachedChunk = await Context.Cache
                .AsNoTracking()
                .Where(c => chunkPaths.Contains(c.Path))
                .ToDictionaryAsync(c => c.Path);

            foreach (var entry in cachedChunk)
                cached[entry.Key] = entry.Value;
        }

        var items = await Context.Set<T>()
            .Where(i => itemDirs.Contains(i.DirPath))
            .ToDictionaryAsync(i => i.DirPath);

        foreach (var (itemDir, metadatas) in dayMetadatas)
        {
            Logger.Debug("Starting to parse item {name}", Path.GetFileName(itemDir));

            var isNewItem = !items.ContainsKey(itemDir);

            var item = isNewItem
                ? new T() { DirPath = itemDir }
                : items[itemDir];

            // A new item is stored only if at least one of its metadatas was parsed: otherwise
            // the directory only contained broken metadatas and there is nothing to save.
            var hasParsedMetadata = !isNewItem;

            if (metadatas.Count == 0)
            {
                Logger.Error("Directory {itemDir} does not contain any metadatas", itemDir);
                continue;
            }

            var otherFiles = new Dictionary<long, string>();

            foreach (var file in Directory.EnumerateFiles(itemDir).Except(metadatas))
            {
                if (!long.TryParse(Path.GetFileNameWithoutExtension(file), out var fileId))
                {
                    Logger.Warning("Directory {itemDir} contains a file with non-numeric name {file}, skipping", itemDir, file);
                    continue;
                }

                if (!otherFiles.TryAdd(fileId, file))
                    Logger.Warning("Directory {itemDir} contains several files with id {id}, using {kept} and skipping {skipped}", itemDir, fileId, otherFiles[fileId], file);
            }

            foreach (var metadata in metadatas)
            {
                bool mismatch = false;
                var newCache = BuildCache(metadata, out var fi);

                if (newCache is null)
                {
                    Logger.Error("Failed to build cache for metadata {path}, skipping", metadata);
                    continue;
                }

                if (cached.TryGetValue(metadata, out var cache))
                {
                    if (cache.Equals(newCache) || IgnoreMismatch)
                        continue;

                    mismatch = true;
                }

                // yield return is not allowed inside try/catch, so the media of a single metadata
                // are collected first: a malformed metadata is logged and skipped instead of
                // aborting the whole run, and its cache record is not written.
                var parsed = await TryParseMetadata(fi, item, otherFiles, itemParser);

                if (parsed.Skipped)
                    continue;

                hasParsedMetadata = true;

                foreach (var media in parsed.Media)
                    yield return media;

                if (mismatch)
                {
                    await Context.Cache
                        .Where(c => c.Path == metadata)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(c => c.LastWriteDT, newCache.LastWriteDT)
                            .SetProperty(c => c.Size, newCache.Size));

                    Logger.Warning("Cache mismatch at {file}. Updated cache", metadata);
                }
                else
                {
                    Context.Cache.Add(newCache);
                }

                cacheWritesProgress?.Report(1);
            }

            if (isNewItem && hasParsedMetadata)
                Context.Set<T>().Add(item);

            Logger.Debug("Successfully parsed item {name}", Path.GetFileName(itemDir));
        }

        await Context.SaveChangesAsync();
        Context.ChangeTracker.Clear();

        Logger.Debug("Successfully parsed day {name}", Path.GetFileName(dayDir));
        IncreaseDaysCount();
    }

    private readonly record struct ParseMetadataResult(bool Skipped, List<Media> Media);

    // Runs ParseMetadata, turning any exception (broken JSON, unexpected shape, parser bug) into an error log
    // and rolling the item back to its state before this metadata, so nothing from a failed metadata
    // leaks into the database or the cache.
    private async Task<ParseMetadataResult> TryParseMetadata(FileInfo metadata, Item item, IReadOnlyDictionary<long, string> otherFiles, IItemParser itemParser)
    {
        var telegramId = item.TelegramId;
        var dt = item.DT;
        var text = item.Text;
        var mediaCount = item.Media.Count;

        try
        {
            return await ParseMetadata(metadata, item, otherFiles, itemParser);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to parse metadata {file}, skipping", metadata);

            item.TelegramId = telegramId;
            item.DT = dt;
            item.Text = text;
            while (item.Media.Count > mediaCount)
                item.Media.RemoveAt(item.Media.Count - 1);

            return new ParseMetadataResult(true, []);
        }
    }

    private async Task<ParseMetadataResult> ParseMetadata(FileInfo metadata, Item item, IReadOnlyDictionary<long, string> otherFiles, IItemParser itemParser)
    {
        List<Media> parsedMedia = [];
        JsonDocument jDoc;

        using (var metadataFile = metadata.OpenRead())
        {
            jDoc = await JsonDocument.ParseAsync(metadataFile);
        }

        using (jDoc)
        {
            var rootEl = jDoc.RootElement;

            if (rootEl.ValueKind != JsonValueKind.Object)
            {
                Logger.Warning("Metadata {file} does not contain a JSON object, skipping", metadata);
                return new ParseMetadataResult(true, parsedMedia);
            }

            if (!rootEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32(out var id))
            {
                Logger.Warning("Metadata {file} does not have a valid \"id\" property, skipping", metadata);
                return new ParseMetadataResult(true, parsedMedia);
            }

            if (!rootEl.TryGetProperty("date", out var dateEl) || dateEl.ValueKind != JsonValueKind.String || !dateEl.TryGetDateTimeOffset(out var dt))
            {
                Logger.Warning("Metadata {file} does not have a valid \"date\" property, skipping", metadata);
                return new ParseMetadataResult(true, parsedMedia);
            }

            var text = rootEl.TryGetProperty("message", out var messageEl) && messageEl.ValueKind == JsonValueKind.String
                ? messageEl.GetString()
                : null;

            // grouped_id is optional: 0 means "not a part of an album"
            var groupId = rootEl.TryGetProperty("grouped_id", out var groupedIdEl)
                && groupedIdEl.ValueKind == JsonValueKind.Number
                && groupedIdEl.TryGetInt64(out var groupedId)
                    ? groupedId
                    : 0;

            var dtUtc = dt.UtcDateTime;

            // All props are either the only or the first
            if (item.TelegramId == default || item.TelegramId > id)
                item.TelegramId = id;

            if (item.DT == default || item.DT > dtUtc)
                item.DT = dtUtc;

            if (!string.IsNullOrEmpty(text))
                item.Text = text;

            var media = GetMedia(metadata, rootEl, otherFiles);

            if (media is { } m)
            {
                var mediaModel = new Media()
                {
                    TelegramId = id,
                    DT = dtUtc,
                    FilePath = m.File,
                    Type = m.Type,
                };

                item.Media.Add(mediaModel);
                parsedMedia.Add(mediaModel);
            }

            itemParser.ParseItem(item, rootEl);
        }

        return new ParseMetadataResult(false, parsedMedia);
    }

    private static bool TryGetMediaFileId(JsonElement mediaEl, out long fileId)
    {
        fileId = 0;

        if (mediaEl.ValueKind != JsonValueKind.Object)
            return false;

        if (!mediaEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            return false;

        return idEl.TryGetInt64(out fileId);
    }

    private (MediaType Type, string File)? GetMedia(FileInfo metadata, JsonElement rootEl, IReadOnlyDictionary<long, string> files)
    {
        if (!rootEl.TryGetProperty("media", out var media) || media.ValueKind == JsonValueKind.Null)
            return null;

        if (media.ValueKind != JsonValueKind.Object)
        {
            Logger.Warning("Metadata {metadata}: property \"media\" is not an object", metadata.FullName);
            return null;
        }

        if (media.TryGetProperty("photo", out var photo))
        {
            if (!TryGetMediaFileId(photo, out var fileId))
            {
                Logger.Warning("Metadata {metadata}: property \"media.photo\" does not have a valid \"id\"", metadata.FullName);
                return null;
            }

            if (files.TryGetValue(fileId, out var file))
                return (MediaType.Photo, file);

            Logger.Error("Metadata {metadata} references media {id}, but there's no file with that name", metadata, fileId);
            return null;
        }
        else if (media.TryGetProperty("document", out var document))
        {
            if (!TryGetMediaFileId(document, out var fileId))
            {
                Logger.Warning("Metadata {metadata}: property \"media.document\" does not have a valid \"id\"", metadata.FullName);
                return null;
            }

            if (files.TryGetValue(fileId, out var file))
                return (MediaType.Document, file);

            Logger.Error("Metadata {metadata} references media {id}, but there's no file with that name", metadata, fileId);
            return null;
        }
        else if (media.TryGetProperty("webpage", out _))
        {
            // Ignore for now
        }
        else if (media.TryGetProperty("poll", out _))
        {
            // Ignore for now
        }
        else if (media.TryGetProperty("extended_media", out _))
        {
            // Ignore for now
        }
        else
        {
            Logger.Warning("Metadata {metadata}: property \"media\" is not null, but does not contain neither \"photo\" nor \"document\"", metadata.FullName);
            return null;
        }

        return null;
    }

    protected abstract MetadataCache BuildCache(string file, out FileInfo fileInfo);

    protected virtual void IncreaseDaysCount()
    {
        ++_daysParsed;
    }
}

