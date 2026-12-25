using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Plugin;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters;

public sealed class ShowSettings
{
    public SplitSeasonPolicy? SplitPolicy { get; set; }

    public ShowPosterMode? ShowMode { get; set; }

    public Guid? PinnedShowPosterImageId { get; set; }

    public ShowPosterText? ShowText { get; set; }

    public SpecialsPosterMode? SpecialsMode { get; set; }

    public Guid? PinnedSpecialsPosterImageId { get; set; }
}

public sealed class JellyfinUpload
{
    public required string ItemId { get; set; }

    public required Guid ImageId { get; set; }

    /// <summary>Jellyfin's image tag straight after the upload; a different tag later means the poster was replaced.</summary>
    public required string Tag { get; set; }
}

/// <summary>
/// A show's own poster and its specials season's poster, recorded when the show was applied, for clients that read
/// them from Shoko. Either can be missing.
/// </summary>
public sealed class AppliedShowPoster
{
    public int? GroupId { get; set; }

    public required int MainSeriesId { get; set; }

    public Guid? ImageId { get; set; }

    public Guid? SpecialsImageId { get; set; }
}

public sealed class PluginState
{
    /// <summary>
    /// A new ID for every save, so no two saved files are the same even when they hold the same choices. Files from
    /// older versions have none, and those versions ignore it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SaveId { get; set; }

    /// <summary>The poster this plugin last made preferred, per series. Anything else preferred was set by someone else.</summary>
    public Dictionary<int, Guid> Assigned { get; set; } = [];

    /// <summary>Choices made on the review page, per series.</summary>
    public Dictionary<int, Guid> Pins { get; set; } = [];

    /// <summary>Overrides per show key.</summary>
    public Dictionary<string, ShowSettings> Shows { get; set; } = [];

    /// <summary>Posters uploaded straight to Jellyfin, per show key.</summary>
    public Dictionary<string, JellyfinUpload> Uploads { get; set; } = [];

    /// <summary>Each applied show's own poster, per show key, whether or not Jellyfin is set up.</summary>
    public Dictionary<string, AppliedShowPoster> ShowPosters { get; set; } = [];

    /// <summary>The logo this plugin last made preferred, per series. Any other preferred logo was picked by someone else.</summary>
    public Dictionary<int, Guid> AssignedLogos { get; set; } = [];

    /// <summary>Adds every entry to another state, replacing the ones it has.</summary>
    internal void CopyTo(PluginState other)
    {
        Copy(Assigned, other.Assigned);
        Copy(Pins, other.Pins);
        Copy(Shows, other.Shows);
        Copy(Uploads, other.Uploads);
        Copy(ShowPosters, other.ShowPosters);
        Copy(AssignedLogos, other.AssignedLogos);

        static void Copy<TKey, TValue>(Dictionary<TKey, TValue> from, Dictionary<TKey, TValue> to)
            where TKey : notnull
        {
            foreach (var (key, value) in from)
                to[key] = value;
        }
    }
}

internal static class ShowPosterRecords
{
    /// <summary>
    /// Records the applied shows' own posters and specials posters. A show with neither is forgotten. A poster that
    /// could not be downloaded keeps its earlier record, since that image is still on disk.
    /// </summary>
    public static bool Update(Dictionary<string, AppliedShowPoster> records, IEnumerable<ShowPlan> shows, IReadOnlySet<Guid> available)
    {
        var changed = false;
        foreach (var show in shows)
        {
            records.TryGetValue(show.Key, out var current);
            var showPoster = Keep(show.JellyfinPosterImageId, current?.ImageId, available);
            var specialsPoster = Keep(show.SpecialsPosterImageId, current?.SpecialsImageId, available);
            if (showPoster is null && specialsPoster is null)
            {
                changed |= records.Remove(show.Key);
                continue;
            }

            if (current is not null && current.ImageId == showPoster && current.SpecialsImageId == specialsPoster
                && current.GroupId == show.GroupId && current.MainSeriesId == show.MainSeriesId)
                continue;

            records[show.Key] = new AppliedShowPoster
            {
                GroupId = show.GroupId,
                MainSeriesId = show.MainSeriesId,
                ImageId = showPoster,
                SpecialsImageId = specialsPoster,
            };
            changed = true;
        }

        return changed;
    }

