using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;
using Shoko.SeasonPosters.Library;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Tests;

/// <summary>Where the review page finds a poster's thumbnail.</summary>
public class ThumbnailTests
{
    [Theory]
    [InlineData("TMDB", true, null, "https://image.tmdb.org/t/p/w342/poster.jpg")]
    [InlineData("TMDB", false, "https://image.tmdb.org/t/p/w342/poster.jpg", null)]
    [InlineData("AniDB", true, null, null)]
    [InlineData("AniDB", false, "https://anidb.example/poster.jpg", null)]
    [InlineData("User", true, null, null)]
    public void OnlyAPosterOnDiskWithASmallVersionAtItsSourceHasAThumbnail(string sourceName, bool onDisk, string? remotePreview, string? thumbnail)
    {
        var source = sourceName switch { "TMDB" => MetadataSource.TMDB, "AniDB" => MetadataSource.AniDB, _ => MetadataSource.User };
        var images = FingerprintServiceTests.Fake.Of<IImageManager>((method, arguments) => method switch
        {
            "GetTemplateUrlForSource" when Equals(arguments[0], MetadataSource.TMDB) => "https://image.tmdb.org/t/p/original/{0}",
            "GetTemplateUrlForSource" when Equals(arguments[0], MetadataSource.AniDB) => "https://anidb.example/{0}",
            "GetTemplateUrlForSource" => null,
            _ => throw new NotSupportedException(method),
        });
        var image = FingerprintServiceTests.Fake.Of<IImage>((method, _) => method switch
        {
            "get_ID" or "get_PrimaryID" => Guid.Empty,
            "get_IsAvailable" => onDisk,
            "get_Source" => source,
            "get_ResourceID" => "poster.jpg",
            _ => null,
        });

        var poster = ShokoLibrary.ToCandidate(images, image, PosterKind.TmdbSeason);

        Assert.Equal(remotePreview, poster.RemotePreviewUrl);
        Assert.Equal(thumbnail, poster.ThumbnailUrl);
    }
}
