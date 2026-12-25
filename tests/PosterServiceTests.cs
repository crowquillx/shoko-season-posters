using System.Runtime.CompilerServices;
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

    /// <summary>A library of one group with one series, whose only poster is AniDB's.</summary>
    private static PosterService Service(StateStore store)
    {
        IImage? preferred = null;
        var poster = Fake.Of<IImage>((method, _) => method switch
        {
            "get_ID" or "get_PrimaryID" => Poster,
            "get_IsAvailable" => true,
            "get_Source" => MetadataSource.AniDB,
            "get_ResourceID" => "poster.jpg",
            "get_Width" or "get_Height" or "get_RatingVotes" => 1000,
            _ => null,
        });
        var anime = Fake.Of<IAnidbAnime>((_, _) => new[] { poster });
        var series = Fake.Of<IShokoSeries>((method, arguments) => method switch
        {
            "get_LocalID" or "get_AnidbAnimeID" => 7,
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

        object? Set(IImage image)
        {
            preferred = image;
            return null;
        }
    }
}
