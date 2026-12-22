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

    private FingerprintService Service(FakeServer server, Dictionary<Guid, MetadataSource> sources)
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
        return new FingerprintService(images, server, Path.Combine(_folder, "fingerprints.json"), NullLogger<FingerprintService>.Instance);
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
