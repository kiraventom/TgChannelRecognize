using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace TgChannelRecognize.Tests;

/// <summary>Собирает события Serilog в список, чтобы тесты могли проверять Warning/Error.</summary>
internal sealed class ListSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        lock (events)
            events.Add(logEvent);
    }
}

internal static class TestLogger
{
    public static ILogger Create(List<LogEvent> events) =>
        new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(new ListSink(events))
            .CreateLogger();

    public static List<LogEvent> WithLevel(this List<LogEvent> events, LogEventLevel level)
    {
        lock (events)
            return events.Where(e => e.Level == level).ToList();
    }
}

/// <summary>
/// Считает SQL-команды, ушедшие в таблицу Cache через соединение EF: по числу SELECT'ов
/// проверяется батчевое чтение кэша в MetadataParser.ParseDay.
/// </summary>
internal sealed class CacheQueryCounter : DbCommandInterceptor
{
    private readonly List<string> _cacheTexts = new();
    private int _cacheSelects;

    public int CacheSelects => Volatile.Read(ref _cacheSelects);

    public IReadOnlyList<string> CacheQueryTexts
    {
        get { lock (_cacheTexts) return _cacheTexts.ToList(); }
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _cacheSelects, 0);
        lock (_cacheTexts) _cacheTexts.Clear();
    }

    private void Count(DbCommand command)
    {
        var text = command.CommandText;
        if (text.Contains("\"Cache\"", StringComparison.Ordinal) &&
            text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _cacheSelects);
            lock (_cacheTexts) _cacheTexts.Add(text);
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Count(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Count(command);
        return ValueTask.FromResult(result);
    }
}

internal static class TempFiles
{
    public static string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // временный файл в %TEMP% — не роняем тест из-за того, что ОС ещё держит файл
        }
    }

    public static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // временный каталог в %TEMP% — не роняем тест из-за того, что ОС ещё держит файл
        }
    }

    /// <summary>Сбрасывает пул соединений SQLite и удаляет файлы базы (включая -wal/-shm/-journal).</summary>
    public static void DeleteDatabase(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
            TryDelete(dbPath + suffix);
    }
}
