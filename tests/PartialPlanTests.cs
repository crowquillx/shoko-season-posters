using System.Collections.Concurrent;
using System.Text.Json;
using ImageMagick;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.CrossReferences;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Library;
using Shoko.SeasonPosters.Planning;
using static Shoko.SeasonPosters.Tests.FingerprintServiceTests;

namespace Shoko.SeasonPosters.Tests;

/// <summary>
/// A change on the review page plans only its own group again. These check that the result is what reading the whole
/// library would have given, and that the whole library is read whenever the group alone is not enough.
/// </summary>
public sealed class PartialPlanTests : IDisposable
{
    private const string Plain = "group:1";
    private const string Standalone = "series:21";
    private const string Silo = "silo-group:2";

    private readonly string _folder = Directory.CreateTempSubdirectory("season-posters").FullName;
    private readonly FakeShoko _shoko = new();
    private readonly PosterService _posters;

    public PartialPlanTests() => _posters = _shoko.Service(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Every kind of poster choice, for a plain group, a standalone series and a series of a sub-group.</summary>
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(31)]
    public async Task ChoosingAPosterGivesTheSamePlanAsAFullScan(int seriesId)
    {
        await _posters.ScanAsync(CancellationToken.None);
        var alternatives = _posters.Latest!.Shows.SelectMany(show => show.Series).First(series => series.SeriesId == seriesId).Alternatives;

        foreach (var poster in alternatives)
            await AssertPartialAsync(() => _posters.PinAsync(seriesId, poster.ImageId, CancellationToken.None));
        await AssertPartialAsync(() => _posters.UnpinAsync(seriesId, CancellationToken.None));
        await AssertPartialAsync(() => _posters.PinUploadAsync(seriesId, Stream.Null, "image/jpeg", CancellationToken.None));
        await AssertPartialAsync(() => _posters.UnpinAsync(seriesId, CancellationToken.None));
    }

    [Theory]
    [InlineData(Plain)]
    [InlineData(Standalone)]
    [InlineData(Silo)]
    public async Task ChangingAShowSettingGivesTheSamePlanAsAFullScan(string showKey)
    {
        await _posters.ScanAsync(CancellationToken.None);
        var poster = Show(showKey).ShowPosterAlternatives[^1].ImageId;
        var changes = new List<Action<ShowSettings>>();
        foreach (var value in Enum.GetValues<SplitSeasonPolicy>())
            changes.Add(settings => settings.SplitPolicy = value);
        foreach (var value in Enum.GetValues<ShowPosterMode>())
            changes.Add(settings => settings.ShowMode = value);
        changes.Add(settings => settings.ShowMode = null);
        foreach (var value in Enum.GetValues<ShowPosterText>())
            changes.Add(settings => settings.ShowText = value);
        foreach (var value in Enum.GetValues<SpecialsPosterMode>().Reverse())
            changes.Add(settings => settings.SpecialsMode = value);
        changes.Add(settings => settings.PinnedShowPosterImageId = poster);
        changes.Add(settings => settings.PinnedShowPosterImageId = null);
        changes.Add(settings => settings.PinnedSpecialsPosterImageId = poster);
        changes.Add(settings => settings.PinnedSpecialsPosterImageId = null);

        var seen = new HashSet<string>();
        foreach (var change in changes)
        {
            await AssertPartialAsync(() => _posters.UpdateShowAsync(showKey, change, CancellationToken.None));
            seen.Add(Json(Show(showKey)));
        }

        Assert.True(seen.Count > 5, $"Only {seen.Count} different plans, so the settings were hardly tested.");
        await AssertPartialAsync(() => _posters.UploadShowPosterAsync(showKey, Stream.Null, "image/jpeg", CancellationToken.None));
        await AssertPartialAsync(() => _posters.UploadSpecialsPosterAsync(showKey, Stream.Null, "image/jpeg", CancellationToken.None));
    }

    [Fact]
    public async Task ChoosingAStandaloneSeriesPosterAlsoUpdatesTheSiloShowThatUsesIt()
    {
        await _posters.ScanAsync(CancellationToken.None);

        // What the Silo show has for itself is given to one of its series, so it has to find something else.
        var taken = Show(Silo).JellyfinPosterImageId!.Value;
        await AssertPartialAsync(() => _posters.PinAsync(21, taken, CancellationToken.None));

        Assert.Equal(taken, Show(Standalone).Series[0].ImageId);
        Assert.Equal(taken, Show(Silo).Series.Single(series => series.SeriesId == 21).ImageId);
        Assert.NotEqual(taken, Show(Silo).JellyfinPosterImageId);
    }

