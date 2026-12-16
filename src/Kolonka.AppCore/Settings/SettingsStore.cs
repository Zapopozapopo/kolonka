using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kolonka.AppCore.Settings;

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

/// <summary>Writes enums by name; an unknown or malformed value (newer/hand-edited file) reads as the default instead of failing the whole file.</summary>
internal sealed class TolerantEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && Enum.TryParse<T>(reader.GetString(), true, out var v) && Enum.IsDefined(v)) return v;
        reader.Skip();
        return default;
    }
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>
/// JSON file store with crash-safe persistence. Save writes a temp file, flushes it to disk and swaps it in with <c>File.Replace</c>, which keeps the
/// previous good file as <c>.bak</c>. Load never throws: an oversized or corrupt file is moved aside to <c>.bad</c> (one copy, overwritten), the
/// <c>.bak</c> is tried next, then defaults; <see cref="LastLoadError"/>/<see cref="RecoveredFromBackup"/> tell the UI so it can notify the user.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    /// <summary>Settings are a few hundred bytes; anything above this is not ours (or runaway growth) and is not parsed.</summary>
    public const long MaxFileBytes = 1_000_000;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new TolerantEnumConverter<SilenceMode>() },
    };

    public string Path { get; }
    public string BackupPath => Path + ".bak";
    public Exception? LastLoadError { get; private set; }
    /// <summary>True when the last <see cref="Load"/> had to use the backup because the main file was unusable.</summary>
    public bool RecoveredFromBackup { get; private set; }

    public JsonSettingsStore(string path) => Path = path;

    public static string DefaultDirectory() =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kolonka");

    private static AppSettings Parse(string file)
    {
        var fi = new FileInfo(file);
        if (fi.Length > MaxFileBytes) throw new InvalidDataException($"settings file is {fi.Length} bytes (limit {MaxFileBytes})");
        return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Options) ?? new AppSettings()).Sanitize();
    }

    public AppSettings Load()
    {
        LastLoadError = null; RecoveredFromBackup = false;
        if (!File.Exists(Path)) return File.Exists(BackupPath) ? TryBackup(null) : new AppSettings();
        try { return Parse(Path); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        {
            try { File.Move(Path, Path + ".bad", overwrite: true); } catch { /* best effort */ }
            return TryBackup(ex);
        }
    }

    private AppSettings TryBackup(Exception? original)
    {
        LastLoadError = original ?? new FileNotFoundException("settings file missing", Path);
        try
        {
            if (File.Exists(BackupPath)) { var s = Parse(BackupPath); RecoveredFromBackup = true; return s; }
        }
        catch { /* fall through to defaults */ }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        var json = JsonSerializer.Serialize(settings, Options);
        if (json.Length > MaxFileBytes) throw new InvalidDataException("settings too large to save");
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = new System.Text.UTF8Encoding(false).GetBytes(json);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true); // reach the disk before the swap, so a power cut cannot leave an empty "new" file
        }
        if (File.Exists(Path)) File.Replace(tmp, Path, BackupPath, ignoreMetadataErrors: true); // atomic; old file becomes .bak
        else File.Move(tmp, Path);
    }
}

/// <summary>Holds the live settings and writes them back debounced (sliders change often).</summary>
public sealed class SettingsService : IDisposable
{
    private readonly ISettingsStore _store;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private readonly TimeSpan _delay;
    private bool _dirty;

    public AppSettings Current { get; private set; }
    /// <summary>Raised (on the saving thread) when a save fails.</summary>
    public event Action<Exception>? SaveFailed;

    public SettingsService(ISettingsStore store, TimeSpan? saveDelay = null)
    {
        _store = store;
        _delay = saveDelay ?? TimeSpan.FromMilliseconds(400);
        Current = store.Load();
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void RequestSave()
    {
        lock (_gate) { _dirty = true; _timer.Change(_delay, Timeout.InfiniteTimeSpan); }
    }

    /// <summary>Writes now if there are pending changes.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            try { _store.Save(Current); }
            catch (Exception ex)
            {
                _dirty = true; // keep the change pending so the next request or the final flush retries
                try { SaveFailed?.Invoke(ex); } catch { } // runs on a timer thread: must not escape
            }
        }
    }

    public DeviceSettings Device(string key, string name)
    {
        lock (_gate)
        {
            if (!Current.Devices.TryGetValue(key, out var d)) Current.Devices[key] = d = new DeviceSettings();
            if (!string.IsNullOrEmpty(name)) d.Name = name;
            return d;
        }
    }

    public void Dispose() { _timer.Dispose(); Flush(); }
}
