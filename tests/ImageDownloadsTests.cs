using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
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
using static Shoko.SeasonPosters.Tests.FingerprintServiceTests;

namespace Shoko.SeasonPosters.Tests;

public sealed class ImageDownloadsTests : IDisposable
{
    private static readonly HttpRequestException _gone = new("404 (Not Found)", null, HttpStatusCode.NotFound);
    private static readonly HttpRequestException _noNetwork = new("Name or service not known");

    private readonly string _folder = Directory.CreateTempSubdirectory("season-posters").FullName;

    public ImageDownloadsTests() => ImageDownloads.ForgetFailures();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task OnePosterThatIsGoneDoesNotStopTheRest()
    {
        var shoko = new FakeShoko(20, (id, _) => id == FakeShoko.Id(3) ? throw _gone : Task.FromResult(true));

        var result = await Posters(shoko).ApplyAsync(null, CancellationToken.None);

        Assert.Equal((19, 1), (result.Changed, result.Failed));
        Assert.DoesNotContain(3, shoko.Preferred.Keys);
        Assert.All(shoko.Asked.Values, times => Assert.Equal(1, times));
    }

    [Fact]
    public async Task OneLogoThatIsGoneDoesNotStopTheRest()
    {
        var shoko = new FakeShoko(20, (id, _) => id == FakeShoko.Id(3) ? throw _gone : Task.FromResult(true));

        var result = await Logos(shoko).ApplyAsync(CancellationToken.None);

        Assert.Equal(new LogoResult(19, 1, 0), result);
    }

    [Fact]
    public async Task ManyPostersThatAreGoneDoNotCountAsTheSourceBeingDown()
    {
        var shoko = new FakeShoko(60, (id, _) => id != FakeShoko.Id(60) ? throw _gone : Task.FromResult(true));

        var result = await Posters(shoko).ApplyAsync(null, CancellationToken.None);

        Assert.Equal((1, 59), (result.Changed, result.Failed));
    }

    [Fact]
    public async Task ApplySoonGivesUpOnASourceThatIsDownAndTheNextOneTriesAgain()
    {
        var down = true;
        var shoko = new FakeShoko(200, async (_, source) =>
        {
            await Task.Yield();
            return down && source == MetadataSource.TMDB ? throw _noNetwork : true;
        });
        var posters = Posters(shoko);

        var first = await posters.ApplyAsync(null, CancellationToken.None);
        var asked = shoko.Asked.Keys.Count(id => shoko.Source(id) == MetadataSource.TMDB);
        down = false;
        var second = await posters.ApplyAsync(null, CancellationToken.None);

        Assert.Equal((100, 100), (first.Changed, first.Failed));
        Assert.InRange(asked, ImageDownloads.FailuresBeforeGivingUp, ImageDownloads.FailuresBeforeGivingUp + ImageDownloads.TmdbParallelism);
        Assert.Equal((100, 0), (second.Changed, second.Failed));
    }

    [Fact]
    public async Task LogosSoonGiveUpOnASourceThatIsDown()
    {
        var shoko = new FakeShoko(200, (_, _) => throw new TaskCanceledException("The request timed out."));

        Assert.Equal(new LogoResult(0, 200, 0), await Logos(shoko).ApplyAsync(CancellationToken.None));
        Assert.Equal(2 * ImageDownloads.FailuresBeforeGivingUp, shoko.Asked.Count);
    }

    [Fact]
    public async Task PostersThatAlwaysFailDoNotKeepTheOthersFromBeingSet()
    {
        var shoko = new FakeShoko(100, FirstTenOfTmdbAlwaysFail);
        var posters = Posters(shoko);

        await posters.ApplyAsync(null, CancellationToken.None);
        Assert.InRange(shoko.Preferred.Count, 50, 89);

        for (var run = 0; run < 3; run++)
            await posters.ApplyAsync(null, CancellationToken.None);
        Assert.Equal(90, shoko.Preferred.Count);
    }

