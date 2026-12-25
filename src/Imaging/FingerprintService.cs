using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Plugin;
using Shoko.SeasonPosters.Library;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Imaging;

/// <summary>
/// Makes and keeps poster fingerprints. A downloaded poster is read from disk. Any other poster is read from a small
/// thumbnail at its source, such as TMDB, so checking a candidate never downloads it into Shoko.
/// </summary>
/// <remarks>
/// Fingerprints are kept by uniqueness key in <c>fingerprints.json</c> beside the state file. The file can be deleted
/// at any time; the fingerprints are made again as they are needed.
/// </remarks>
public sealed class FingerprintService
{
    public const string HttpClientName = "season-posters-fingerprints";

    /// <summary>
    /// How many thumbnails are requested from TMDB at once. A first scan is nearly all waiting for them: TMDB takes
    /// about 0.2 s for one, however many are asked for. They share one HTTP/2 connection, since TMDB limits
    /// connections, and servers commonly allow 100 requests on each.
    /// </summary>
    internal const int TmdbParallelism = 96;

    /// <summary>
    /// How many other posters are worked on at once: full-size files on disk, and sources that may not take kindly to
    /// more, such as AniDB. Also the most connections to one server, for when HTTP/2 is not to be had.
    /// </summary>
    internal const int Parallelism = 8;

    /// <summary>How many posters are decoded at once, which is what works the server.</summary>
    private const int Decodes = 4;
    private const string TmdbImageHost = "image.tmdb.org";
    private const int DownloadAttempts = 4;
    private static readonly TimeSpan LongestRetryDelay = TimeSpan.FromSeconds(30);
    private const long MaxDownloadBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>For asking again after no answer, when a server that is back answers soon.</summary>
    private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long an image may go without any more of it arriving. A slow connection shared by many downloads can take
    /// longer than this for a whole one.
    /// </summary>
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one image may take in all, with its retries. Without it, a server that sends a byte now and then could
    /// hold up a scan for days.
    /// </summary>
    internal TimeSpan LongestDownload { get; init; } = TimeSpan.FromMinutes(10);

    private readonly IImageManager _images;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<FingerprintService> _logger;
    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _failed = [];
    private readonly Dictionary<Guid, RetryLater> _retries = [];
    private readonly ConcurrentDictionary<string, ImageSource> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly SemaphoreSlim _decoding = new(Decodes, Decodes);
    private Dictionary<Guid, PosterFingerprint>? _known;
    private volatile bool _decoderMissing;

    /// <summary>Counts changes to the fingerprints, to tell whether the file is behind.</summary>
    private long _version;
    private long _savedVersion;

    public FingerprintService(IImageManager images, IHttpClientFactory http, PluginPaths<Plugin> paths, ILogger<FingerprintService> logger)
        : this(images, http, Path.Combine(paths.DatabasePath, "fingerprints.json"), logger)
    {
    }

