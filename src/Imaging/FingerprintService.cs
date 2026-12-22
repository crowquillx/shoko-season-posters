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

    private readonly IImageManager _images;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<FingerprintService> _logger;
    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _failed = [];
    private readonly SemaphoreSlim _decoding = new(Decodes, Decodes);
    private Dictionary<Guid, PosterFingerprint>? _known;
    private volatile bool _decoderMissing;

    public FingerprintService(IImageManager images, IHttpClientFactory http, PluginPaths<Plugin> paths, ILogger<FingerprintService> logger)
        : this(images, http, Path.Combine(paths.DatabasePath, "fingerprints.json"), logger)
    {
    }

    internal FingerprintService(IImageManager images, IHttpClientFactory http, string path, ILogger<FingerprintService> logger)
    {
        _images = images;
        _http = http;
        _path = path;
        _logger = logger;
    }

    /// <summary>False once decoding has failed for want of Magick.NET, after which no more fingerprints are made.</summary>
    public bool CanDecode => !_decoderMissing;

    public PosterFingerprint? Find(Guid uniquenessKey)
    {
        lock (_lock)
            return Known().GetValueOrDefault(uniquenessKey);
    }

    /// <summary>
    /// Fingerprints the posters given as uniqueness key to image ID, skipping ones already known or that failed
    /// before. Returns how many were added.
    /// </summary>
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
            todo = wanted.Where(pair => !known.ContainsKey(pair.Key) && !_failed.Contains(pair.Key)).ToArray();
        }

        if (todo.Length == 0)
            return 0;

        var added = 0;
        var done = 0;
        var range = new ProgressRange(progress);
        range.Report(0);
        var lanes = todo.ToLookup(pair => IsTmdbDownload(pair.Value));
        await Task.WhenAll(RunAsync(lanes[true], TmdbParallelism), RunAsync(lanes[false], Parallelism)).ConfigureAwait(false);

        if (added > 0)
        {
            lock (_lock)
                Save();
            _logger.LogDebug("Season Posters fingerprinted {Added} of {Wanted} posters.", added, todo.Length);
        }

        return added;

        Task RunAsync(IEnumerable<KeyValuePair<Guid, Guid>> posters, int parallelism)
            => Parallel.ForEachAsync(posters, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken }, AddOneAsync);

        async ValueTask AddOneAsync(KeyValuePair<Guid, Guid> pair, CancellationToken token)
        {
            var fingerprint = await ReadAsync(pair.Value, token).ConfigureAwait(false);
            int finished;
            lock (_lock)
            {
                finished = ++done;
                if (fingerprint is null)
                {
                    _failed.Add(pair.Key);
                }
                else
                {
                    Known()[pair.Key] = fingerprint;
                    added++;
                }
            }

            range.Report(finished, todo.Length);
        }
    }

    private bool IsTmdbDownload(Guid imageId)
        => _images.GetImageByID(imageId) is { IsAvailable: false } image
            && Uri.TryCreate(ThumbnailUrl(image), UriKind.Absolute, out var url)
            && url.Host.Equals(TmdbImageHost, StringComparison.OrdinalIgnoreCase);

    private string? ThumbnailUrl(IImage image) => RemoteImages.Url(_images, image, "w185");

    private async Task<PosterFingerprint?> ReadAsync(Guid imageId, CancellationToken cancellationToken)
    {
        try
        {
            var image = _images.GetImageByID(imageId);
            if (image is null)
                return null;

            var data = image.IsAvailable ? await ReadLocalAsync(image, cancellationToken).ConfigureAwait(false) : null;
            if (data is null && ThumbnailUrl(image) is { } url)
                data = await DownloadAsync(url, cancellationToken).ConfigureAwait(false);

            if (data is null)
                return null;

            await _decoding.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return Decode(data) is { } pixels ? new PosterFingerprint(pixels) : null;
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
            return null;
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

    private async Task<byte[]?> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        var client = _http.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan delay;
            using (var response = await client.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode)
                {
                    return response.Content.Headers.ContentLength > MaxDownloadBytes
                        ? null
                        : await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                }

                if (attempt == DownloadAttempts || response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                    return null;

                // Waiting keeps this poster's place, so a source that asks for less soon gets less.
                delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 << attempt);
            }

            await Task.Delay(delay < LongestRetryDelay ? delay : LongestRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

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

    private void Save()
    {
        try
        {
            FingerprintStore.Write(_path, Known());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Season Posters could not store its fingerprints. They stay in memory until a restart.");
        }
    }
}