    [Fact]
    public async Task LogosThatAlwaysFailDoNotKeepTheOthersFromBeingSet()
    {
        var shoko = new FakeShoko(100, FirstTenOfTmdbAlwaysFail);
        var logos = Logos(shoko);

        Assert.Equal(new LogoResult(50, 50, 0), await logos.ApplyAsync(CancellationToken.None));

        for (var run = 0; run < 3; run++)
            await logos.ApplyAsync(CancellationToken.None);
        Assert.Equal(90, shoko.Preferred.Count);
        Assert.Equal(new LogoResult(0, 10, 90), await logos.ApplyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ADiskErrorDoesNotCountAsTheSourceBeingDown()
    {
        var shoko = new FakeShoko(60, (id, _) => id != FakeShoko.Id(60) ? throw new IOException("Permission denied") : Task.FromResult(true));

        var result = await Posters(shoko).ApplyAsync(null, CancellationToken.None);

        Assert.Equal((1, 59), (result.Changed, result.Failed));
        Assert.Equal(60, shoko.Asked.Count);
    }

    [Fact]
    public async Task TmdbPostersDownloadSeveralAtOnceAndOthersFewer()
    {
        var shoko = new FakeShoko(100, async (_, _) =>
        {
            await Task.Delay(20);
            return true;
        });
        var progress = new Reports();

        await Posters(shoko).ApplyAsync(null, CancellationToken.None, progress);

        Assert.InRange(shoko.Most[MetadataSource.TMDB], 2, ImageDownloads.TmdbParallelism);
        Assert.InRange(shoko.Most[MetadataSource.AniDB], 1, ImageDownloads.Parallelism);
        Assert.InRange(progress.Values.Count(value => value is > 60 and < 80), 50, 100);
        Assert.Equal(progress.Values.Order(), progress.Values);
        Assert.Equal(100, progress.Values[^1]);
    }

    [Fact]
    public async Task CancellingStopsTheDownloads()
    {
        using var cancel = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var shoko = new FakeShoko(200, async (_, _) =>
        {
            await Task.Yield();
            var number = Interlocked.Increment(ref started);
            if (number == 50)
            {
                await cancel.CancelAsync();
                cancelled.SetResult();
            }
            else if (number > 50)
            {
                await cancelled.Task;
            }

            return true;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Posters(shoko).ApplyAsync(null, cancel.Token));

        Assert.InRange(shoko.Asked.Count, 50, 50 + ImageDownloads.TmdbParallelism + ImageDownloads.Parallelism);
        Assert.Empty(shoko.Preferred);
    }

    [Fact]
    public async Task ShowPosterThatIsGoneIsAskedForOnceInAnApplyThatAlsoUploadsToJellyfin()
    {
        var shoko = new FakeShoko(3, (id, _) => id == FakeShoko.Id(3) ? throw _noNetwork : Task.FromResult(true));
        shoko.Settings.JellyfinUrl = "http://jellyfin.example";
        shoko.Settings.JellyfinApiKey = "key";
        var posters = Posters(shoko);
        await posters.UpdateShowAsync(ShokoLibrary.GroupKey(1), settings => settings.PinnedShowPosterImageId = FakeShoko.Id(3), CancellationToken.None);

        var result = await posters.ApplyAsync(null, CancellationToken.None);

        Assert.Equal(new ApplyResult(2, 1, 0, 1, 1), result);
        Assert.Equal(1, shoko.Asked[FakeShoko.Id(3)]);
    }

    private static async Task<bool> FirstTenOfTmdbAlwaysFail(Guid id, MetadataSource source)
    {
        await Task.Yield();
        return source == MetadataSource.TMDB && Enumerable.Range(1, 20).Any(number => FakeShoko.Id(number) == id)
            ? throw new HttpRequestException("500 (Internal Server Error)", null, HttpStatusCode.InternalServerError)
            : true;
    }

    private PosterService Posters(FakeShoko shoko)
    {
        var services = new ServiceCollection().AddSingleton(new JellyfinClient(new HttpClient(new OneJellyfinShow()))).BuildServiceProvider();
        var store = new StateStore(Path.Combine(_folder, "state.json"));
        return new PosterService(
            new ShokoLibrary(shoko.Metadata, shoko.Groups, shoko.Images, shoko.Configuration),
            shoko.Images,
            store,
            new JellyfinShowPosters(services.GetRequiredService<IServiceScopeFactory>(), shoko.Images, store, shoko.Configuration, NullLogger<JellyfinShowPosters>.Instance),
            new FingerprintService(shoko.Images, new NoThumbnails(), Path.Combine(_folder, "fingerprints.json"), NullLogger<FingerprintService>.Instance),
            shoko.Configuration,
            NullLogger<PosterService>.Instance);
    }

    private LogoService Logos(FakeShoko shoko)
        => new(shoko.Metadata, shoko.Images, new StateStore(Path.Combine(_folder, "state.json")), shoko.Configuration, NullLogger<LogoService>.Instance);

    /// <summary>
    /// A library where each series is alone in its group and has one image, which serves as its poster and its logo.
    /// Half the images come from TMDB and half from AniDB.
    /// </summary>
    private sealed class FakeShoko
    {
        private readonly ConcurrentDictionary<Guid, bool> _onDisk = new();
        private readonly ConcurrentDictionary<MetadataSource, int> _now = new();
        private readonly Dictionary<Guid, IImage> _images;

        public FakeShoko(int count, Func<Guid, MetadataSource, Task<bool>> download)
        {
            var numbers = Enumerable.Range(1, count).ToArray();
            _images = numbers.ToDictionary(Id, number => Image(Id(number), number % 2 == 0 ? MetadataSource.TMDB : MetadataSource.AniDB));
            var series = numbers.ToDictionary(number => number, Series);
            Images = Fake.Of<IImageManager>((method, arguments) => method switch
            {
                "GetImageByID" => _images.GetValueOrDefault((Guid)arguments[0]!),
                "GetTemplateUrlForSource" => Equals(arguments[0], MetadataSource.TMDB) ? "https://image.tmdb.org/t/p/original/{0}" : "https://anidb.example/{0}",
                "DownloadImage" => DownloadAsync((IImage)arguments[0]!, download),
                "SetPreferredImageForEntity" => SetPreferred(((IShokoSeries)arguments[0]!).LocalID, ((IImage)arguments[2]!).ID),
                _ => throw new NotSupportedException(method),
            });
            Metadata = Fake.Of<IMetadataService>((method, arguments) => method switch
            {
                "GetShokoSeriesByID" => series[(int)arguments[0]!],
                "GetAllShokoSeries" => series.Values.ToArray(),
                "GetEpisodeCrossReferencesForSeries" => Array.Empty<IMetadataEpisodeCrossReference>(),
                "GetMovieCrossReferencesForSeries" => Array.Empty<IMetadataMovieCrossReference>(),
                _ => throw new NotSupportedException(method),
            });
            var groups = numbers.Select(number => Fake.Of<IShokoGroup>((method, _) => method switch
            {
                "get_LocalID" or "get_MainSeriesID" => number,
                "get_Title" => $"Group {number}",
                "get_Groups" => Array.Empty<IShokoGroup>(),
                "get_Series" => new[] { series[number] },
                _ => throw new NotSupportedException(method),
            })).ToArray();
            Groups = Fake.Of<IShokoGroupManager>((method, _) => method == "GetAllGroups" ? groups : throw new NotSupportedException(method));
            Configuration = new ConfigurationProvider<SeasonPostersConfiguration>(Fake.Of<IConfigurationService>((method, _) => method == "Load" ? Settings : null));
        }

        public SeasonPostersConfiguration Settings { get; } = new();

        public IImageManager Images { get; }

        public IMetadataService Metadata { get; }

        public IShokoGroupManager Groups { get; }

        public ConfigurationProvider<SeasonPostersConfiguration> Configuration { get; }

        /// <summary>The image made preferred, per series.</summary>
        public Dictionary<int, Guid> Preferred { get; } = [];

        /// <summary>How many times each image was asked for.</summary>
        public ConcurrentDictionary<Guid, int> Asked { get; } = new();

        /// <summary>The most downloads each source had at once.</summary>
        public ConcurrentDictionary<MetadataSource, int> Most { get; } = new();

        public static Guid Id(int number) => new(number, 0, 0, new byte[8]);

        public MetadataSource Source(Guid id) => _images[id].Source;

        private async Task<bool> DownloadAsync(IImage image, Func<Guid, MetadataSource, Task<bool>> download)
        {
            Asked.AddOrUpdate(image.ID, 1, (_, times) => times + 1);
            var now = _now.AddOrUpdate(image.Source, 1, (_, count) => count + 1);
            Most.AddOrUpdate(image.Source, now, (_, most) => Math.Max(most, now));
            try
            {
                return _onDisk[image.ID] = await download(image.ID, image.Source);
            }
            finally
            {
                _now.AddOrUpdate(image.Source, 0, (_, count) => count - 1);
            }
        }

        private object? SetPreferred(int seriesId, Guid imageId)
        {
            Preferred[seriesId] = imageId;
            return null;
        }

        private IImage Image(Guid id, MetadataSource source)
            => Fake.Of<IImage>((method, _) => method switch
            {
                "get_ID" or "get_PrimaryID" => id,
                "get_LanguageCode" => "en",
                "get_Width" => 1000,
                "get_Height" => 1500,
                "get_Rating" => 5.0,
                "get_RatingVotes" => 5,
                "get_IsAvailable" => _onDisk.ContainsKey(id),
                "get_Source" => source,
                "get_ResourceID" => $"{id:N}.jpg",
                _ => throw new NotSupportedException(method),
            });

        private IShokoSeries Series(int number)
        {
            var image = _images[Id(number)];
            var anidb = Fake.Of<IAnidbAnime>((method, _) => method == "GetImages" ? new[] { image } : throw new NotSupportedException(method));
            return Fake.Of<IShokoSeries>((method, arguments) => method switch
            {
                "get_LocalID" or "get_AnidbAnimeID" => number,
                "get_Title" => $"Series {number}",
                "get_AirDate" => new PartialDateOnly(2000, 1, 1),
                "get_Type" => AnimeType.TV,
                "get_LinkedSeasons" => Array.Empty<ISeason>(),
                "get_LinkedSeries" => Array.Empty<ISeries>(),
                "get_AnidbAnime" => anidb,
                "get_LocalEpisodeCounts" => new EpisodeCounts { Episodes = 12 },
                "GetImages" => ((ImageFilteringOptions)arguments[0]!).IsPreferred == true
                    ? Preferred.TryGetValue(number, out var preferred) ? new[] { _images[preferred] } : []
                    : new[] { image },
                _ => throw new NotSupportedException(method),
            });
        }
    }

    /// <summary>A Jellyfin with only the show of group 1.</summary>
    private sealed class OneJellyfinShow : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"Items":[{"Id":"a","ProviderIds":{"Shoko Group":"1"}}],"TotalRecordCount":1}""") });
    }

    private sealed class NoThumbnails : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Reports : IProgress<decimal>
    {
        public List<decimal> Values { get; } = [];

        public void Report(decimal value) => Values.Add(value);
    }
}
