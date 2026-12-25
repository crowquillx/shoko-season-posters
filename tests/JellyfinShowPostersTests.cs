using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Tests;

public sealed class JellyfinShowPostersTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("season-posters").FullName;
    private readonly FakeJellyfin _jellyfin = new();
    private readonly WarningCounter _log = new();
    private readonly StateStore _store;
    private readonly JellyfinShowPosters _posters;
    private readonly HttpClient _http;

    public JellyfinShowPostersTests()
    {
        _http = new HttpClient(_jellyfin) { Timeout = TimeSpan.FromSeconds(1) };
        _store = new StateStore(Path.Combine(_folder, "state.json"));
        var image = FingerprintServiceTests.Fake.Of<IImage>((method, _) => method switch
        {
            "get_IsAvailable" => true,
            "get_ContentType" => "image/jpeg",
            "GetStream" => new MemoryStream([1, 2, 3]),
            _ => throw new NotSupportedException(method),
        });
        var images = FingerprintServiceTests.Fake.Of<IImageManager>((method, _) => method == "GetImageByID" ? image : throw new NotSupportedException(method));
        var settings = new SeasonPostersConfiguration { JellyfinUrl = "http://jf", JellyfinApiKey = "key" };
        var configuration = FingerprintServiceTests.Fake.Of<IConfigurationService>((method, _) => method == "Load" ? settings : null);
        var services = new ServiceCollection().AddTransient(_ => new JellyfinClient(_http)).BuildServiceProvider();
        _posters = new JellyfinShowPosters(
            services.GetRequiredService<IServiceScopeFactory>(), images, _store, new ConfigurationProvider<SeasonPostersConfiguration>(configuration), _log);
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task ACheckReadsManyPostersPerRequest()
    {
        Record(250);

        Assert.Equal((0, 0), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.Equal(3, _jellyfin.Requests.Count);
        Assert.All(_jellyfin.Requests, uri => Assert.InRange(uri.AbsoluteUri.Length, 1, 4096));
        Assert.Equal(250, Recorded);
    }

    [Fact]
    public async Task ACheckRestoresReplacedPostersAndForgetsDeletedItems()
    {
        Record(150);
        _jellyfin.Items[Id(3)].Tag = "replaced";
        _jellyfin.Items[Id(120)].Tag = null;
        _jellyfin.Items.Remove(Id(7));

        Assert.Equal((2, 0), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.Equal([Id(3), Id(120)], _jellyfin.Uploaded);
        Assert.Equal(149, Recorded);
        Assert.False(_store.Read(state => state.Uploads.ContainsKey("show7")));
        Assert.Equal((0, 0), await _posters.ReconcileAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, "{\"Items\":null}")]
    [InlineData(HttpStatusCode.OK, "{\"Items\":[],\"TotalRecordCount\":100}")]
    [InlineData(HttpStatusCode.OK, "{\"Items\":[{\"Id\":")]
    [InlineData(HttpStatusCode.OK, "<html>Please sign in</html>")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"Items\":[]}")]
    public async Task NothingIsForgottenWithoutACompleteReply(HttpStatusCode status, string body)
    {
        Record(150);
        _jellyfin.Answer = _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        Assert.Equal((0, 150), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.Equal(150, Recorded);
        Assert.Empty(_jellyfin.Uploaded);
    }

    [Fact]
    public async Task ABatchThatFailsDoesNotKeepTheOthersFromBeingChecked()
    {
        Record(250);
        _jellyfin.Items[Id(240)].Tag = "replaced";
        _jellyfin.Answer = _ => _jellyfin.Requests.Count == 1 ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        Assert.Equal((1, 0), await _posters.ReconcileAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnItemJellyfinCannotReturnOnlyKeepsItselfFromBeingChecked()
    {
        Record(250);
        _jellyfin.Items[Id(41)].Tag = "replaced";
        _jellyfin.Items[Id(43)].Tag = "replaced";
        _jellyfin.Items.Remove(Id(44));
        _jellyfin.Answer = request => request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains(Id(42), StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;

        Assert.Equal((2, 1), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.Equal([Id(41), Id(43)], _jellyfin.Uploaded);
        Assert.Equal(249, Recorded);
        Assert.True(_store.Read(state => state.Uploads.ContainsKey("show42")));
        Assert.Equal(1, _log.Warnings);
        Assert.InRange(_jellyfin.Requests.Count, 3, 25);
    }

    [Fact]
    public async Task PostersLeftUncheckedForManyBadItemsComeFirstInTheNextCheck()
    {
        Record(1500);
        var bad = Enumerable.Range(0, 15).Select(batch => Id((batch * 100) + 42)).ToArray();
        for (var batch = 0; batch < 15; batch++)
            _jellyfin.Items[Id((batch * 100) + 60)].Tag = "replaced";
        _jellyfin.Answer = request => request.Method == HttpMethod.Get && bad.Any(id => request.RequestUri!.Query.Contains(id, StringComparison.Ordinal))
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;

        await _posters.ReconcileAsync(CancellationToken.None);
        Assert.InRange(_jellyfin.Uploaded.Count, 5, 14);

        await _posters.ReconcileAsync(CancellationToken.None);
        await _posters.ReconcileAsync(CancellationToken.None);
        Assert.Equal(15, _jellyfin.Uploaded.Distinct().Count());
        Assert.Equal(1500, Recorded);
    }

    [Fact]
    public async Task ManyBadItemsAtTheStartDoNotKeepTheOthersFromEverBeingChecked()
    {
        RecordWithBadItems(250, [.. Enumerable.Range(0, 10)]);
        for (var item = 10; item < 250; item++)
            _jellyfin.Items[Id(item)].Tag = "replaced";

        for (var check = 0; check < 3; check++)
            await _posters.ReconcileAsync(CancellationToken.None);

        Assert.Equal(240, _jellyfin.Uploaded.Distinct().Count());
        Assert.Equal(250, Recorded);
    }

    [Fact]
    public async Task ACheckThatGotNoAnswerAtAllDoesNotStartTheNextOneInTheSamePlace()
    {
        // Every part the first check gets down to holds a bad item.
        int[] bad = [0, 1, 2, 3, 4, 6, 12, 25, 50];
        RecordWithBadItems(100, bad);
        foreach (var item in Enumerable.Range(0, 100).Except(bad))
            _jellyfin.Items[Id(item)].Tag = "replaced";

        await _posters.ReconcileAsync(CancellationToken.None);
        Assert.Empty(_jellyfin.Uploaded);

        for (var check = 0; check < 3; check++)
            await _posters.ReconcileAsync(CancellationToken.None);
        Assert.Equal(91, _jellyfin.Uploaded.Distinct().Count());
        Assert.Equal(100, Recorded);
    }

    [Fact]
    public async Task ACheckThatIsInterruptedKeepsThePlaceToStartFrom()
    {
        RecordWithBadItems(250, [.. Enumerable.Range(0, 10)]);
        await _posters.ReconcileAsync(CancellationToken.None);
        var answer = _jellyfin.Answer;

        _jellyfin.Answer = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        _jellyfin.Requests.Clear();
        await _posters.ReconcileAsync(CancellationToken.None);
        var interrupted = Assert.Single(_jellyfin.Requests);

        _jellyfin.Answer = answer;
        _jellyfin.Requests.Clear();
        await _posters.ReconcileAsync(CancellationToken.None);

        Assert.Equal(interrupted, _jellyfin.Requests.First());
        Assert.DoesNotContain(Id(0), interrupted.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABadItemInEachHalfOfTheFirstBatchDoesNotKeepOthersFromBeingChecked()
    {
        Record(200);
        _jellyfin.Answer = request => request.RequestUri!.Query.Contains(Id(0), StringComparison.Ordinal) || request.RequestUri.Query.Contains(Id(99), StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;

        Assert.Equal((0, 2), await _posters.ReconcileAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ACheckDoesNotAskForEveryItemAloneWhenJellyfinCanReturnNone()
    {
        Record(1000);
        _jellyfin.Answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        Assert.Equal((0, 1000), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.InRange(_jellyfin.Requests.Count, 10, 10 + (2 * JellyfinShowPosters.MostSplitsUnanswered));
        Assert.Equal(1000, Recorded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACheckStopsAtTheFirstUnansweredRequest(bool refused)
    {
        Record(250);
        _jellyfin.Refuses = refused;
        _jellyfin.Hangs = !refused;

        Assert.Equal((0, 250), await _posters.ReconcileAsync(CancellationToken.None));

        Assert.Single(_jellyfin.Requests);
        Assert.Equal(1, _log.Warnings);
        Assert.Equal(250, Recorded);
    }

    [Fact]
    public async Task ACheckStopsWhenJellyfinGoesAwayBetweenUploads()
    {
        Record(150);
        foreach (var item in _jellyfin.Items.Values)
            item.Tag = "replaced";
        _jellyfin.Answer = _ =>
        {
            _jellyfin.Refuses = _jellyfin.Uploaded.Count == 5;
            return null;
        };

        Assert.Equal((4, 146), await _posters.ReconcileAsync(CancellationToken.None));

        // One batch, five uploads of which four could be read back, and one try to see whether Jellyfin is still there.
        Assert.Equal(1 + 5 + 5 + 1, _jellyfin.Requests.Count);
        Assert.Equal(150, Recorded);
    }

    [Fact]
    public async Task AnUploadThatBreaksTheConnectionDoesNotStopTheRest()
    {
        Record(3);
        foreach (var item in _jellyfin.Items.Values)
            item.Tag = "replaced";
        _jellyfin.Answer = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains(Id(1), StringComparison.Ordinal)
            ? throw new HttpRequestException("broken pipe")
            : null;

        Assert.Equal((2, 1), await _posters.ReconcileAsync(CancellationToken.None));
        Assert.Equal([Id(0), Id(2)], _jellyfin.Uploaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadsAreForgottenInOneSave(bool apply)
    {
        Record(20);
        _jellyfin.Items.Clear();

        // The first save fails, so only what was removed before it is gone from memory.
        Directory.CreateDirectory(Path.Combine(_folder, "state.json.tmp"));
        await Assert.ThrowsAnyAsync<Exception>(() => apply
            ? _posters.SyncAsync(Enumerable.Range(0, 20).Select(index => Plan($"show{index}", index, index)).ToArray(), CancellationToken.None)
            : _posters.ReconcileAsync(CancellationToken.None));

        Assert.Equal(0, Recorded);
    }

    [Fact]
    public async Task ACheckLeavesEveryUploadInTheStateFile()
    {
        Record(2);
        _jellyfin.Items[Id(1)].Tag = "replaced";
        var service = new PosterService(null!, null!, _store, _posters, null!, null!, null!);

        Assert.Equal((1, 0), await service.ReconcileJellyfinAsync(CancellationToken.None));

        Assert.Equal([Path.Combine(_folder, "state.json")], Directory.GetFiles(_folder));
        Assert.Equal("upload1", new StateStore(Path.Combine(_folder, "state.json")).Read(state => state.Uploads["show1"].Tag));
    }

    [Fact]
    public async Task ARecordChangedDuringACheckIsKept()
    {
        Record(1);
        _jellyfin.Items.Clear();
        _jellyfin.Answer = _ =>
        {
            _store.Update(state => (true, (state.Uploads["show0"] = new JellyfinUpload { ItemId = "new", ImageId = Guid.NewGuid(), Tag = "new" }) is not null));
            return null;
        };

        await _posters.ReconcileAsync(CancellationToken.None);

        Assert.Equal("new", _store.Read(state => state.Uploads["show0"].ItemId));
    }

    [Fact]
    public async Task ACancelledCheckThrowsAndForgetsNothing()
    {
        Record(3);
        _jellyfin.Hangs = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _posters.ReconcileAsync(cancel.Token));
        Assert.Equal(3, Recorded);
    }

    [Theory]
    [InlineData(JellyfinShowPosters.FewShows, JellyfinShowPosters.FewShows)]
    [InlineData(700, 2)]
    public async Task SpecialsPostersGoToEachShowsOwnSpecialsSeason(int count, int seasonRequests)
    {
        var plans = Library(count);

        Assert.Equal((count - 1, 0), await _posters.SyncAsync(plans, CancellationToken.None));

        Assert.Equal(Enumerable.Range(0, count).Where(index => index != 2).Select(SpecialsId), _jellyfin.Uploaded);
        Assert.Equal(seasonRequests, _jellyfin.Requests.Count(uri => uri.Query.Contains("=Season&", StringComparison.Ordinal)));

        _jellyfin.Uploaded.Clear();
        Assert.Equal((0, 0), await _posters.SyncAsync(plans, CancellationToken.None));
        Assert.Empty(_jellyfin.Uploaded);
    }

    [Fact]
    public async Task ShowPostersAreStillUploadedWhenSpecialsCannotBeListed()
    {
        var plans = Library(20).Select(plan => plan with { JellyfinPosterImageId = Guid.NewGuid() }).ToArray();
        _jellyfin.Answer = request => request.RequestUri!.Query.Contains("=Season&", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;

        Assert.Equal((20, 0), await _posters.SyncAsync(plans, CancellationToken.None));
        Assert.Equal(1, _log.Warnings);
    }

    [Fact]
    public void TheIndexFindsWhatALookThroughEveryShowFinds()
    {
        var random = new Random(1);
        string? Number(int most) => random.Next(5) == 0 ? null : random.Next(most).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var found = 0;
        for (var round = 0; round < 200; round++)
        {
            var shows = Enumerable.Range(0, 30).Select(index =>
            {
                var providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (Number(20) is { } group)
                    providers["shoko group"] = group;
                if (Number(30) is { } series)
                    providers["Shoko Series"] = series;
                return new JellyfinShow($"{index}", "", providers, null);
            }).ToArray();
            var index = new JellyfinShowIndex(shows);
            var movies = Enumerable.Range(0, 8).Select(_ => random.Next(30)).ToHashSet();
            for (var id = 0; id < 30; id++)
            {
                foreach (var plan in new[] { Plan("key", id, id), Plan("key", null, id) })
                {
                    var expected = LookThrough(shows, plan, movies);
                    Assert.Same(expected, index.Find(plan, movies));
                    found += expected is null ? 0 : 1;
                }
            }
        }

        Assert.True(found > 1000);
    }

    /// <summary>The matching rules, applied to every show in turn.</summary>
    private static JellyfinShow? LookThrough(JellyfinShow[] shows, ShowPlan plan, HashSet<int> movies)
    {
        bool Has(JellyfinShow show, string provider, int id) => show.ProviderIds.TryGetValue(provider, out var value) && value == $"{id}";
        var matches = plan.GroupId is { } group
            ? shows.Where(show => Has(show, "Shoko Group", group)).ToArray()
            : shows.Where(show => Has(show, "Shoko Series", plan.MainSeriesId)).ToArray();
        if (matches.Length > 1 && plan.GroupId is not null)
            matches = matches.Where(show => !movies.Any(movie => Has(show, "Shoko Series", movie))).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private int Recorded => _store.Read(state => state.Uploads.Count);

    private static string Id(int index) => $"{index:x32}";

    private static string SpecialsId(int index) => Id(100_000 + index);

    private static ShowPlan Plan(string key, int? groupId, int mainSeries)
        => new(key, groupId, "Title", mainSeries, SplitSeasonPolicy.AniDbPoster, ShowPosterMode.JellyfinUpload, null, [], []);

    /// <summary>Puts items in Jellyfin that have the posters recorded for them.</summary>
    private void Record(int count)
        => _store.Update(state =>
        {
            for (var index = 0; index < count; index++)
            {
                _jellyfin.Items[Id(index)] = new FakeItem { Tag = "tag" };
                state.Uploads[$"show{index}"] = new JellyfinUpload { ItemId = Id(index), ImageId = Guid.NewGuid(), Tag = "tag" };
            }

            return (true, true);
        });

    /// <summary>Records posters, some of which Jellyfin cannot return.</summary>
    private void RecordWithBadItems(int count, int[] badItems)
    {
        Record(count);
        var bad = badItems.Select(Id).ToArray();
        _jellyfin.Answer = request => request.Method == HttpMethod.Get && bad.Any(id => request.RequestUri!.Query.Contains(id, StringComparison.Ordinal))
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;
    }

    /// <summary>Puts shows in Jellyfin with two seasons and specials, except show 2, which has no specials.</summary>
    private ShowPlan[] Library(int count)
    {
        for (var index = 0; index < count; index++)
        {
            _jellyfin.Items[Id(index)] = new FakeItem { Type = "Series", Group = index };
            _jellyfin.Items[Id(200_000 + index)] = new FakeItem { Type = "Season", Show = Id(index), Number = 1 };
            if (index != 2)
                _jellyfin.Items[SpecialsId(index)] = new FakeItem { Type = "Season", Show = Id(index), Number = 0 };
        }

        return Enumerable.Range(0, count).Select(index => Plan($"show{index}", index, index) with { SpecialsPosterImageId = Guid.NewGuid() }).ToArray();
    }

    private sealed class FakeItem
    {
        public string Type { get; init; } = "Series";

        public string? Tag { get; set; }

        public int? Group { get; init; }

        public string? Show { get; init; }

        public int? Number { get; init; }
    }

    /// <summary>Answers as Jellyfin 12.4 and 10.10 do: items it does not know are left out of the reply.</summary>
    private sealed class FakeJellyfin : HttpMessageHandler
    {
        public Dictionary<string, FakeItem> Items { get; } = [];

        public List<Uri> Requests { get; } = [];

        public List<string> Uploaded { get; } = [];

        public bool Refuses { get; set; }

        public bool Hangs { get; set; }

        public Func<HttpRequestMessage, HttpResponseMessage?> Answer { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var answer = Answer(request);
            if (Refuses)
                throw new HttpRequestException("connection refused");
            if (Hangs)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            if (answer is not null)
                return answer;
            if (request.Method == HttpMethod.Post)
            {
                var id = uri.AbsolutePath.Split('/')[2];
                Uploaded.Add(id);
                Items[id].Tag = $"upload{Uploaded.Count}";
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var query = uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
            var ids = query.GetValueOrDefault("Ids")?.Split(',').ToHashSet();
            var found = Items.Where(pair =>
                (ids is null || ids.Contains(pair.Key))
                && (!query.TryGetValue("IncludeItemTypes", out var type) || pair.Value.Type == type)
                && (!query.TryGetValue("ParentId", out var parent) || pair.Value.Show == parent)
                && (!query.TryGetValue("IndexNumber", out var number) || $"{pair.Value.Number}" == number)).ToArray();
            var page = found
                .Skip(int.Parse(query.GetValueOrDefault("StartIndex", "0"), System.Globalization.CultureInfo.InvariantCulture))
                .Take(int.Parse(query.GetValueOrDefault("Limit", "100000"), System.Globalization.CultureInfo.InvariantCulture))
                .Select(pair => new
                {
                    Id = pair.Key,
                    ProviderIds = pair.Value.Group is { } group ? new Dictionary<string, string> { ["Shoko Group"] = $"{group}" } : [],
                    ImageTags = pair.Value.Tag is { } tag ? new Dictionary<string, string> { ["Primary"] = tag } : [],
                    SeriesId = pair.Value.Show,
                    IndexNumber = pair.Value.Number,
                });
            var json = JsonSerializer.Serialize(new { Items = page, TotalRecordCount = found.Length });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class WarningCounter : ILogger<JellyfinShowPosters>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings++;
        }
    }
}