    /// <summary>The planned poster once it is on disk, the recorded one until then, and none when none is planned.</summary>
    private static Guid? Keep(Guid? planned, Guid? recorded, IReadOnlySet<Guid> available)
        => planned is not { } id ? null : available.Contains(id) ? id : recorded;
}

/// <summary>Keeps the state file in the plugin's data folder, which the server includes in its own backups.</summary>
/// <remarks>
/// The state file holds the whole library, so writing it after every poster of a pass takes longer than it should.
/// <see cref="Record"/> adds a line to a small file beside it instead. The first line of that file is the hash of the
/// state file it adds to, so it is ignored once the state file has been saved again, restored from a backup or deleted.
/// </remarks>
public sealed class StateStore
{
    /// <summary>
    /// The state file is saved after this many recorded entries. It bounds the size of the small file, and what is lost
    /// when an older version of the plugin, which does not read that file, starts after a crash.
    /// </summary>
    internal const int MaxRecent = 128;

    /// <summary>
    /// The least time between forcing recorded entries onto the disk, in milliseconds. A crash of the server loses none
    /// of them either way. A power cut can lose those since the last time, and only the next entry or
    /// <see cref="Flush"/> forces them out, so that is longer than this when the next entry takes longer.
    /// </summary>
    private const int SyncInterval = 1000;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private static readonly JsonSerializerOptions LineOptions = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly string _recentPath;
    private readonly ILogger _logger;
    private PluginState? _state;

    /// <summary>The state file the recorded entries add to, or null when the next change has to save all of it.</summary>
    private SavedFile? _saved;

    /// <summary>Whether the state has changes the state file does not, recorded beside it or not saved at all.</summary>
    private bool _unsaved;

    /// <summary>How many recorded entries the small file holds, and its length.</summary>
    private int _recentCount;
    private long _recentLength;
    private long _syncedAt;

    public StateStore(PluginPaths<Plugin> paths, ILogger<StateStore> logger)
        : this(Path.Combine(paths.DatabasePath, "state.json"), logger)
    {
    }

    internal StateStore(string path, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _path = path;
        _recentPath = Path.ChangeExtension(path, ".recent.jsonl");
    }