    internal FingerprintService(IImageManager images, IHttpClientFactory http, string path, ILogger<FingerprintService> logger, TimeProvider? clock = null)
    {
        _images = images;
        _http = http;
        _path = path;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private enum Failure
    {
        /// <summary>Asking again would not help: the poster is gone, or is not an image.</summary>
        Permanent,

        /// <summary>This poster may well work later.</summary>
        Temporary,

        /// <summary>The poster's source is being left alone, which says nothing about the poster.</summary>
        SourceDown,
    }

    /// <summary>The least time between saves during a long run, which is about what a crash costs unless the disk is slow.</summary>
    internal TimeSpan SaveInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>False once decoding has failed for want of Magick.NET, after which no more fingerprints are made.</summary>
    public bool CanDecode => !_decoderMissing;

    public PosterFingerprint? Find(Guid uniquenessKey)
    {
        lock (_lock)
            return Known().GetValueOrDefault(uniquenessKey);
    }

    /// <summary>
    /// Fingerprints the posters given as uniqueness key to image ID, skipping ones already known, ones that can't be
    /// fingerprinted, and ones that failed too recently to ask for again. Returns how many were added.
    /// </summary>
    /// <remarks>Fingerprints are saved along the way, and also when the work is cancelled.</remarks>
    /// <param name="wanted">The posters, as uniqueness key to image ID.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <param name="progress">Where to report how many of the posters to fingerprint are done, or null.</param>
    public async Task<int> AddAsync(IReadOnlyDictionary<Guid, Guid> wanted, CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        if (_decoderMissing)
            return 0;

        KeyValuePair<Guid, Guid>[] todo;
        lock (_lock)
        {
            var known = Known();
            var now = _clock.GetUtcNow();
            todo = wanted.Where(pair => !known.ContainsKey(pair.Key)
                && !_failed.Contains(pair.Key)
                && !(_retries.TryGetValue(pair.Key, out var retry) && now < retry.At)).ToArray();
        }

        if (todo.Length == 0)
            return 0;

        var added = 0;
        var done = 0;
        var range = new ProgressRange(progress);
        range.Report(0);
        var lanes = todo.ToLookup(pair => IsTmdbDownload(pair.Value));
        using var finished = new CancellationTokenSource();
        var saving = SaveRegularlyAsync(finished.Token);
        try
        {
            await Task.WhenAll(RunAsync(lanes[true], TmdbParallelism), RunAsync(lanes[false], Parallelism)).ConfigureAwait(false);
        }
        finally
        {
            await finished.CancelAsync().ConfigureAwait(false);
            await saving.ConfigureAwait(false);
            if (added > 0)
            {
                await SaveAsync().ConfigureAwait(false);
                _logger.LogDebug("Season Posters fingerprinted {Added} of {Wanted} posters.", added, todo.Length);
            }
        }

        return added;

        Task RunAsync(IEnumerable<KeyValuePair<Guid, Guid>> posters, int parallelism)
            => Parallel.ForEachAsync(posters, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken }, AddOneAsync);

        async ValueTask AddOneAsync(KeyValuePair<Guid, Guid> pair, CancellationToken token)
        {
            var (fingerprint, failure) = await ReadAsync(pair.Value, token).ConfigureAwait(false);
            int doneNow;
            lock (_lock)
            {
                doneNow = ++done;
                if (fingerprint is not null)
                {
                    Known()[pair.Key] = fingerprint;
                    _retries.Remove(pair.Key);
                    _version++;
                    added++;
                }
                else if (failure is Failure.Permanent)
                {
                    _failed.Add(pair.Key);
                }
                else
                {
                    var retry = _retries.GetValueOrDefault(pair.Key);
                    var now = _clock.GetUtcNow();
                    _retries[pair.Key] = failure is Failure.SourceDown ? retry.AfterSkip(now) : retry.AfterFailure(now);
                }
            }

            range.Report(doneNow, todo.Length);
        }
    }

    private bool IsTmdbDownload(Guid imageId)
        => _images.GetImageByID(imageId) is { IsAvailable: false } image
            && Uri.TryCreate(ThumbnailUrl(image), UriKind.Absolute, out var url)
            && url.Host.Equals(TmdbImageHost, StringComparison.OrdinalIgnoreCase);

    private string? ThumbnailUrl(IImage image) => RemoteImages.Url(_images, image, "w185");

    /// <summary>Returns the poster's fingerprint, or null and why there is none.</summary>
    private async Task<(PosterFingerprint? Fingerprint, Failure Failure)> ReadAsync(Guid imageId, CancellationToken cancellationToken)
    {
        try
        {
            var image = _images.GetImageByID(imageId);
            if (image is null)
                return (null, Failure.Permanent);

            var data = image.IsAvailable ? await ReadLocalAsync(image, cancellationToken).ConfigureAwait(false) : null;
            var failure = Failure.Permanent;
            if (data is null && ThumbnailUrl(image) is { } url)
                (data, failure) = await DownloadAsync(url, cancellationToken).ConfigureAwait(false);

            if (data is null)
                return (null, failure);

            await _decoding.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return (Decode(data) is { } pixels ? new PosterFingerprint(pixels) : null, Failure.Permanent);
            }
            finally
            {
                _decoding.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // One unreadable poster should not stop a scan; it only goes unchecked.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogDebug(exception, "Season Posters could not fingerprint image {ImageId}.", imageId);

            // A file that can't be read now may be on a disk that is only away.
            return (null, exception is IOException or UnauthorizedAccessException ? Failure.Temporary : Failure.Permanent);
        }
    }

