using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Library;
using Shoko.SeasonPosters.Planning;
using Shoko.SeasonPosters.Web;
using Fake = Shoko.SeasonPosters.Tests.FingerprintServiceTests.Fake;

namespace Shoko.SeasonPosters.Tests;

public sealed class PosterServiceTests : IDisposable
{
    private static readonly Guid Poster = new(1, 0, 0, new byte[8]);
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingAPosterLeavesItInTheStateFile(bool pin)
    {
        var path = Path.Combine(_directory, "state.json");
        var store = new StateStore(path);
        store.Update(_ => (true, true));
        var service = Service(store);

        if (pin)
            Assert.True(await service.PinAsync(7, Poster, CancellationToken.None));
        else
            Assert.Equal(1, (await service.ApplyAsync(null, CancellationToken.None)).Changed);

        Assert.Equal([path], Directory.GetFiles(_directory));
        Assert.Equal(Poster, new StateStore(path).Read(state => state.Assigned[7]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAMissingListOfShowsAppliesEveryShow(bool everyShow)
    {
        var store = Store();

        await Controller(store).Apply(new ApplyBody { ShowKeys = everyShow ? null : [] }, CancellationToken.None);

        Assert.Equal(everyShow, store.Read(state => state.Assigned.ContainsKey(7)));
    }

    [Fact]
    public async Task AShowSettingWithAnUnknownNumberIsRefused()
    {
        var store = Store();
        var controller = Controller(store);
        ShowSettingsBody[] unknown = [new() { SplitPolicy = "7" }, new() { ShowMode = "7" }, new() { ShowText = "7" }, new() { SpecialsMode = "7" }];

        foreach (var body in unknown)
            Assert.IsType<BadRequestObjectResult>(await controller.UpdateShow("group:3", body, CancellationToken.None));
        Assert.Empty(store.Read(state => state.Shows.Keys.ToArray()));

        Assert.IsType<NoContentResult>(await controller.UpdateShow("group:3", new ShowSettingsBody { ShowMode = nameof(ShowPosterMode.SameAsMainSeason) }, CancellationToken.None));
        Assert.Equal(ShowPosterMode.SameAsMainSeason, store.Read(state => state.Shows["group:3"].ShowMode));
    }

    [Fact]
    public async Task TheFirstPlanIsShownWhileItsPostersAreStillChecked()
    {
        using var library = new CheckedLibrary();
        var service = Service(Store(), library);

        var early = await service.GetEarlyPlanAsync(CancellationToken.None);

        Assert.True(early.IsUnfinished);
        Assert.Equal(Poster, Assert.Single(Assert.Single(early.Shows).Series).ImageId);
        Assert.Null(service.Latest);
        Assert.Same(early, await service.GetEarlyPlanAsync(CancellationToken.None));
        Assert.False(await service.WaitForFinishedPlanAsync(TimeSpan.Zero, CancellationToken.None));

        library.FinishCheck();

        Assert.True(await service.WaitForFinishedPlanAsync(Patience, CancellationToken.None));
        var final = await service.GetEarlyPlanAsync(CancellationToken.None);
        Assert.False(final.IsUnfinished);
        Assert.Same(service.Latest, final);
        Assert.Equal(1, library.Reads);
    }

    [Fact]
    public async Task NothingIsAppliedOrStoredFromAnUnfinishedPlan()
    {
        using var library = new CheckedLibrary();
        var store = Store();
        var service = Service(store, library);
        Assert.True((await service.GetEarlyPlanAsync(CancellationToken.None)).IsUnfinished);

        var apply = service.ApplyAsync(null, CancellationToken.None);
        var pin = service.PinAsync(7, Poster, CancellationToken.None);
        await Task.Delay(100);

        Assert.False(apply.IsCompleted);
        Assert.False(pin.IsCompleted);
        Assert.Empty(store.Read(state => state.Assigned.ToArray()));
        Assert.Empty(store.Read(state => state.Pins.ToArray()));

        library.FinishCheck();
        Assert.Equal(1, (await apply).Changed);
        Assert.True(await pin);

        // A change is planned from the finished plan, never from the one shown early.
        Assert.False(service.Latest!.IsUnfinished);
        Assert.Equal(DecisionReason.Pinned, Assert.Single(Assert.Single(service.Latest.Shows).Series).Reason);
    }

    [Fact]
    public async Task AFirstScanCarriesOnWhenTheRequestOrAnotherScanIsCancelled()
    {
        using var library = new CheckedLibrary();
        var service = Service(Store(), library);
        using var closed = new CancellationTokenSource();

        // Someone's scan holds the turn and has shown its plan, and then their connection drops.
        var scan = service.ScanAsync(closed.Token);
        Assert.True((await service.GetEarlyPlanAsync(CancellationToken.None)).IsUnfinished);
        var waiting = service.WaitForFinishedPlanAsync(Patience, closed.Token);
        await closed.CancelAsync();
        library.FinishCheck();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(await service.WaitForFinishedPlanAsync(Patience, CancellationToken.None));
        Assert.NotNull(service.Latest);
    }

    [Fact]
    public async Task WaitingForThePlanSaysWhenItsScanFailedAndAskingForThePlanTriesAgain()
    {
        using var library = new CheckedLibrary { Broken = true };
        var service = Service(Store(), library);

        // As after a restart, when a page asks about a check this server never started.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WaitForFinishedPlanAsync(Patience, CancellationToken.None));
        library.Broken = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WaitForFinishedPlanAsync(Patience, CancellationToken.None));

        library.FinishCheck();
        Assert.NotNull(await service.GetEarlyPlanAsync(CancellationToken.None));
        Assert.True(await service.WaitForFinishedPlanAsync(Patience, CancellationToken.None));
    }

    [Fact]
    public async Task AStoppingServerDoesNotCallTheCheckFailed()
    {
        using var library = new CheckedLibrary();
        using var stopping = new CancellationTokenSource();
        var service = Service(Store(), library, stopping.Token);
        await service.GetEarlyPlanAsync(CancellationToken.None);

        var waiting = service.WaitForFinishedPlanAsync(Patience, CancellationToken.None);
        await stopping.CancelAsync();
        library.FinishCheck();

        Assert.False(await waiting);
        Assert.Null(service.Latest);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private StateStore Store() => new(Path.Combine(_directory, "state.json"));

    /// <summary>Holds up reading the library's poster, and so its lookalike check, until told.</summary>
    private sealed class CheckedLibrary : IDisposable
    {
        private readonly ManualResetEventSlim _finish = new();
        private int _reads;

        public int Reads => _reads;

        public bool Broken { get; set; }

        public void FinishCheck() => _finish.Set();

        /// <summary>Returns no image, so the poster cannot be compared and the check ends there.</summary>
        public Stream? Read()
        {
            Interlocked.Increment(ref _reads);
            _finish.Wait(Patience);
            return null;
        }

        public void Dispose() => _finish.Dispose();
    }

    private static ApiController Controller(StateStore store) => new(Service(store), null!, null!, null!);

    /// <summary>A library of one group with one series, whose only poster is AniDB's.</summary>
    private static PosterService Service(StateStore store, CheckedLibrary? check = null, CancellationToken stopping = default)
    {
        IImage? preferred = null;
        var poster = Fake.Of<IImage>((method, _) => method switch
        {
            "get_ID" or "get_PrimaryID" => Poster,
            "get_IsAvailable" => true,
            "get_Source" => MetadataSource.AniDB,
            "get_ResourceID" => "poster.jpg",
            "GetStream" => check?.Read(),
            "get_Width" or "get_Height" or "get_RatingVotes" => 1000,
            _ => null,
        });
        var anime = Fake.Of<IAnidbAnime>((_, _) => new[] { poster });
        var series = Fake.Of<IShokoSeries>((method, arguments) => method switch
        {
            "get_LocalID" or "get_AnidbAnimeID" => 7,
            "get_ParentGroupID" => 3,
            "get_Title" => "Series",
            "get_Type" => AnimeType.TV,
            "get_LinkedSeasons" => Array.Empty<ISeason>(),
            "get_LinkedSeries" => Array.Empty<ISeries>(),
            "get_AnidbAnime" => anime,
            "GetImages" => ((ImageFilteringOptions)arguments[0]!).IsPreferred == true && preferred is not null ? [preferred] : Array.Empty<IImage>(),
            _ => null,
        });
        var group = Fake.Of<IShokoGroup>((method, _) => method switch
        {
            "get_Groups" => Array.Empty<IShokoGroup>(),
            "get_Series" => new[] { series },
            "get_LocalID" => 3,
            "get_MainSeriesID" => 7,
            "get_Title" => "Group",
            _ => null,
        });
        var images = Fake.Of<IImageManager>((method, arguments) => method switch
        {
            "GetImageByID" => poster,
            "SetPreferredImageForEntity" => Set((IImage)arguments[2]!),
            _ => null,
        });
        var metadata = Fake.Of<IMetadataService>((method, _) => method switch
        {
            "GetShokoSeriesByID" => series,
            "GetEpisodeCrossReferencesForSeries" => Array.Empty<IMetadataEpisodeCrossReference>(),
            "GetMovieCrossReferencesForSeries" => Array.Empty<IMetadataMovieCrossReference>(),
            _ => null,
        });
        var configuration = new ConfigurationProvider<SeasonPostersConfiguration>(Fake.Of<IConfigurationService>((method, _) => method == "Load" ? new SeasonPostersConfiguration() : null));
        var library = new ShokoLibrary(metadata, Fake.Of<IShokoGroupManager>((method, _) => method switch
        {
            "GetAllGroups" => check?.Broken == true ? throw new InvalidOperationException() : new[] { group },
            "GetGroupByID" => group,
            _ => null,
        }), images, configuration);
        var fingerprints = new FingerprintService(images, null!, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "fingerprints.json"), NullLogger<FingerprintService>.Instance);
        var jellyfin = new JellyfinShowPosters(null!, images, store, configuration, NullLogger<JellyfinShowPosters>.Instance);
        var lifetime = Fake.Of<IHostApplicationLifetime>((_, _) => stopping);
        return new PosterService(library, images, store, jellyfin, fingerprints, configuration, NullLogger<PosterService>.Instance, lifetime);

        object? Set(IImage image)
        {
            preferred = image;
            return null;
        }
    }
}
