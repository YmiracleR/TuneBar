using System.Text.Json;
using TuneBar.Core.Models;
using TuneBar.Core.Utilities;

namespace TuneBar.Core.Services;

public interface ILyricCacheStore<TPayload>
    where TPayload : class
{
    bool TryGet(string key, out TPayload? payload, out LyricAcquisitionKind acquisition);
    void Store(string key, TPayload payload);
    void Remove(string key);
    void Clear();
}

public sealed class JsonLyricCacheStore<TPayload>(string filePath) : ILyricCacheStore<TPayload>
    where TPayload : class
{
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _entries;

    private readonly record struct Entry(TPayload Payload, bool SeenInMemory);

    public bool TryGet(string key, out TPayload? payload, out LyricAcquisitionKind acquisition)
    {
        lock (_gate)
        {
            var entries = _entries ??= ReadEntries();
            if (!entries.TryGetValue(key, out var entry))
            {
                payload = null;
                acquisition = LyricAcquisitionKind.Unknown;
                return false;
            }

            payload = entry.Payload;
            acquisition = entry.SeenInMemory ? LyricAcquisitionKind.MemoryCache : LyricAcquisitionKind.DiskCache;
            entries[key] = entry with { SeenInMemory = true };
            return true;
        }
    }

    public void Store(string key, TPayload payload)
    {
        lock (_gate)
        {
            var entries = _entries ??= ReadEntries();
            entries[key] = new Entry(payload, SeenInMemory: true);
            Persist(entries);
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            var entries = _entries ??= ReadEntries();
            if (entries.Remove(key)) Persist(entries);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries = new(StringComparer.OrdinalIgnoreCase);
            TryDelete(filePath);
        }
    }

    private Dictionary<string, Entry> ReadEntries()
    {
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var saved = JsonSerializer.Deserialize<Dictionary<string, TPayload>>(input);
            if (saved is not null)
            {
                foreach (var (key, payload) in saved)
                {
                    if (payload is not null) entries[key] = new Entry(payload, SeenInMemory: false);
                }
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing cache is the initial state.
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            Log.Warn($"Ignoring invalid lyric cache '{filePath}': {exception.Message}");
            TryDelete(filePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Cannot open lyric cache '{filePath}': {exception.Message}");
        }

        return entries;
    }

    private void Persist(Dictionary<string, Entry> entries)
    {
        var temporaryFile = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(filePath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);

            using (var output = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new Utf8JsonWriter(output);
                writer.WriteStartObject();
                foreach (var (key, entry) in entries)
                {
                    writer.WritePropertyName(key);
                    JsonSerializer.Serialize(writer, entry.Payload);
                }
                writer.WriteEndObject();
                writer.Flush();
                output.Flush(flushToDisk: true);
            }

            File.Move(temporaryFile, filePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          JsonException or InvalidOperationException or NotSupportedException)
        {
            Log.Warn($"Cannot persist lyric cache '{filePath}': {exception.Message}");
            TryDelete(temporaryFile);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Cannot remove lyric cache file '{path}': {exception.Message}");
        }
    }
}