    private byte[]? Decode(byte[] data)
    {
        try
        {
            return FingerprintDecoder.Decode(data);
        }
        catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or TypeLoadException or TypeInitializationException
            or MissingMethodException or MissingFieldException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (!_decoderMissing)
            {
                _decoderMissing = true;
                _logger.LogWarning(exception, "Season Posters could not load Magick.NET from the server, so lookalike posters will not be detected.");
            }

            return null;
        }
    }

    private static async Task<byte[]?> ReadLocalAsync(IImage image, CancellationToken cancellationToken)
    {
        var stream = image.GetStream();
        if (stream is null)
            return null;

        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }

    /// <summary>
    /// Returns the image at an address, or null and why there is none. A lost connection or a busy source is given a
    /// few more tries, unless the source as a whole has stopped answering.
    /// </summary>
    private async Task<(byte[]? Data, Failure Failure)> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        var address = new Uri(url);
        var source = _sources.GetOrAdd(address.Host, _ => new ImageSource(_clock));
        var timeLimit = source.IsDoubtful ? RetryTimeout : DownloadTimeout;
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            if (!source.CanAsk)
                return (null, Failure.SourceDown);

            var delay = TimeSpan.FromSeconds(1 << attempt);
            var tryAgain = true;
            TimeSpan? leftAlone;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeLimit);
            try
            {
                using var response = await _http.CreateClient(HttpClientName).GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var data = await ReadBodyAsync(response.Content, timeout, started).ConfigureAwait(false);
                    source.Answered();
                    return (data, Failure.Permanent);
                }

                if (!IsTemporary(response.StatusCode))
                {
                    source.Answered();
                    return (null, Failure.Permanent);
                }

                // Waiting keeps this poster's place, so a source that asks for less soon gets less.
                delay = response.Headers.RetryAfter?.Delta ?? delay;
                tryAgain = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
                leftAlone = source.Failed(busy: true);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(exception, "Season Posters could not download {Url}.", url);
                timeLimit = RetryTimeout;
                leftAlone = source.Failed(busy: false);
            }

            if (leftAlone is { } wait)
                _logger.LogWarning("Season Posters gets no images from {Host}, so its posters go unchecked for lookalikes. Scans will ask it again in {Minutes} minutes.", address.Host, wait.TotalMinutes);
            if (!source.CanAsk)
                return (null, Failure.SourceDown);
            if (!tryAgain || attempt == DownloadAttempts || Stopwatch.GetElapsedTime(started) >= LongestDownload)
                return (null, Failure.Temporary);

            await Task.Delay(delay < LongestRetryDelay ? delay : LongestRetryDelay, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads an image for as long as it keeps arriving, or returns null when it is too large.</summary>
    private async Task<byte[]?> ReadBodyAsync(HttpContent content, CancellationTokenSource timeout, long started)
    {
        if (content.Headers.ContentLength > MaxDownloadBytes)
            return null;

        timeout.CancelAfter(StallTimeout);
        var stream = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var body = new MemoryStream((int)(content.Headers.ContentLength ?? 0));
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > MaxDownloadBytes)
                    return null;

                if (Stopwatch.GetElapsedTime(started) >= LongestDownload)
                    throw new IOException("The image took too long to arrive.");

                body.Write(buffer, 0, read);
                timeout.CancelAfter(StallTimeout);
            }

            return body.ToArray();
        }
    }

    private static bool IsTemporary(HttpStatusCode status)
        => status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;

    private Dictionary<Guid, PosterFingerprint> Known()
        => _known ??= Load();

    private Dictionary<Guid, PosterFingerprint> Load()
    {
        try
        {
            return FingerprintStore.Read(_path);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Season Posters could not read its stored fingerprints, so it will make them again.");
            return [];
        }
    }

    /// <summary>
    /// Saves now and then until stopped. The time between saves grows with how long they take, so a slow disk is not
    /// kept busy, and a failed save is left for the end of the run.
    /// </summary>
    private async Task SaveRegularlyAsync(CancellationToken stop)
    {
        var interval = SaveInterval;
        while (true)
        {
            await Task.Delay(interval, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stop.IsCancellationRequested)
                return;

            var started = Stopwatch.GetTimestamp();
            if (!await SaveAsync().ConfigureAwait(false))
                return;

            var pause = Stopwatch.GetElapsedTime(started) * 20;
            interval = pause > SaveInterval ? pause : SaveInterval;
        }
    }

    /// <summary>
    /// Saves the fingerprints unless the file already has them all. It writes a copy, so <see cref="Find"/> never waits
    /// for the disk. Returns false when they could not be stored.
    /// </summary>
    private async Task<bool> SaveAsync()
    {
        await _saving.WaitAsync().ConfigureAwait(false);
        try
        {
            Dictionary<Guid, PosterFingerprint> copy;
            long version;
            lock (_lock)
            {
                version = _version;
                if (version == _savedVersion)
                    return true;
                copy = new(Known());
            }

            FingerprintStore.Write(_path, copy);
            _savedVersion = version;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Season Posters could not store its fingerprints. They stay in memory until a restart.");
            return false;
        }
        finally
        {
            _saving.Release();
        }
    }
}
