using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Planning;
using Shoko.SeasonPosters.Library;

namespace Shoko.SeasonPosters;

/// <param name="CreatedAt">
/// When the whole library was last read. A change on the review page updates its own shows and keeps this time, since
/// every other show is still as old as this.
/// </param>
/// <param name="Shows">Every show's plan.</param>
/// <param name="IsUnfinished">
/// Whether posters are still being checked for lookalikes, so its picks may change. It is only to look at: nothing is
/// applied or stored from it.
/// </param>
public sealed record LibraryPlan(DateTimeOffset CreatedAt, IReadOnlyList<ShowPlan> Shows, bool IsUnfinished = false);

public sealed record ApplyResult(int Changed, int Failed, int JellyfinUploaded, int JellyfinFailed, int ShowPostersFailed = 0);

/// <summary>Plans and applies posters. Only one scan or apply runs at a time.</summary>
public sealed class PosterService(
    ShokoLibrary library,
    IImageManager images,
    StateStore store,
    JellyfinShowPosters jellyfin,
    FingerprintService fingerprints,
    ConfigurationProvider<SeasonPostersConfiguration> configuration,
    ILogger<PosterService> logger,
    IHostApplicationLifetime? lifetime = null)
{
    /// <summary>
    /// Each round fingerprints the posters the last one compared without one. Most shows settle in two or three, and
    /// a poster still unchecked after the last round counts as different.
    /// </summary>
    private const int MaxLookalikeRounds = 6;
    private const int MaxLookalikeQueries = 300;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile LibraryPlan? _latest;

    /// <summary>The settings the latest plan was made with. Only used while holding the gate.</summary>
    private PlanSettings? _latestSettings;

    /// <summary>
    /// Whether a change was made that the latest plan may not show yet, because the change or its planning did not
    /// finish. The next planning then reads the whole library. Only used while holding the gate.
    /// </summary>
    private bool _unplannedChange;

    /// <summary>
    /// The comparisons the last full scan used, so the next one only makes new ones. A finished scan replaces them whole,
    /// so the review page's checks can read them during a scan.
    /// </summary>
    private volatile IReadOnlyDictionary<(PosterFingerprint, PosterFingerprint), Likeness>? _comparisons;

    /// <summary>
    /// The first scan's plan while its posters are still checked for lookalikes. Only set until there is a finished
    /// plan, and kept apart from <see cref="_latest"/> so nothing can take it for one.
    /// </summary>
    private volatile LibraryPlan? _unfinished;
    private readonly TaskCompletionSource _anyPlan = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finishedPlan = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _firstScanLock = new();
    private readonly CancellationToken _stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
    private Task? _firstScan;

    /// <summary>The last finished plan, or null when there is none yet since the server started.</summary>
    public LibraryPlan? Latest => _latest;

    /// <summary>
    /// Returns the latest plan, or while the first scan still checks posters for lookalikes, its unfinished one. Starts
    /// that scan when needed. It does not stop with the request, so closing or reloading the page loses no work.
    /// </summary>
    public async Task<LibraryPlan> GetEarlyPlanAsync(CancellationToken cancellationToken)
    {
        if (_latest is { } latest)
            return latest;

        var scan = StartFirstScan(retry: true);
        await (await Task.WhenAny(_anyPlan.Task, scan).WaitAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        // Read in this order, since a finished plan is set before the unfinished one is let go.
        var unfinished = _unfinished;
        return _latest ?? unfinished!;
    }

    /// <summary>
    /// Waits for the first finished plan, but no longer than <paramref name="wait"/>, and returns whether there is one.
    /// Throws when the scan making it failed, which is not tried again until <see cref="GetEarlyPlanAsync"/> is called.
    /// </summary>
    public async Task<bool> WaitForFinishedPlanAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        if (_latest is not null)
            return true;

        // After a restart nobody has started the scan yet.
        var scan = StartFirstScan(retry: false);
        try
        {
            await (await Task.WhenAny(_finishedPlan.Task, scan).WaitAsync(wait, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!scan.IsFaulted)
        {
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Not a failure: the next server to start carries on from the fingerprints this one saved.
        }

        return _latest is not null;
    }

    /// <summary>How many comparisons are kept for the next scan, for tests.</summary>
    internal int ComparisonsKept => _comparisons?.Count ?? 0;

    public async Task<LibraryPlan> ScanAsync(CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ScanCoreAsync(cancellationToken, new ProgressRange(progress)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts the scan that makes the first plan, or returns the one already started, so any number of pages share it.</summary>
    private Task StartFirstScan(bool retry)
    {
        lock (_firstScanLock)
        {
            if (_firstScan is null || (retry && _firstScan is { IsFaulted: true } or { IsCanceled: true }))
                _firstScan = Task.Run(RunFirstScanAsync);
            return _firstScan;
        }
    }

    private async Task RunFirstScanAsync()
    {
        await _gate.WaitAsync(_stopping).ConfigureAwait(false);
        try
        {
            // Another scan or an apply may have made a plan while this one waited.
            if (_latest is null)
                await ScanCoreAsync(_stopping).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Season Posters could not finish its first scan.");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs on a schedule or after a change: applies when the admin enabled that, and otherwise only refreshes the plan.</summary>
    public async Task RunAutomaticPassAsync(CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        if (configuration.Load().AutoApply)
            await ApplyAsync(null, cancellationToken, progress).ConfigureAwait(false);
        else
            await ScanAsync(cancellationToken, progress).ConfigureAwait(false);
    }

    public async Task<ApplyResult> ApplyAsync(IReadOnlySet<string>? showKeys, CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Planning and downloading posters take most of the time; the rest is quick.
            ImageDownloads.StartRun();
            var steps = new ProgressRange(progress);
            var plan = await ScanCoreAsync(cancellationToken, steps.Part(0, 60)).ConfigureAwait(false);
            var shows = showKeys is null ? plan.Shows : plan.Shows.Where(show => showKeys.Contains(show.Key)).ToArray();
            var decisions = shows.SelectMany(show => show.Series).Where(item => item.Action is DecisionAction.SetPreferred).ToArray();
            _unplannedChange = true;
            var posters = decisions.Select(item => item.ImageId!.Value).Concat(ShowPosterIds(shows));
            await images.DownloadAllAsync(posters, logger, steps.Part(60, 80), cancellationToken).ConfigureAwait(false);
            var setting = steps.Part(80, 85);
            var changed = 0;
            var failed = 0;
            foreach (var decision in decisions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await SetPreferredAsync(decision.SeriesId, decision.ImageId!.Value).ConfigureAwait(false))
                    changed++;
                else
                    failed++;
                setting.Report(changed + failed, decisions.Length);
            }

            steps.Report(85);
            var showPostersFailed = await RecordShowPostersAsync(shows, cancellationToken).ConfigureAwait(false);
            steps.Report(90);
            var (uploaded, uploadFailed) = await jellyfin.SyncAsync(shows, cancellationToken).ConfigureAwait(false);
            steps.Report(95);
            await ScanCoreAsync(cancellationToken, steps.Part(95, 100)).ConfigureAwait(false);
            logger.LogInformation(
                "Season Posters applied {Changed} posters ({Failed} failed), recorded show posters ({ShowPostersFailed} could not be downloaded) and uploaded {Uploaded} show posters to Jellyfin ({UploadFailed} failed).",
                changed, failed, showPostersFailed, uploaded, uploadFailed);
            return new ApplyResult(changed, failed, uploaded, uploadFailed, showPostersFailed);
        }
        finally
        {
            _gate.Release();
            store.Flush();
        }
    }

    /// <summary>Keeps a choice from the review page and applies it straight away, replacing any other preferred poster.</summary>
    public async Task<bool> PinAsync(int seriesId, Guid imageId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = StartChange();
            store.Update(state =>
            {
                state.Pins[seriesId] = imageId;
                return (true, true);
            });
            var applied = await SetPreferredAsync(seriesId, imageId).ConfigureAwait(false);
            await PlanChangeAsync(current, seriesId, cancellationToken).ConfigureAwait(false);
            return applied;
        }
        finally
        {
            _gate.Release();
            store.Flush();
        }
    }

    /// <summary>Stores an uploaded poster and pins it to the series.</summary>
    public async Task<bool> PinUploadAsync(int seriesId, Stream stream, string? contentType, CancellationToken cancellationToken)
    {
        var uploaded = images.UploadImage(stream, contentType, userSubmitted: true);
        return await PinAsync(seriesId, uploaded.ID, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a series to automatic: removes any choice from the review page, and hands over a poster that was set
    /// outside this plugin, so the next apply decides again.
    /// </summary>
    public async Task UnpinAsync(int seriesId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var series = library.GetSeries(seriesId);
            var preferred = series is null
                ? []
                : ((IWithImages)series).GetImages(new() { ImageType = ImageEntityType.Primary, IsPreferred = true, LinkedEntityImages = false });
            var current = StartChange();
            store.Update(state =>
            {
                state.Pins.Remove(seriesId);

                // The poster stays preferred for now, and marking it as ours lets the next apply replace it.
                if (preferred.Count > 0)
                    state.Assigned[seriesId] = preferred[0].ID;
                return (true, true);
            });
            await PlanChangeAsync(current, seriesId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateShowAsync(string showKey, Action<ShowSettings> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = StartChange();
            store.Update(state =>
            {
                if (!state.Shows.TryGetValue(showKey, out var settings))
                    state.Shows[showKey] = settings = new ShowSettings();
                change(settings);
                return (true, true);
            });

            // Any series of the show leads to the group it is made from.
            var seriesId = current?.Shows.FirstOrDefault(show => show.Key == showKey)?.Series.FirstOrDefault()?.SeriesId;
            await PlanChangeAsync(current, seriesId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(int Uploaded, int Failed)> ReconcileJellyfinAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await jellyfin.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            store.Flush();
        }
    }

    /// <summary>Stores an uploaded poster and makes it the show's own poster. It is applied with the show.</summary>
    public Task UploadShowPosterAsync(string showKey, Stream stream, string? contentType, CancellationToken cancellationToken)
    {
        var uploaded = images.UploadImage(stream, contentType, userSubmitted: true);
        return UpdateShowAsync(showKey, settings => settings.PinnedShowPosterImageId = uploaded.ID, cancellationToken);
    }

    /// <summary>The show and specials posters last applied, per show key, so the review page can tell what is pending.</summary>
    public IReadOnlyDictionary<string, (Guid? Show, Guid? Specials)> AppliedShowPosters()
        => store.Read(state => state.ShowPosters.ToDictionary(pair => pair.Key, pair => (pair.Value.ImageId, pair.Value.SpecialsImageId)));

    /// <summary>Stores an uploaded poster and makes it the show's specials poster. It is applied with the show.</summary>
    public Task UploadSpecialsPosterAsync(string showKey, Stream stream, string? contentType, CancellationToken cancellationToken)
    {
        var uploaded = images.UploadImage(stream, contentType, userSubmitted: true);
        return UpdateShowAsync(showKey, settings => settings.PinnedSpecialsPosterImageId = uploaded.ID, cancellationToken);
    }

    /// <summary>
    /// Says which posters in use in a show each given image looks like, for the review page's choosers. Images are
    /// fingerprinted as needed, so this can take a few seconds the first time.
    /// </summary>
    /// <param name="showKey">The show the images would be used in.</param>
    /// <param name="seriesId">The entry being chosen for, which is left out, or null for the show or specials poster.</param>
    /// <param name="specials">Whether the specials poster is being chosen, which is then left out.</param>
    /// <param name="imageIds">The images to check.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Resemblance>>> FindLookalikesAsync(
        string showKey,
        int? seriesId,
        bool specials,
        IReadOnlyCollection<Guid> imageIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imageIds);
        var plan = (Latest ?? await ScanAsync(cancellationToken).ConfigureAwait(false)).Shows.FirstOrDefault(show => show.Key == showKey);
        if (plan is null)
            return new Dictionary<Guid, IReadOnlyList<Resemblance>>();

        var known = plan.Series.SelectMany(series => series.Alternatives)
            .Concat(plan.ShowPosterAlternatives)
            .Concat(plan.SpecialsPosterAlternatives ?? [])
            .DistinctBy(poster => poster.ImageId)
            .ToDictionary(poster => poster.ImageId);
        PosterCandidate Find(Guid id) => known.GetValueOrDefault(id) ?? new PosterCandidate(id, id, PosterKind.Other);

        var inUse = plan.Series
            .Where(series => series.ImageId is not null && series.SeriesId != seriesId)
            .Select(series => (Poster: Find(series.ImageId!.Value), UsedBy: series.Title))
            .ToList();
        var choosingShowPoster = seriesId is null && !specials;
        if (!choosingShowPoster && plan.JellyfinPosterImageId is { } showPoster)
            inUse.Add((Find(showPoster), "Show poster"));
        if (!specials && plan.SpecialsPosterImageId is { } specialsPoster)
            inUse.Add((Find(specialsPoster), "Specials"));

        var requested = imageIds.Distinct().Take(MaxLookalikeQueries).Select(Find).ToArray();
        var wanted = requested.Concat(inUse.Select(item => item.Poster))
            .DistinctBy(poster => poster.UniquenessKey)
            .ToDictionary(poster => poster.UniquenessKey, poster => poster.ImageId);
        await fingerprints.AddAsync(wanted, cancellationToken).ConfigureAwait(false);

        // Report every lookalike whatever the setting says, since this only informs a choice.
        var lookalikes = new FingerprintLookalikes(fingerprints.Find, LookalikePolicy.AvoidSameArtwork, new PosterComparisons(_comparisons));
        return requested.ToDictionary(
            poster => poster.ImageId,
            poster => (IReadOnlyList<Resemblance>)inUse
                .Select(item => new Resemblance(item.UsedBy, lookalikes.Compare(poster, item.Poster)))
                .Where(item => item.Likeness is not Likeness.Different)
                .ToArray());
    }

    /// <summary>
    /// Notes that a change is being made, and returns the plan it can be planned into, or null when the latest plan
    /// already missed an earlier change.
    /// </summary>
    private LibraryPlan? StartChange()
    {
        var current = _unplannedChange ? null : _latest;
        _unplannedChange = true;
        return current;
    }

    /// <summary>
    /// Plans again only the shows made from the changed series' group, and puts them in the current plan. A change
    /// reaches no further: shows are planned apart, except that a group's Silo-only show uses its series' own shows.
    /// Reads the whole library instead when there is no plan to put them in, or the group no longer matches it.
    /// </summary>
    private async Task PlanChangeAsync(LibraryPlan? current, int? seriesId, CancellationToken cancellationToken)
    {
        var settings = PlanSettings.From(configuration.Load());
        if (current is not null && seriesId is { } id && settings == _latestSettings)
        {
            var shows = store.Read(state => library.ReadShowsWith(id, state));
            if (FindShows(current.Shows, shows) is { } start)
            {
                // Starts from the last scan's comparisons but leaves them as they are. Keeping only the ones used here
                // would lose every other show's, and the next scan would have to make them again.
                var comparisons = new PosterComparisons(_comparisons);
                var plans = await PlanShowsAsync(shows, settings, comparisons, cancellationToken).ConfigureAwait(false);
                var updated = current.Shows.ToArray();
                plans.CopyTo(updated, start);
                SetLatest(current with { Shows = updated }, settings);
                return;
            }
        }

        await ScanCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where a group's shows are in a plan, or null unless the plan has the same shows there with the same series, as
    /// it does not after a series moved or the group was split up.
    /// </summary>
    private static int? FindShows(IReadOnlyList<ShowPlan> plans, IReadOnlyList<ShowFacts> shows)
    {
        if (shows.Count == 0)
            return null;

        var start = 0;
        while (start < plans.Count && plans[start].Key != shows[0].Key)
            start++;
        if (start + shows.Count > plans.Count)
            return null;

        for (var index = 0; index < shows.Count; index++)
        {
            var plan = plans[start + index];
            if (plan.Key != shows[index].Key
                || !plan.Series.Select(series => series.SeriesId).ToHashSet().SetEquals(shows[index].Series.Select(series => series.Id)))
                return null;
        }

        return start;
    }

    private async Task<LibraryPlan> ScanCoreAsync(CancellationToken cancellationToken, ProgressRange? progress = null)
    {
        progress?.Report(0);
        var settings = PlanSettings.From(configuration.Load());
        var createdAt = DateTimeOffset.UtcNow;
        var shows = store.Read(library.ReadShows);
        var comparisons = new PosterComparisons(_comparisons);
        var plan = new LibraryPlan(createdAt, await PlanShowsAsync(shows, settings, comparisons, cancellationToken, progress, _latest is null ? ShowEarly : null).ConfigureAwait(false));
        SetLatest(plan, settings);
        _comparisons = comparisons.Keep();
        progress?.Report(100);
        return plan;

        void ShowEarly(ShowPlan[] early)
        {
            _unfinished = new LibraryPlan(createdAt, early, IsUnfinished: true);
            _anyPlan.TrySetResult();
        }
    }

    private void SetLatest(LibraryPlan plan, PlanSettings settings)
    {
        _latest = plan;
        _unfinished = null;
        _anyPlan.TrySetResult();
        _finishedPlan.TrySetResult();
        _latestSettings = settings;
        _unplannedChange = false;
    }

    /// <summary>Plans shows, in the order given. A Silo-only show needs its series' own shows among them.</summary>
    /// <param name="shows">The shows to plan.</param>
    /// <param name="settings">The settings to plan with.</param>
    /// <param name="comparisons">The comparisons to start from, which the new ones are added to.</param>
    /// <param name="cancellationToken">Cancels the planning.</param>
    /// <param name="progress">
    /// Where to report how far the planning is, or null. Fingerprinting takes nearly all of a first scan. Most of it is
    /// in the first round, so each round gets four fifths of what is left.
    /// </param>
    /// <param name="showEarly">Gets the plan of each round that leaves posters to check, or null.</param>
    private async Task<ShowPlan[]> PlanShowsAsync(
        IReadOnlyList<ShowFacts> shows,
        PlanSettings settings,
        PosterComparisons comparisons,
        CancellationToken cancellationToken,
        ProgressRange? progress = null,
        Action<ShowPlan[]>? showEarly = null)
    {
        var options = new PlanOptions(
            PosterRanking.ParseLanguages(settings.PosterLanguages),
            settings.MinimumSeasonSharePercent,
            PosterRanking.ParseLanguages(settings.ShowPosterLanguages));
        var roundStart = 0m;
        for (var round = 1; ; round++)
        {
            var lookalikes = new FingerprintLookalikes(fingerprints.Find, settings.Lookalikes, comparisons);
            var plans = new Dictionary<string, ShowPlan>(StringComparer.Ordinal);
            foreach (var show in shows.Where(show => !show.IsSiloOnly))
                plans[show.Key] = PosterPlanner.Plan(show, options, lookalikes);

            // A show only Silo sees keeps the season posters its series got in their own shows.
            var decided = plans.Values.SelectMany(show => show.Series).GroupBy(series => series.SeriesId).ToDictionary(group => group.Key, group => group.First());
            foreach (var show in shows.Where(show => show.IsSiloOnly))
                plans[show.Key] = PosterPlanner.Plan(show, options, lookalikes, decided);

            if (lookalikes.Missing.Count > 0)
                showEarly?.Invoke(shows.Select(show => plans[show.Key]).ToArray());

            var roundEnd = roundStart + ((100 - roundStart) * 0.8m);
            if (lookalikes.Missing.Count == 0
                || round == MaxLookalikeRounds
                || await fingerprints.AddAsync(lookalikes.Missing, cancellationToken, progress?.Part(roundStart, roundEnd)).ConfigureAwait(false) == 0)
                return shows.Select(show => plans[show.Key]).ToArray();

            roundStart = roundEnd;
        }
    }

    /// <summary>
    /// Downloads each applied show's own poster and records it, so clients that build shows from Shoko, such as the
    /// Silo ShokoAnime plugin, can use it. Returns how many could not be downloaded.
    /// </summary>
    private async Task<int> RecordShowPostersAsync(IReadOnlyList<ShowPlan> shows, CancellationToken cancellationToken)
    {
        var available = new HashSet<Guid>();
        var failed = 0;
        foreach (var imageId in ShowPosterIds(shows).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = images.GetImageByID(imageId);
            if (image is not null && (image.IsAvailable || await images.TryDownloadAsync(image, logger).ConfigureAwait(false)))
                available.Add(imageId);
            else
                failed++;
        }

        store.Update(state => (true, ShowPosterRecords.Update(state.ShowPosters, shows, available)));
        return failed;
    }

    private static IEnumerable<Guid> ShowPosterIds(IEnumerable<ShowPlan> shows)
        => shows.SelectMany(show => new[] { show.JellyfinPosterImageId, show.SpecialsPosterImageId }).OfType<Guid>();

    private async Task<bool> SetPreferredAsync(int seriesId, Guid imageId)
    {
        var series = library.GetSeries(seriesId);
        var image = images.GetImageByID(imageId);
        if (series is null || image is null)
        {
            logger.LogWarning("Season Posters could not find series {SeriesId} or image {ImageId}.", seriesId, imageId);
            return false;
        }

        // Shokofin skips images that are not on disk, and would then fall back to a poster shared with other seasons.
        if (!image.IsAvailable && !await images.TryDownloadAsync(image, logger).ConfigureAwait(false))
            return false;

        images.SetPreferredImageForEntity(series, ImageEntityType.Primary, image);
        store.Record(state => state.Assigned[seriesId] = imageId);
        return true;
    }

    /// <summary>
    /// The settings a plan depends on. A plan made with others is not updated in part, which would leave its shows
    /// planned by different rules.
    /// </summary>
    private sealed record PlanSettings(
        string? PosterLanguages,
        string? ShowPosterLanguages,
        int MinimumSeasonSharePercent,
        LookalikePolicy Lookalikes,
        SplitSeasonPolicy SplitSeasons,
        ShowPosterMode ShowPoster,
        ShowPosterText ShowPosterText,
        SpecialsPosterMode SpecialsPoster)
    {
        public static PlanSettings From(SeasonPostersConfiguration settings)
            => new(
                settings.PosterLanguages,
                settings.ShowPosterLanguages,
                settings.MinimumSeasonSharePercent,
                settings.Lookalikes,
                settings.SplitSeasons,
                settings.ShowPoster,
                settings.ShowPosterText,
                settings.SpecialsPoster);
    }
}
