using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using ImageMagick;
using Microsoft.Extensions.Logging.Abstractions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.SeasonPosters.Imaging;

namespace Shoko.SeasonPosters.Tests;

public sealed class FingerprintServiceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("season-posters").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task ManyTmdbThumbnailsDownloadAtOnceButOtherSourcesStayLimited()
    {
        var server = new FakeServer(async (_, token) =>
        {
            await Task.Delay(50, token);
            return Jpeg();
        });
        var images = Enumerable.Range(0, 300).ToDictionary(_ => Guid.NewGuid(), index => index % 3 == 0 ? MetadataSource.AniDB : MetadataSource.TMDB);

        var added = await Service(server, images).AddAsync(images.Keys.ToDictionary(id => id), CancellationToken.None);

        Assert.Equal(300, added);
        Assert.InRange(server.Most["image.tmdb.org"], FingerprintService.Parallelism + 1, FingerprintService.TmdbParallelism);
        Assert.InRange(server.Most["anidb.example"], 1, FingerprintService.Parallelism);
    }

    [Fact]
    public async Task ThumbnailIsAskedForAgainWhenTheSourceIsBusy()
    {
        var requests = 0;
        var server = new FakeServer((_, _) =>
        {
            if (Interlocked.Increment(ref requests) > 1)
                return Task.FromResult(Jpeg());

            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(busy);
        });
        var id = Guid.NewGuid();
        var service = Service(server, new() { [id] = MetadataSource.TMDB });

        Assert.Equal(1, await service.AddAsync(new Dictionary<Guid, Guid> { [id] = id }, CancellationToken.None));
        Assert.Equal(2, requests);
        Assert.NotNull(service.Find(id));
    }

    [Fact]
    public async Task MissingThumbnailIsNotAskedForAgain()
    {
        var requests = 0;
        var server = new FakeServer((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var id = Guid.NewGuid();

        Assert.Equal(0, await Service(server, new() { [id] = MetadataSource.TMDB }).AddAsync(new Dictionary<Guid, Guid> { [id] = id }, CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(null)]
    public async Task TemporaryFailureIsAskedForAgainByALaterScan(HttpStatusCode? status)
    {
        var up = false;
        var requests = 0;
        var server = new FakeServer((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return up ? Task.FromResult(Jpeg())
                : status is { } code ? Task.FromResult(new HttpResponseMessage(code))
                : throw new HttpRequestException("Connection reset");
        });
        var clock = new FastClock();
        var id = Guid.NewGuid();
        var wanted = new Dictionary<Guid, Guid> { [id] = id };
        var service = Service(server, new() { [id] = MetadataSource.TMDB }, clock);

        Assert.Equal(0, await service.AddAsync(wanted, CancellationToken.None));
        up = true;
        var before = requests;
        Assert.Equal(0, await service.AddAsync(wanted, CancellationToken.None));
        Assert.Equal(before, requests);

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await service.AddAsync(wanted, CancellationToken.None));
        Assert.NotNull(service.Find(id));
    }

    [Fact]
    public async Task UndecodableImageIsNotAskedForAgain()
    {
        var requests = 0;
        var server = new FakeServer((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        });
        var clock = new FastClock();
        var id = Guid.NewGuid();
        var service = Service(server, new() { [id] = MetadataSource.TMDB }, clock);

        for (var scan = 0; scan < 3; scan++)
        {
            Assert.Equal(0, await service.AddAsync(new Dictionary<Guid, Guid> { [id] = id }, CancellationToken.None));
            clock.Advance(TimeSpan.FromDays(1));
        }

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ShortOutageLosesNoPosters()
    {
        var clock = new FastClock();
        var requests = 0;
        DateTimeOffset? back = null;
        var server = new FakeServer((_, _) =>
        {
            lock (clock)
            {
                if (++requests == 200)
                    back = clock.GetUtcNow().AddSeconds(3);
                return clock.GetUtcNow() < back ? throw new HttpRequestException("Connection reset") : Task.FromResult(Jpeg());
            }
        });
        var images = Enumerable.Range(0, 400).ToDictionary(_ => Guid.NewGuid(), _ => MetadataSource.TMDB);

        Assert.Equal(400, await Service(server, images, clock).AddAsync(images.Keys.ToDictionary(id => id), CancellationToken.None));
    }

    [Fact]
    public async Task ServerWithoutInternetIsNotAskedForEveryPoster()
    {
        var requests = 0;
        var server = new FakeServer((_, _) =>
        {
            Interlocked.Increment(ref requests);
            throw new HttpRequestException("No route to host");
        });
        var clock = new FastClock();
        var images = Enumerable.Range(0, 3000).ToDictionary(_ => Guid.NewGuid(), _ => MetadataSource.TMDB);
        var wanted = images.Keys.ToDictionary(id => id);
        var service = Service(server, images, clock);

        Assert.Equal(0, await service.AddAsync(wanted, CancellationToken.None));
        Assert.InRange(requests, 1, 4 * FingerprintService.TmdbParallelism);

        var before = requests;
        Assert.Equal(0, await service.AddAsync(wanted, CancellationToken.None));
        Assert.Equal(before, requests);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task SlowThumbnailIsReadForAsLongAsItKeepsArriving(bool keepsArriving, int added)
    {
        var data = await Jpeg().Content.ReadAsByteArrayAsync();
        var server = new FakeServer((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowStream(data, pieces: 8, TimeSpan.FromMilliseconds(150), stallsAt: keepsArriving ? null : 4)),
        }));
        var id = Guid.NewGuid();
        var service = Service(server, new() { [id] = MetadataSource.TMDB }, new FastClock(), stallTimeout: TimeSpan.FromSeconds(1));

        Assert.Equal(added, await service.AddAsync(new Dictionary<Guid, Guid> { [id] = id }, CancellationToken.None));
    }

    [Fact]
    public async Task ThumbnailThatArrivesTooSlowlyIsGivenUpOn()
    {
        var requests = 0;
        var data = await Jpeg().Content.ReadAsByteArrayAsync();
        var server = new FakeServer((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new SlowStream(data, pieces: 100, TimeSpan.FromMilliseconds(100), stallsAt: null)),
            });
        });
        var id = Guid.NewGuid();
        var service = Service(server, new() { [id] = MetadataSource.TMDB }, new FastClock(), longestDownload: TimeSpan.FromMilliseconds(500));

        Assert.Equal(0, await service.AddAsync(new Dictionary<Guid, Guid> { [id] = id }, CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FingerprintsAreKeptWhenAScanIsCancelled()
    {
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var server = new FakeServer(async (_, token) =>
        {
            if (Interlocked.Increment(ref requests) > 100)
                await Task.Delay(Timeout.Infinite, token);
            return Jpeg();
        });
        var images = Enumerable.Range(0, 300).ToDictionary(_ => Guid.NewGuid(), _ => MetadataSource.TMDB);
        var service = Service(server, images);

        var run = service.AddAsync(images.Keys.ToDictionary(id => id), stop.Token);
        await Until(() => images.Keys.Count(id => service.Find(id) is not null) == 100);
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(100, FingerprintStore.Read(StorePath).Count);
    }

    [Fact]
    public async Task FingerprintsAreSavedDuringALongScan()
    {
        var release = new TaskCompletionSource();
        var requests = 0;
        var server = new FakeServer(async (_, _) =>
        {
            if (Interlocked.Increment(ref requests) > 100)
                await release.Task;
            return Jpeg();
        });
        var images = Enumerable.Range(0, 300).ToDictionary(_ => Guid.NewGuid(), _ => MetadataSource.TMDB);

        var run = Service(server, images, saveInterval: TimeSpan.FromMilliseconds(20)).AddAsync(images.Keys.ToDictionary(id => id), CancellationToken.None);
        await Until(() => FingerprintStore.Read(StorePath).Count == 100);

        release.SetResult();
        Assert.Equal(300, await run);
        Assert.Equal(300, FingerprintStore.Read(StorePath).Count);
    }

    private string StorePath => Path.Combine(_folder, "fingerprints.json");

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; !done(); attempt++)
        {
            Assert.True(attempt < 1500, "It took too long.");
            await Task.Delay(20);
        }
    }

    private FingerprintService Service(FakeServer server, Dictionary<Guid, MetadataSource> sources, TimeProvider? clock = null, TimeSpan? saveInterval = null, TimeSpan? stallTimeout = null, TimeSpan? longestDownload = null)
    {
        var stored = sources.ToDictionary(pair => pair.Key, pair => Fake.Of<IImage>((method, _) => method switch
        {
            "get_IsAvailable" => false,
            "get_Source" => pair.Value,
            "get_ResourceID" => $"{pair.Key:N}.jpg",
            _ => throw new NotSupportedException(method),
        }));
        var images = Fake.Of<IImageManager>((method, arguments) => method switch
        {
            "GetImageByID" => stored.GetValueOrDefault((Guid)arguments[0]!),
            "GetTemplateUrlForSource" => Equals(arguments[0], MetadataSource.TMDB) ? "https://image.tmdb.org/t/p/original/{0}" : "https://anidb.example/{0}",
            _ => throw new NotSupportedException(method),
        });
        return new FingerprintService(images, server, StorePath, NullLogger<FingerprintService>.Instance, clock) 
        {
            SaveInterval = saveInterval ?? TimeSpan.FromSeconds(10),
            StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30),
            LongestDownload = longestDownload ?? TimeSpan.FromMinutes(10),
        };
    }

    private static HttpResponseMessage Jpeg()
    {
        using var image = new MagickImage(MagickColors.Gray, 60, 90);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image.ToByteArray(MagickFormat.Jpeg)) };
    }

    /// <summary>Answers requests, and notes the most each host had in hand at once.</summary>
    private sealed class FakeServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler, IHttpClientFactory
    {
        private readonly ConcurrentDictionary<string, int> _now = new();

        public ConcurrentDictionary<string, int> Most { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            var now = _now.AddOrUpdate(host, 1, (_, count) => count + 1);
            Most.AddOrUpdate(host, now, (_, most) => Math.Max(most, now));
            try
            {
                return await answer(request, cancellationToken);
            }
            finally
            {
                _now.AddOrUpdate(host, 0, (_, count) => count - 1);
            }
        }
    }

    /// <summary>Gives its data in pieces with a wait before each, and can stop for good at one of them.</summary>
    private sealed class SlowStream(byte[] data, int pieces, TimeSpan wait, int? stallsAt) : MemoryStream(data)
    {
        private int _piece;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_piece++ == stallsAt ? Timeout.InfiniteTimeSpan : wait, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, (int)(Length / pieces) + 1)], cancellationToken);
        }
    }

    /// <summary>Jumps ahead to each wait's end, so waits take no time.</summary>
    private sealed class FastClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.AddYears(50).Ticks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var due = GetUtcNow() + dueTime;
            return new Timer(_ =>
            {
                long now;
                while ((now = Interlocked.Read(ref _ticks)) < due.Ticks && Interlocked.CompareExchange(ref _ticks, due.Ticks, now) != now)
                {
                }

                callback(state);
            }, null, 20, Timeout.Infinite);
        }
    }

    /// <summary>Stands in for a large interface of which only a few members are used.</summary>
    public class Fake : DispatchProxy
    {
        private Func<string, object?[], object?> _answer = null!;

        public static T Of<T>(Func<string, object?[], object?> answer)
            where T : class
        {
            var proxy = Create<T, Fake>();
            ((Fake)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!.Name, args ?? []);
    }
}