    /// <summary>Reads or changes the state under a lock, saving afterwards when <paramref name="change"/> says something changed.</summary>
    public T Update<T>(Func<PluginState, (T Result, bool Changed)> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_lock)
        {
            var state = _state ??= Load();
            var (result, changed) = change(state);
            if (changed)
            {
                _unsaved = true;
                Save(state);
            }

            return result;
        }
    }

    public T Read<T>(Func<PluginState, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (_lock)
            return read(_state ??= Load());
    }

    /// <summary>
    /// Adds or replaces entries and has them in a file when it returns, without writing the whole state each time.
    /// Call <see cref="Flush"/> after the last one.
    /// </summary>
    /// <param name="set">
    /// Sets the entries. It runs on the state and again on an empty one, so it must not read or remove any.
    /// </param>
    public void Record(Action<PluginState> set)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (_lock)
        {
            var state = _state ??= Load();
            set(state);
            _unsaved = true;
            if (_saved is null || _recentCount + 1 >= MaxRecent || !_saved.IsUnchanged(_path) || !TryAppend(_saved, set))
                Save(state);
        }
    }

    /// <summary>
    /// Moves the recorded entries into the state file, with any change an earlier save failed on. When that fails, the
    /// recorded entries stay where they are and the next save tries again.
    /// </summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_unsaved || _state is null)
                return;

            try
            {
                Save(_state);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private PluginState Load()
    {
        if (!File.Exists(_path))
            return new PluginState();

        var text = ReadFile(_path, File.ReadAllText);
        var state = ReadFile(_path, _ => JsonSerializer.Deserialize<PluginState>(text, Options)) ?? new PluginState();
        var saved = SavedFile.Of(_path, text);
        var recent = ReadRecent(saved);
        foreach (var added in recent)
            added.CopyTo(state);

        _state = state;
        _saved = saved;
        _recentCount = recent.Count;
        _unsaved = recent.Count > 0;

        // The server stopped in the middle of a pass. Saving also gets rid of a last line that was cut off.
        Flush();
        return state;
    }

    /// <summary>
    /// Reads a file that must not be passed over when it cannot be read, since going on without it would forget which
    /// posters are this plugin's. Logs which file it is, as the error reaches the user far from here.
    /// </summary>
    private T ReadFile<T>(string path, Func<string, T> read)
    {
        try
        {
            return read(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Season Posters could not read {Path}, and does nothing until it can.", path);
            throw;
        }
    }

    /// <summary>The entries recorded on top of a state file, up to the first line that was not written completely.</summary>
    private List<PluginState> ReadRecent(SavedFile saved)
    {
        var recent = new List<PluginState>();
        if (!File.Exists(_recentPath))
            return recent;

        var lines = ReadFile(_recentPath, File.ReadAllLines);
        if (lines.Length == 0 || lines[0] != saved.Hash)
            return recent;

        try
        {
            foreach (var line in lines.Skip(1))
                recent.Add(JsonSerializer.Deserialize<PluginState>(line, LineOptions)!);
        }
        catch (JsonException)
        {
        }

        return recent;
    }

    /// <returns>Whether the entries were added, which they are not when the file cannot be written or something else changed it.</returns>
    private bool TryAppend(SavedFile saved, Action<PluginState> set)
    {
        var added = new PluginState();
        set(added);
        var line = JsonSerializer.Serialize(added, LineOptions) + "\n";
        var first = _recentCount == 0;
        var bytes = Encoding.UTF8.GetBytes(first ? saved.Hash + "\n" + line : line);

        // A line that fails halfway must not get another one behind it, so the next change then saves everything.
        _saved = null;
        try
        {
            using var file = new FileStream(_recentPath, first ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: 0);
            if (!first && file.Length != _recentLength)
                return false;

            file.Seek(0, SeekOrigin.End);
            file.Write(bytes);
            _recentLength = file.Length;
            if (Environment.TickCount64 - _syncedAt >= SyncInterval)
            {
                file.Flush(flushToDisk: true);
                _syncedAt = Environment.TickCount64;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        _recentCount++;
        _saved = saved;
        return true;
    }

    private void Save(PluginState state)
    {
        // Until this succeeds, only another full save writes everything that changed.
        _saved = null;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        state.SaveId = Guid.NewGuid();
        var text = JsonSerializer.Serialize(state, Options);
        using (var file = File.Create(temporary))
        {
            // Without this, a power cut soon after the move can leave an empty state file. The move itself is not forced
            // out, so a power cut can still bring back the previous file.
            file.Write(Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, _path, overwrite: true);
        _saved = SavedFile.Of(_path, text);
        _unsaved = false;
        _recentCount = 0;
        try
        {
            File.Delete(_recentPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It names the previous state file, so it is ignored from now on.
        }
    }

    /// <summary>What the state file held when it was last read or written, and how to notice cheaply that it changed.</summary>
    private sealed record SavedFile(string Hash, DateTime WrittenAt, long Length)
    {
        public static SavedFile Of(string path, string text)
        {
            var file = new FileInfo(path);
            return new SavedFile(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), file.LastWriteTimeUtc, file.Length);
        }

        public bool IsUnchanged(string path)
        {
            var file = new FileInfo(path);
            return file.Exists && file.LastWriteTimeUtc == WrittenAt && file.Length == Length;
        }
    }
}
