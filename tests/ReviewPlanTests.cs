using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.SeasonPosters.Planning;
using Shoko.SeasonPosters.Web;

namespace Shoko.SeasonPosters.Tests;

/// <summary>What the review page is sent: a plan without the posters to choose from, and those on their own.</summary>
public class ReviewPlanTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static PosterCandidate Poster(PosterKind kind)
    {
        var id = Guid.NewGuid();
        return new PosterCandidate(id, id, kind, "en", 1000, 1500, 5, IsAvailable: false, RemotePreviewUrl: $"https://example.org/{id}.jpg");
    }

    private static readonly PosterCandidate[] Season = [Poster(PosterKind.TmdbSeason), Poster(PosterKind.TmdbSeason), Poster(PosterKind.TmdbSeason)];
    private static readonly PosterCandidate[] Show = [Poster(PosterKind.TmdbShow), Poster(PosterKind.TmdbShow)];
    private static readonly PosterCandidate[] Specials = [Poster(PosterKind.TmdbSpecials), Poster(PosterKind.TmdbSpecials)];

    private static ShowPlan Plan(Guid? specials = null, ShowPosterMode mode = ShowPosterMode.JellyfinUpload)
        => new(
            "group:1", 1, "Title", 7, SplitSeasonPolicy.AniDbPoster, mode, Show[1].ImageId,
            [new SeriesDecision(7, "Title", false, "TMDB season 1", DecisionReason.SeasonMatch, false, DecisionAction.SetPreferred, Season[1].ImageId, PosterKind.TmdbSeason, null, Season, [])],
            Show, HasSpecials: true, SpecialsPosterImageId: specials, SpecialsPosterAlternatives: Specials);

    private static JsonElement Sent(object? value) => JsonSerializer.SerializeToElement(value, Json);

    private static JsonElement SentPlan(ShowPlan show) => Sent(ApiController.ToDto(show, (null, null)));

    private static Guid Id(JsonElement poster) => poster.GetProperty("imageId").GetGuid();

    [Fact]
    public void ThePlanHasOnlyThePostersInUseAndHowManyThereAre()
    {
        var sent = SentPlan(Plan(Specials[1].ImageId));
        var series = sent.GetProperty("series")[0];

        Assert.Equal(Season[1].RemotePreviewUrl, series.GetProperty("poster").GetProperty("remotePreviewUrl").GetString());
        Assert.Equal(3, series.GetProperty("alternativeCount").GetInt32());
        Assert.Equal(Show[1].ImageId, Id(sent.GetProperty("showPoster")));
        Assert.Equal(2, sent.GetProperty("showPosterAlternativeCount").GetInt32());
        Assert.Equal(Specials[1].ImageId, Id(sent.GetProperty("specialsPoster")));
        Assert.Equal(2, sent.GetProperty("specialsPosterAlternativeCount").GetInt32());

        var text = sent.GetRawText();
        Assert.All(new[] { Season[0], Season[2], Show[0], Specials[0] }, poster => Assert.DoesNotContain(poster.ImageId.ToString(), text, StringComparison.Ordinal));
    }

    [Fact]
    public void APosterOnDiskIsSentWithItsThumbnailApartFromTheRemotePreview()
    {
        var plan = Plan();
        var onDisk = Season[1] with { IsAvailable = true, RemotePreviewUrl = null, ThumbnailUrl = "https://example.org/small.jpg" };
        var poster = SentPlan(plan with { Series = [plan.Series[0] with { Alternatives = [onDisk] }] }).GetProperty("series")[0].GetProperty("poster");

        Assert.Equal(onDisk.ThumbnailUrl, poster.GetProperty("thumbnailUrl").GetString());
        Assert.Equal(JsonValueKind.Null, poster.GetProperty("remotePreviewUrl").ValueKind);
    }

    [Fact]
    public void SpecialsWithoutTheirOwnPosterGetTheMainSeasons()
        => Assert.Equal(Season[1].ImageId, Id(SentPlan(Plan()).GetProperty("specialsPoster")));

    [Fact]
    public void ASpecialsPosterFoundOnlyInTheMainSeasonIsSent()
        => Assert.Equal(Season[2].ImageId, Id(SentPlan(Plan(Season[2].ImageId)).GetProperty("specialsPoster")));

    [Fact]
    public void AlternativesAreSentForWhatIsBeingChosen()
    {
        var plan = new LibraryPlan(DateTimeOffset.UtcNow, [Plan(Specials[1].ImageId)]);

        void Check(object? found, Guid inUse, PosterCandidate[] posters)
        {
            var sent = Sent(found);
            Assert.Equal(inUse, Id(sent));
            Assert.Equal(posters.Select(poster => poster.ImageId), sent.GetProperty("posters").EnumerateArray().Select(Id));
        }

        Check(ApiController.AlternativesDto(plan, "group:1", 7, specials: false), Season[1].ImageId, Season);
        Check(ApiController.AlternativesDto(plan, "group:1", null, specials: false), Show[1].ImageId, Show);
        Check(ApiController.AlternativesDto(plan, "group:1", null, specials: true), Specials[1].ImageId, Specials);
    }

    [Fact]
    public void AlternativesNameTheSameShowPosterInUseAsThePlan()
    {
        var show = Plan(mode: ShowPosterMode.SameAsMainSeason);
        var found = ApiController.AlternativesDto(new LibraryPlan(DateTimeOffset.UtcNow, [show]), "group:1", null, specials: false);

        Assert.Equal(Season[1].ImageId, Id(Sent(found)));
        Assert.Equal(Season[1].ImageId, SentPlan(show).GetProperty("showPosterImageId").GetGuid());
    }

    [Fact]
    public void AlternativesOfWhatLeftThePlanAreNotFound()
    {
        var plan = new LibraryPlan(DateTimeOffset.UtcNow, [Plan()]);

        Assert.Null(ApiController.AlternativesDto(plan, "group:2", null, specials: false));
        Assert.Null(ApiController.AlternativesDto(plan, "group:1", 8, specials: false));
    }

    [Theory]
    [InlineData("gzip, deflate, br", true)]
    [InlineData("GZIP;q=0.5", true)]
    [InlineData("*", true)]
    [InlineData("gzip;q=0, *", false)]
    [InlineData("br", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task JsonIsGzippedOnlyWhenAccepted(string? accepted, bool gzipped)
    {
        var context = new DefaultHttpContext();
        if (accepted is not null)
            context.Request.Headers.AcceptEncoding = accepted;
        using var body = new MemoryStream();
        context.Response.Body = body;

        await new CompressedJsonResult(new { Titles = Enumerable.Repeat("Title", 20_000) }).ExecuteResultAsync(new ActionContext { HttpContext = context });

        body.Position = 0;
        Assert.Equal(gzipped ? "gzip" : string.Empty, context.Response.Headers.ContentEncoding.ToString());
        Assert.Equal("Accept-Encoding", context.Response.Headers.Vary.ToString());
        Assert.Equal("application/json", context.Response.ContentType);
        using Stream plain = gzipped ? new GZipStream(body, CompressionMode.Decompress) : body;
        using var sent = await JsonDocument.ParseAsync(plain);
        Assert.Equal(20_000, sent.RootElement.GetProperty("titles").GetArrayLength());
    }
}
