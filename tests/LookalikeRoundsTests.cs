using System.Runtime.CompilerServices;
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
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Jellyfin;
using Shoko.SeasonPosters.Library;
using Fake = Shoko.SeasonPosters.Tests.LogoServiceTests.Fake;

namespace Shoko.SeasonPosters.Tests;

public sealed class LookalikeRoundsTests : IDisposable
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

    [Fact]
    public async Task ScanGoesOnUntilEveryPosterItPicksIsCompared()
    {
        // The other entry has 149 copies of the first entry's poster before its only artwork of its own. Looking three
        // times as far in each round, the seventh plan is the first to know that one.
        var copy = Picture("gradient:black-white");
        var own = Picture("pattern:checkerboard");
        var others = Enumerable.Range(1, 150)
            .Select(place => Image(new Guid(2, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)place]), place < 150 ? copy : own, 1000 - place))
            .ToArray();

        var plan = await Service(new StateStore(Path.Combine(_directory, "state.json")), copy, others).ScanAsync(CancellationToken.None);

        var decision = Assert.Single(plan.Shows).Series.Single(series => series.SeriesId == 8);
        Assert.Equal(others[^1].ID, decision.ImageId);
        Assert.Empty(decision.LooksLike);
    }

    private static byte[] Picture(string pattern)
    {
        using var image = new MagickImage(pattern, new MagickReadSettings { Width = 60, Height = 90 });
        return image.ToByteArray(MagickFormat.Png);
    }

    /// <summary>An AniDB poster on disk.</summary>
    private static IImage Image(Guid id, byte[] data, int votes)
        => Fake.Of<IImage>((method, _) => method switch
        {
            "get_ID" or "get_PrimaryID" => id,
            "get_IsAvailable" => true,
            "get_Source" => MetadataSource.AniDB,
            "get_ResourceID" => "poster.jpg",
            "get_Width" or "get_Height" => 1000,
            "get_RatingVotes" => votes,
            "GetStream" => new MemoryStream(data),
            _ => null,
        });

    /// <summary>
    /// A library of one group with one series, whose only poster is AniDB's. With <paramref name="others"/> the group
    /// has a second series, 8, with those posters.
    /// </summary>
    private static PosterService Service(StateStore store, byte[]? picture = null, IReadOnlyList<IImage>? others = null)
    {
        IImage? preferred = null;
        var poster = Image(Poster, picture ?? [], 1000);
        var series = Series(7, "Series", [poster]);
        IShokoSeries[] all = others is null ? [series] : [series, Series(8, "Other", others)];
        var group = Fake.Of<IShokoGroup>((method, _) => method switch
        {
            "get_Groups" => Array.Empty<IShokoGroup>(),
            "get_Series" => all,
            "get_LocalID" => 3,
            "get_MainSeriesID" => 7,
            "get_Title" => "Group",
            _ => null,
        });
        var images = Fake.Of<IImageManager>((method, arguments) => method switch
        {
            "GetImageByID" => others?.FirstOrDefault(image => image.ID == (Guid)arguments[0]!) ?? poster,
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
        var information = (ConfigurationInfo)RuntimeHelpers.GetUninitializedObject(typeof(ConfigurationInfo));
        var configuration = new ConfigurationProvider<SeasonPostersConfiguration>(Fake.Of<IConfigurationService>((method, _) => method switch
        {
            "GetConfigurationInfo" => information,
            "Load" => new SeasonPostersConfiguration(),
            _ => null,
        }));
        var library = new ShokoLibrary(metadata, Fake.Of<IShokoGroupManager>((method, _) => method == "GetAllGroups" ? new[] { group } : null), images, configuration);
        var fingerprints = new FingerprintService(images, null!, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "fingerprints.json"), NullLogger<FingerprintService>.Instance);
        var jellyfin = new JellyfinShowPosters(null!, images, store, configuration, NullLogger<JellyfinShowPosters>.Instance);
        return new PosterService(library, images, store, jellyfin, fingerprints, configuration, NullLogger<PosterService>.Instance);

        IShokoSeries Series(int id, string title, IReadOnlyList<IImage> posters)
        {
            var anime = Fake.Of<IAnidbAnime>((_, _) => posters);
            return Fake.Of<IShokoSeries>((method, arguments) => method switch
            {
                "get_LocalID" or "get_AnidbAnimeID" => id,
                "get_Title" => title,
                "get_Type" => AnimeType.TV,
                "get_LinkedSeasons" => Array.Empty<ISeason>(),
                "get_LinkedSeries" => Array.Empty<ISeries>(),
                "get_AnidbAnime" => anime,
                "GetImages" => ((ImageFilteringOptions)arguments[0]!).IsPreferred == true && preferred is not null ? [preferred] : Array.Empty<IImage>(),
                _ => null,
            });
        }

        object? Set(IImage image)
        {
            preferred = image;
            return null;
        }
    }
}
