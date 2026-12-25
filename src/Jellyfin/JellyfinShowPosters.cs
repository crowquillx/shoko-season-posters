using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata.Services;
using Shoko.SeasonPosters.Library;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Jellyfin;

/// <summary>Uploads show posters straight to Jellyfin, and uploads them again when a refresh replaces them.</summary>
public sealed class JellyfinShowPosters(
    IServiceScopeFactory scopes,
    IImageManager images,
    StateStore store,
    ConfigurationProvider<SeasonPostersConfiguration> configuration,
    ILogger<JellyfinShowPosters> logger)
{
    /// <summary>Up to this many shows, asking for each one's seasons is quicker than listing every specials season.</summary>
    internal const int FewShows = 5;

    /// <summary>
    /// How many failed requests a check answers by asking for half as many items. One item Jellyfin cannot return costs
    /// about eight, and this stops a check from asking for everything one by one when Jellyfin can return nothing.
    /// </summary>
    internal const int MostSplits = 50;

    /// <summary>
    /// The same while Jellyfin has yet to return anything. Narrowing down to one item takes seven, so after this many
    /// Jellyfin itself is the trouble.
    /// </summary>
    internal const int MostSplitsUnanswered = 8;

    /// <summary>
    /// The first poster the last complete check left unchecked for want of splits. The next check starts there, so the same
    /// posters do not miss out every time.
    /// </summary>
    private volatile string? _startAt;

    /// <summary>The upload record key of a show's specials season poster.</summary>
    internal static string SpecialsKey(string showKey) => $"{showKey}#specials";

    /// <summary>
    /// Uploads each show's own poster, and its specials poster to its specials season. Shows only Silo sees are left
    /// out, since Jellyfin shows their series separately.
    /// </summary>
    public async Task<(int Uploaded, int Failed)> SyncAsync(IReadOnlyList<ShowPlan> plans, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plans);
        store.Update(state =>
        {
            // One save for all of them, since each takes a while on a slow disk.
            var removed = false;
            foreach (var plan in plans)
            {
                if (plan.IsSiloOnly || plan.JellyfinPosterImageId is null)
                    removed |= state.Uploads.Remove(plan.Key);
                if (plan.IsSiloOnly || plan.SpecialsPosterImageId is null)
                    removed |= state.Uploads.Remove(SpecialsKey(plan.Key));
            }

            return (true, removed);
        });

        var wanted = plans
            .Where(plan => !plan.IsSiloOnly && (plan.JellyfinPosterImageId is not null || plan.SpecialsPosterImageId is not null))
            .ToArray();
        if (wanted.Length == 0 || !TryGetConnection(out var url, out var key))
            return (0, 0);

        using var scope = scopes.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<JellyfinClient>();
        JellyfinShowIndex shows;
        try
        {
            shows = new JellyfinShowIndex(await client.ListShowsAsync(url, key, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            logger.LogWarning(exception, "Season Posters could not list shows from Jellyfin.");
            return (0, wanted.Length);
        }

        var allSpecials = wanted.Count(plan => plan.SpecialsPosterImageId is not null) > FewShows
            ? await ListSpecialsAsync(client, url, key, cancellationToken).ConfigureAwait(false)
            : null;
        var uploaded = 0;
        var failed = 0;
        foreach (var plan in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var movieSeriesIds = plan.Series.Where(item => item.IsMovieType).Select(item => item.SeriesId).ToHashSet();
            var show = shows.Find(plan, movieSeriesIds);
            if (show is null)
            {
                logger.LogDebug("Season Posters found no single Jellyfin show for {ShowKey}.", plan.Key);
                continue;
            }

            if (plan.JellyfinPosterImageId is { } showPoster)
                Count(await SyncItemAsync(client, url, key, plan.Key, show, showPoster, cancellationToken).ConfigureAwait(false));

            if (plan.SpecialsPosterImageId is { } specialsPoster)
            {
                var specials = allSpecials is null
                    ? await FindSpecialsAsync(client, url, key, show, cancellationToken).ConfigureAwait(false)
                    : allSpecials.GetValueOrDefault(show.Id);
                if (specials is null)
                    logger.LogDebug("Season Posters found no specials season in Jellyfin for {ShowKey}.", plan.Key);
                else
                    Count(await SyncItemAsync(client, url, key, SpecialsKey(plan.Key), specials, specialsPoster, cancellationToken).ConfigureAwait(false));
            }
        }

        return (uploaded, failed);

        void Count(bool? result)
        {
            if (result == true)
                uploaded++;
            else if (result == false)
                failed++;
        }
    }

    /// <summary>Uploads the poster unless Jellyfin already has it. Null means there was nothing to do.</summary>
    private async Task<bool?> SyncItemAsync(JellyfinClient client, string url, string key, string uploadKey, JellyfinShow item, Guid imageId, CancellationToken cancellationToken)
    {
        var previous = store.Read(state => state.Uploads.GetValueOrDefault(uploadKey));
        if (previous is not null && previous.ImageId == imageId && previous.ItemId == item.Id && previous.Tag == item.PrimaryTag)
            return null;

        return await UploadAsync(client, url, key, uploadKey, item.Id, imageId, cancellationToken).ConfigureAwait(false) is UploadResult.Uploaded;
    }

    /// <summary>Every show's specials season, by show ID, or none when Jellyfin fails, so show posters are still uploaded.</summary>
    private async Task<IReadOnlyDictionary<string, JellyfinShow>> ListSpecialsAsync(JellyfinClient client, string url, string key, CancellationToken cancellationToken)
    {
        try
        {
            return await client.ListSpecialsAsync(url, key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            logger.LogWarning(exception, "Season Posters could not list the specials seasons in Jellyfin.");
            return new Dictionary<string, JellyfinShow>();
        }
    }

    private async Task<JellyfinShow?> FindSpecialsAsync(JellyfinClient client, string url, string key, JellyfinShow show, CancellationToken cancellationToken)
    {
        try
        {
            var seasons = await client.ListSeasonsAsync(url, key, show.Id, cancellationToken).ConfigureAwait(false);
            return seasons.FirstOrDefault(season => season.IndexNumber == 0);
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            logger.LogWarning(exception, "Season Posters could not list the seasons of Jellyfin show {ItemId}.", show.Id);
            return null;
        }
    }

    /// <summary>
    /// Shokofin's refreshes replace every image on an item, including an uploaded show poster. This compares Jellyfin's
    /// image tag with the one recorded after the upload, and restores the poster when they differ.
    /// </summary>
    public async Task<(int Uploaded, int Failed)> ReconcileAsync(CancellationToken cancellationToken)
    {
        var uploads = store.Read(state => state.Uploads.ToArray());
        if (uploads.Length == 0 || !TryGetConnection(out var url, out var key))
            return (0, 0);

        using var scope = scopes.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<JellyfinClient>();
        var uploaded = 0;
        var failed = 0;
        var first = Math.Max(0, Array.FindIndex(uploads, pair => pair.Key == _startAt));
        uploads = [.. uploads[first..], .. uploads[..first]];
        var left = uploads.Length;
        var splits = 0;
        var answered = false;
        string? skipped = null;
        var batches = new Stack<KeyValuePair<string, JellyfinUpload>[]>(uploads.Chunk(JellyfinClient.IdsPerRequest).Reverse());
        while (batches.TryPop(out var batch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, JellyfinShow> items;
            try
            {
                var ids = batch.Select(pair => pair.Value.ItemId).Distinct().ToArray();
                items = await client.GetItemsByIdAsync(url, key, ids, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsFailure(exception, cancellationToken))
            {
                if (StopsEverything(exception))
                {
                    logger.LogWarning(exception, "Season Posters stopped checking Jellyfin, with {Count} posters left for the next check.", left);
                    return (uploaded, failed + left);
                }

                // One item Jellyfin cannot return fails the whole request, so narrow it down to that item.
                if (batch.Length > 1 && splits < (answered ? MostSplits : MostSplitsUnanswered))
                {
                    splits++;
                    batches.Push(batch[(batch.Length / 2)..]);
                    batches.Push(batch[..(batch.Length / 2)]);
                    continue;
                }

                logger.LogWarning(exception, "Season Posters could not check {Count} posters in Jellyfin, starting with item {ItemId}.", batch.Length, batch[0].Value.ItemId);
                if (batch.Length > 1)
                    skipped ??= batch[0].Key;
                failed += batch.Length;
                left -= batch.Length;
                continue;
            }

            answered = true;
            cancellationToken.ThrowIfCancellationRequested();
            ForgetMissing(batch, items);
            foreach (var (showKey, upload) in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                left--;
                if (!items.TryGetValue(upload.ItemId, out var item) || item.PrimaryTag == upload.Tag || !store.Read(state => IsCurrent(state, showKey, upload)))
                    continue;

                var result = await UploadAsync(client, url, key, showKey, upload.ItemId, upload.ImageId, cancellationToken).ConfigureAwait(false);
                if (result is UploadResult.Uploaded)
                {
                    uploaded++;
                    continue;
                }

                failed++;

                // An image that is too large can also end without an answer, so only a small request tells whether
                // Jellyfin is gone.
                if (result is UploadResult.NoAnswer && !await AnswersAsync(client, url, key, upload.ItemId, cancellationToken).ConfigureAwait(false))
                {
                    logger.LogWarning("Season Posters lost Jellyfin while restoring posters, with {Count} left for the next check.", left);
                    return (uploaded, failed + left);
                }
            }
        }

        // A check that was interrupted, or that Jellyfin only answered with errors, says nothing about where to start.
        if (answered)
            _startAt = skipped;
        return (uploaded, failed);
    }

    private static bool IsCurrent(PluginState state, string showKey, JellyfinUpload upload)
        => state.Uploads.TryGetValue(showKey, out var current)
            && current.ItemId == upload.ItemId && current.ImageId == upload.ImageId && current.Tag == upload.Tag;

    private static async Task<bool> AnswersAsync(JellyfinClient client, string url, string key, string itemId, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetShowAsync(url, key, itemId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            return !StopsEverything(exception);
        }
    }

    /// <summary>Whether Jellyfin failed, rather than this plugin or a cancelled run.</summary>
    private static bool IsFailure(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// Whether every other request would fail as well: Jellyfin gave no answer, is starting up, sits behind a proxy
    /// that cannot reach it, or refuses the API key.
    /// </summary>
    private static bool StopsEverything(Exception exception)
        => exception is TaskCanceledException or HttpRequestException
        {
            StatusCode: null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        };

    private async Task<UploadResult> UploadAsync(JellyfinClient client, string url, string key, string showKey, string itemId, Guid imageId, CancellationToken cancellationToken)
    {
        try
        {
            var image = images.GetImageByID(imageId);
            if (image is null)
                return UploadResult.Failed;

            if (!image.IsAvailable && !await images.TryDownloadAsync(image, logger).ConfigureAwait(false))
                return UploadResult.Failed;

            var stream = image.GetStream();
            if (stream is null)
                return UploadResult.Failed;

            byte[] bytes;
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                bytes = buffer.ToArray();
            }

            await client.UploadPrimaryImageAsync(url, key, itemId, bytes, image.ContentType, cancellationToken).ConfigureAwait(false);
            var after = await client.GetShowAsync(url, key, itemId, cancellationToken).ConfigureAwait(false);
            store.Record(state => state.Uploads[showKey] = new JellyfinUpload { ItemId = itemId, ImageId = imageId, Tag = after?.PrimaryTag ?? string.Empty });
            return UploadResult.Uploaded;
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            logger.LogWarning(exception, "Season Posters could not upload a show poster to Jellyfin item {ItemId}.", itemId);
            return StopsEverything(exception) ? UploadResult.NoAnswer : UploadResult.Failed;
        }
    }

    /// <summary>Forgets the uploads whose items Jellyfin no longer has, in one save.</summary>
    private void ForgetMissing(IReadOnlyList<KeyValuePair<string, JellyfinUpload>> batch, IReadOnlyDictionary<string, JellyfinShow> items)
        => store.Update(state =>
        {
            var removed = false;
            foreach (var (showKey, upload) in batch)
            {
                // An apply may have recorded another item since this check began.
                if (!items.ContainsKey(upload.ItemId) && IsCurrent(state, showKey, upload))
                    removed |= state.Uploads.Remove(showKey);
            }

            return (true, removed);
        });

    private bool TryGetConnection(out string url, out string key)
    {
        var settings = configuration.Load();
        url = settings.JellyfinUrl?.Trim() ?? string.Empty;
        key = settings.JellyfinApiKey?.Trim() ?? string.Empty;
        return url.Length > 0 && key.Length > 0;
    }

    private enum UploadResult
    {
        Uploaded,
        Failed,

        /// <summary>It failed in a way that may mean Jellyfin is gone.</summary>
        NoAnswer,
    }
}