    [Fact]
    public async Task LookalikesOfANewChoiceAreAvoidedElsewhereInTheShow()
    {
        await _posters.ScanAsync(CancellationToken.None);
        var before = Show(Plain).Series.Single(series => series.SeriesId == 12).ImageId;

        // The first season's third poster is the same picture as the second season's best one.
        await AssertPartialAsync(() => _posters.PinAsync(11, _shoko.Image("a-season1-2"), CancellationToken.None));

        Assert.Equal(_shoko.Image("a-season2-0"), before);
        Assert.NotEqual(before, Show(Plain).Series.Single(series => series.SeriesId == 12).ImageId);
    }

    [Fact]
    public async Task OtherShowsAndTheTimeOfTheLastFullScanStay()
    {
        var before = await _posters.ScanAsync(CancellationToken.None);

        await _posters.PinAsync(21, _shoko.Image("b-season1-1"), CancellationToken.None);

        var after = _posters.Latest!;
        Assert.Equal(before.CreatedAt, after.CreatedAt);
        Assert.Equal(before.Shows.Select(show => show.Key), after.Shows.Select(show => show.Key));
        Assert.Equal([Plain, "group:3", "group:4"], after.Shows.Where((show, index) => ReferenceEquals(show, before.Shows[index])).Select(show => show.Key));
    }

    [Fact]
    public async Task ComparisonsOfOtherShowsAreKeptForTheNextFullScan()
    {
        await _posters.ScanAsync(CancellationToken.None);
        var kept = _posters.ComparisonsKept;

        await _posters.PinAsync(41, _shoko.Image("d-season1-1"), CancellationToken.None);

        Assert.True(kept > 0);
        Assert.Equal(kept, _posters.ComparisonsKept);
    }

