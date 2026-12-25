using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;

namespace Shoko.SeasonPosters.Library;

/// <summary>
/// Downloads images into Shoko without letting one that fails stop the rest. Shoko throws when an image is gone or its
/// source is down, the latter after trying for about 16 s.
/// </summary>
internal static class ImageDownloads
{
    /// <summary>
    /// How many images are downloaded from TMDB at once, which is what Shoko's own queue allows.
    /// </summary>
    internal const int TmdbParallelism = 4;

    /// <summary>How many images are downloaded from all other sources at once, such as AniDB, which may not take kindly to more.</summary>
    internal const int Parallelism = 2;

    /// <summary>
    /// How many downloads in a row must find a source down before a run leaves it alone. Shoko has tried each of them
    /// four times by then.
    /// </summary>
    internal const int FailuresBeforeGivingUp = 3;

    /// <summary>
    /// How long to wait after finding a source down before asking it for another image. Downloads that were under way
    /// together fail together, and this lets the rest be counted first.
    /// </summary>
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(1);

    private const string TmdbImageHost = "image.tmdb.org";
    private static readonly AsyncLocal<Run?> _current = new();

    /// <summary>
    /// The images whose last download failed, numbered in the order they failed. Kept across runs, but not restarts.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, long> _failedBefore = new();
    private static long _failures;

    /// <summary>
    /// Until the calling async method returns, an image that failed is not tried again, and a source that is down is
    /// left alone.
    /// </summary>
    public static void StartRun() => _current.Value = new Run();

    /// <summary>
    /// Puts the images whose last download failed at the end, the most recent failure last. Otherwise the same few that
    /// always fail could have every run give up on their source before it reaches the others.
    /// </summary>
    public static IEnumerable<T> FailedLast<T>(this IEnumerable<T> items, Func<T, Guid> imageId)
        => items.OrderBy(item => _failedBefore.GetValueOrDefault(imageId(item)));

    /// <summary>Whether the image's last download failed, in this run or an earlier one.</summary>
    public static bool FailedBefore(Guid imageId) => _failedBefore.ContainsKey(imageId);

    /// <summary>For tests, which would otherwise see each other's failures.</summary>
    internal static void ForgetFailures() => _failedBefore.Clear();

    /// <summary>
    /// Downloads those of the images that are not on disk, several at a time. The ones that fail are logged, and
    /// <see cref="TryDownloadAsync"/> then says so at once for the rest of the run.
    /// </summary>
    public static async Task DownloadAllAsync(this IImageManager images, IEnumerable<Guid> imageIds, ILogger logger, ProgressRange progress, CancellationToken cancellationToken)
    {
        var missing = imageIds.Distinct().Select(id => images.GetImageByID(id)).OfType<IImage>().Where(image => !image.IsAvailable).FailedLast(image => image.ID).ToArray();
        var done = 0;
        var lanes = missing.ToLookup(image => IsOnTmdb(images, image));
        await Task.WhenAll(RunAsync(lanes[true], TmdbParallelism), RunAsync(lanes[false], Parallelism)).ConfigureAwait(false);
        progress.Report(100);

        Task RunAsync(IEnumerable<IImage> lane, int parallelism)
            => Parallel.ForEachAsync(lane, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken }, async (image, token) =>
            {
                var downloaded = await images.TryDownloadAsync(image, logger).ConfigureAwait(false);
                progress.Report(Interlocked.Increment(ref done), missing.Length);
                if (!downloaded && _current.Value?.IsInDoubt(image) == true)
                    await Task.Delay(PauseAfterFailure, token).ConfigureAwait(false);
            });
    }

    /// <summary>Downloads an image, or logs why it could not and returns false.</summary>
    public static async Task<bool> TryDownloadAsync(this IImageManager images, IImage image, ILogger logger)
    {
        var run = _current.Value;
        if (run is not null && !run.ShouldTry(image))
            return false;

        string reason;
        var sourceIsDown = false;
        try
        {
            if (await images.DownloadImage(image).ConfigureAwait(false))
            {
                _failedBefore.TryRemove(image.ID, out _);
                run?.Succeeded(image);
                return true;
            }

            reason = "Shoko has nowhere to get it from.";
        }
#pragma warning disable CA1031 // Whatever is wrong with one image, the others should still be downloaded and set.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // DownloadImage takes no cancellation token, so a cancelled task here is a request that timed out.
            reason = exception.Message;
            sourceIsDown = IsSourceDown(exception);
        }

        _failedBefore[image.ID] = Interlocked.Increment(ref _failures);
        logger.LogWarning("Season Posters could not download image {ImageId} from {Source}: {Reason}", image.ID, image.Source, reason);
        if (run?.Failed(image, sourceIsDown) == true)
            logger.LogWarning("Season Posters stopped downloading from {Source} for now, after {Count} failures in a row. The next run tries again.", image.Source, FailuresBeforeGivingUp);
        return false;
    }

    private static bool IsOnTmdb(IImageManager images, IImage image)
        => Uri.TryCreate(RemoteImages.Url(images, image, "original"), UriKind.Absolute, out var url)
            && url.Host.Equals(TmdbImageHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the source gave no usable answer, rather than one about this image, such as 404, or a disk that is full.</summary>
    private static bool IsSourceDown(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => (int)status >= 500 || status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout,
        HttpRequestException or OperationCanceledException or HttpIOException => true,
        _ => false,
    };

    private sealed class Run
    {
        private readonly Lock _lock = new();
        private readonly HashSet<Guid> _failed = [];
        private readonly Dictionary<MetadataSource, int> _failuresInARow = [];
        private readonly HashSet<MetadataSource> _down = [];

        public bool ShouldTry(IImage image)
        {
            lock (_lock)
                return !_failed.Contains(image.ID) && !_down.Contains(image.Source);
        }

        /// <summary>Whether the last download from the image's source found it down, but not enough of them have to give up on it.</summary>
        public bool IsInDoubt(IImage image)
        {
            lock (_lock)
                return _failuresInARow.ContainsKey(image.Source) && !_down.Contains(image.Source);
        }

        public void Succeeded(IImage image)
        {
            lock (_lock)
                _failuresInARow.Remove(image.Source);
        }

        /// <summary>Returns true when this failure is the one that ends downloads from the source.</summary>
        public bool Failed(IImage image, bool sourceIsDown)
        {
            lock (_lock)
            {
                _failed.Add(image.ID);
                if (!sourceIsDown)
                {
                    _failuresInARow.Remove(image.Source);
                    return false;
                }

                var failures = _failuresInARow[image.Source] = _failuresInARow.GetValueOrDefault(image.Source) + 1;
                return failures >= FailuresBeforeGivingUp && _down.Add(image.Source);
            }
        }
    }
}