    [Fact]
    public async Task AChoiceWhileTheFirstPlanIsStillCheckedIsPlannedIntoTheFinishedOne()
    {
        var early = await _posters.GetEarlyPlanAsync(CancellationToken.None);
        Assert.True(early.IsUnfinished);

        await _posters.PinAsync(11, _shoko.Image("a-season1-2"), CancellationToken.None);

        Assert.False(_posters.Latest!.IsUnfinished);
        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task FirstChoiceBeforeAnyScanReadsTheWholeLibrary()
    {
        await _posters.PinAsync(11, _shoko.Image("a-season1-1"), CancellationToken.None);

        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task TwoChoicesAtOnceAreBothPlanned()
    {
        await _posters.ScanAsync(CancellationToken.None);
        _shoko.FullReads = 0;

        await Task.WhenAll(
            Task.Run(() => _posters.PinAsync(11, _shoko.Image("a-season1-1"), CancellationToken.None)),
            Task.Run(() => _posters.PinAsync(21, _shoko.Image("b-season1-1"), CancellationToken.None)),
            Task.Run(() => _posters.PinAsync(12, _shoko.Image("a-season2-2"), CancellationToken.None)));

        await AssertCurrentAsync(fullScans: 0);
    }

    [Fact]
    public async Task ChoiceWhosePlanningWasCancelledIsPlannedWithTheNextOne()
    {
        await _posters.ScanAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        _shoko.OnRead = cancel.Cancel;

        // The season's posters have not been compared with this one yet, so planning it reads its picture.
        var unseen = _shoko.AddImage("unseen");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _posters.PinAsync(11, unseen, cancel.Token));
        Assert.NotEqual(unseen, Show(Plain).Series.Single(series => series.SeriesId == 11).ImageId);

        _shoko.OnRead = null;
        _shoko.FullReads = 0;
        await _posters.PinAsync(41, _shoko.Image("d-season1-1"), CancellationToken.None);

        Assert.Equal(unseen, Show(Plain).Series.Single(series => series.SeriesId == 11).ImageId);
        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task ChoiceAfterAFailedApplyReadsTheWholeLibrary()
    {
        await _posters.ScanAsync(CancellationToken.None);
        var stored = 0;
        _shoko.OnStore = () =>
        {
            if (++stored == 3)
                throw new HttpRequestException("gone");
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => _posters.ApplyAsync(null, CancellationToken.None));
        _shoko.OnStore = null;
        _shoko.FullReads = 0;

        await _posters.PinAsync(41, _shoko.Image("d-season1-1"), CancellationToken.None);

        await AssertCurrentAsync(fullScans: 1);
    }

    [Theory]
    [InlineData(21, 1, 11)] // Into a group with other series.
    [InlineData(21, 1, 22)] // The group it left.
    [InlineData(11, 4, 11)]
    [InlineData(31, 2, 21)] // The only series of a sub-group, which stays as an empty group.
    [InlineData(11, 9, 11)] // Into a new group.
    public async Task ChoiceAfterASeriesMovedReadsTheWholeLibrary(int moved, int toGroup, int seriesId)
    {
        await _posters.ScanAsync(CancellationToken.None);
        _shoko.Move(moved, toGroup);
        _shoko.FullReads = 0;

        await _posters.UnpinAsync(seriesId, CancellationToken.None);

        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task ChoiceAfterAGroupLostItsSubGroupReadsTheWholeLibrary()
    {
        await _posters.ScanAsync(CancellationToken.None);
        _shoko.Parents.Remove(3);
        _shoko.FullReads = 0;

        await _posters.UnpinAsync(21, CancellationToken.None);

        Assert.Contains(_posters.Latest!.Shows, show => show.Key == "group:2");
        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task ChoiceAfterTheSettingsChangedReadsTheWholeLibrary()
    {
        await _posters.ScanAsync(CancellationToken.None);
        _shoko.Settings.ShowPoster = ShowPosterMode.SameAsMainSeason;
        _shoko.FullReads = 0;

        await _posters.UnpinAsync(21, CancellationToken.None);

        await AssertCurrentAsync(fullScans: 1);
    }

    [Fact]
    public async Task UnknownSeriesOrShowReadsTheWholeLibrary()
    {
        await _posters.ScanAsync(CancellationToken.None);
        _shoko.FullReads = 0;

        Assert.False(await _posters.PinAsync(999, _shoko.Image("a-season1-1"), CancellationToken.None));
        await _posters.UpdateShowAsync("group:999", settings => settings.ShowMode = ShowPosterMode.SameAsMainSeason, CancellationToken.None);

        await AssertCurrentAsync(fullScans: 2);
    }

    private ShowPlan Show(string key) => _posters.Latest!.Shows.Single(show => show.Key == key);

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private async Task AssertPartialAsync(Func<Task> change)
    {
        _shoko.FullReads = 0;
        await change();
        await AssertCurrentAsync(fullScans: 0);
    }

    /// <summary>Checks how often the whole library was read, and that reading it once more changes nothing.</summary>
    private async Task AssertCurrentAsync(int fullScans)
    {
        Assert.Equal(fullScans, _shoko.FullReads);
        var latest = _posters.Latest!;
        var full = await _posters.ScanAsync(CancellationToken.None);
        Assert.NotSame(latest, full);
        Assert.Equal(full.Shows.Select(Json), latest.Shows.Select(Json));
    }

    /// <summary>
    /// A small library. Group 1 has three series, the last sharing its TMDB season with the second. Group 2 has two
    /// series of its own and sub-group 3 with one. Group 4 has one series.
    /// </summary>
    private sealed class FakeShoko : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, Guid> _ids = [];
        private readonly Dictionary<Guid, (string Name, IImage Image)> _images = [];
        private readonly ConcurrentDictionary<Guid, bool> _onDisk = [];
        private readonly Dictionary<int, Guid> _preferred = [];
        private readonly Dictionary<int, IShokoSeries> _series = [];
        private readonly Dictionary<int, int> _groupOf = new() { [11] = 1, [12] = 1, [13] = 1, [21] = 2, [22] = 2, [31] = 3, [41] = 4 };
        private readonly Dictionary<int, (string Show, int Season)> _links = new()
        {
            [11] = ("a", 1), [12] = ("a", 2), [13] = ("a", 2), [21] = ("b", 1), [22] = ("b", 2), [31] = ("c", 1), [41] = ("d", 1),
        };

        /// <summary>Posters that are the same picture as another one.</summary>
        private readonly Dictionary<string, string> _copies = new()
        {
            ["a-season1-2"] = "a-season2-0",
            ["a-show-0"] = "a-season1-0",
            ["b-season2-0"] = "b-season1-0",
            ["b-show-0"] = "b-season2-1",
        };

        public Dictionary<int, int> Parents { get; } = new() { [3] = 2 };

        public SeasonPostersConfiguration Settings { get; } = new();

        /// <summary>How many times the whole library was read.</summary>
        public int FullReads { get; set; }

        /// <summary>Called when a picture is read to be fingerprinted.</summary>
        public Action? OnRead { get; set; }

        /// <summary>Called when a poster is made preferred.</summary>
        public Action? OnStore { get; set; }

        public Guid Image(string name) => _ids[name];

        public void Move(int seriesId, int groupId) => _groupOf[seriesId] = groupId;

        public PosterService Service(string folder)
        {
            foreach (var id in _groupOf.Keys)
                _series[id] = Series(id);

            var images = Fake.Of<IImageManager>((method, arguments) => method switch
            {
                "GetImageByID" => _images.TryGetValue((Guid)arguments[0]!, out var found) ? found.Image : null,
                "GetTemplateUrlForSource" => "https://image.tmdb.org/t/p/original/{0}",
                "UploadImage" => _images[AddImage($"upload-{_images.Count}", onDisk: true)].Image,
                "DownloadImage" => Task.FromResult(_onDisk.TryAdd(((IImage)arguments[0]!).ID, true)),
                "SetPreferredImageForEntity" => SetPreferred(((IShokoSeries)arguments[0]!).LocalID, ((IImage)arguments[2]!).ID),
                _ => throw new NotSupportedException(method),
            });
            var metadata = Fake.Of<IMetadataService>((method, arguments) => method switch
            {
                "GetShokoSeriesByID" => _series.GetValueOrDefault((int)arguments[0]!),
                "GetEpisodeCrossReferencesForSeries" => Enumerable.Range(1, 12).Select(number => Link((int)arguments[0]!, number)).ToArray(),
                "GetMovieCrossReferencesForSeries" => Array.Empty<IMetadataMovieCrossReference>(),
                _ => throw new NotSupportedException(method),
            });
            var groups = Fake.Of<IShokoGroupManager>((method, arguments) => method switch
            {
                "GetAllGroups" => ReadAll(),
                "GetGroupByID" => Group((int)arguments[0]!),
                _ => throw new NotSupportedException(method),
            });
            var configuration = new ConfigurationProvider<SeasonPostersConfiguration>(Fake.Of<IConfigurationService>((method, _) => method switch
            {
                "Load" => Settings,
                _ => null,
            }));
            var store = new StateStore(Path.Combine(folder, "state.json"));
            return new PosterService(
                new ShokoLibrary(metadata, groups, images, configuration),
                images,
                store,
                new JellyfinShowPosters(null!, images, store, configuration, NullLogger<JellyfinShowPosters>.Instance),
                new FingerprintService(images, this, Path.Combine(folder, "fingerprints.json"), NullLogger<FingerprintService>.Instance),
                configuration,
                NullLogger<PosterService>.Instance);
        }

        public Guid AddImage(string name, bool onDisk = false)
        {
            if (_ids.TryGetValue(name, out var existing))
                return existing;

            var id = _ids[name] = new Guid(_ids.Count + 1, 0, 0, new byte[8]);
            if (onDisk)
                _onDisk.TryAdd(id, true);
            var ordering = name[^1] - '0';
            _images[id] = (name, Fake.Of<IImage>((method, _) => method switch
            {
                "get_ID" or "get_PrimaryID" => id,
                "get_LanguageCode" => ordering % 3 == 2 ? null : "en",
                "get_Width" => 1000,
                "get_Height" => 1500,
                "get_Rating" => 9.0 - ordering,
                "get_RatingVotes" => 5,
                "get_IsAvailable" => _onDisk.ContainsKey(id),
                "get_Source" => MetadataSource.TMDB,
                "get_ResourceID" => name,
                "GetStream" => Read(name),
                _ => throw new NotSupportedException(method),
            }));
            return id;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(Read(request.RequestUri!.Segments[^1]));
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }

        private MemoryStream Read(string name)
        {
            OnRead?.Invoke();
            return new MemoryStream(Picture(name));
        }

        private byte[] Picture(string name)
        {
            var seed = 17;
            foreach (var letter in _copies.GetValueOrDefault(name, name))
                seed = unchecked((seed * 31) + letter);
            var random = new Random(seed);
            using var image = new MagickImage(MagickColors.Gray, 4, 6);
            using (var pixels = image.GetPixels())
            {
                for (var y = 0; y < 6; y++)
                {
                    for (var x = 0; x < 4; x++)
                    {
                        var shade = (byte)random.Next(256);
                        pixels.SetPixel(x, y, [shade, shade, shade]);
                    }
                }
            }

            image.Sample(120, 180);
            return image.ToByteArray(MagickFormat.Png);
        }

        private IImageCrossReference SetPreferred(int seriesId, Guid imageId)
        {
            OnStore?.Invoke();
            _preferred[seriesId] = imageId;
            return null!;
        }

        private IShokoGroup[] ReadAll()
        {
            FullReads++;
            return _groupOf.Values.Concat(Parents.Keys).Concat([1, 2, 3, 4]).Distinct().Order().Select(Group).ToArray();
        }

        private IShokoGroup Group(int id)
            => Fake.Of<IShokoGroup>((method, _) => method switch
            {
                "get_LocalID" => id,
                "get_Title" => $"Group {id}",
                "get_MainSeriesID" => _groupOf.Where(pair => pair.Value == id).Select(pair => pair.Key).DefaultIfEmpty().Min(),
                "get_Groups" => Parents.Where(pair => pair.Value == id).Select(pair => Group(pair.Key)).ToArray(),
                "get_Series" => _groupOf.Where(pair => pair.Value == id).Select(pair => _series[pair.Key]).ToArray(),
                _ => throw new NotSupportedException(method),
            });

        private IShokoSeries Series(int id)
        {
            var (show, seasonNumber) = _links[id];
            var anidb = WithImages<IAnidbAnime>($"anidb{id}", 1, (method, _) => throw new NotSupportedException(method));
            var season = Season(show, seasonNumber);
            var linked = WithImages<ISeries>($"{show}-show", 4, (method, _) => method switch
            {
                "get_ID" => ShowId(show),
                "get_Seasons" => new[] { Season(show, 0), season },
                _ => throw new NotSupportedException(method),
            });
            return Fake.Of<IShokoSeries>((method, _) => method switch
            {
                "get_LocalID" or "get_AnidbAnimeID" => id,
                "get_ParentGroupID" => _groupOf[id],
                "get_Title" => $"Series {id}",
                "get_AirDate" => new PartialDateOnly(2000 + id, 1, 1),
                "get_Type" => AnimeType.TV,
                "get_LinkedSeasons" => new[] { season },
                "get_LinkedSeries" => new[] { linked },
                "get_AnidbAnime" => anidb,
                "get_LocalEpisodeCounts" => new EpisodeCounts { Episodes = 12, Specials = id % 2 },
                "GetImages" => _preferred.TryGetValue(id, out var preferred) ? new[] { _images[preferred].Image } : [],
                _ => throw new NotSupportedException(method),
            });
        }

        private ISeason Season(string show, int number)
            => WithImages<ISeason>($"{show}-season{number}", 4, (method, _) => method switch
            {
                "get_ID" => SeasonId(show, number),
                "get_SeriesID" => ShowId(show),
                "get_SeasonNumber" => number,
                _ => throw new NotSupportedException(method),
            });

        private T WithImages<T>(string name, int count, Func<string, object?[], object?> answer)
            where T : class
        {
            var images = Enumerable.Range(0, count).Select(index => _images[AddImage($"{name}-{index}")].Image).ToArray();
            return Fake.Of<T>((method, arguments) => method == "GetImages" ? images : answer(method, arguments));
        }

        private IMetadataEpisodeCrossReference Link(int seriesId, int number)
            => Fake.Of<IMetadataEpisodeCrossReference>((method, _) => method switch
            {
                "get_SeasonID" => SeasonId(_links[seriesId].Show, _links[seriesId].Season),
                "get_AnidbEpisodeID" => (seriesId * 100) + number,
                "get_ShokoEpisode" => null,
                _ => throw new NotSupportedException(method),
            });

        private static MetadataGuid SeasonId(string show, int number) => new(MetadataSource.TMDB, MetadataEntityType.Season, $"{show}{number}");

        private static MetadataGuid ShowId(string show) => new(MetadataSource.TMDB, MetadataEntityType.Series, show);
    }
}
