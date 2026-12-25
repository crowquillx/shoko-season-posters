using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Services;

namespace Shoko.SeasonPosters.Library;

internal static class RemoteImages
{
    private const string TmdbImageHost = "image.tmdb.org";

    /// <summary>
    /// The source's own URL for an image, at <paramref name="size"/> where the source offers sizes, such as "w342" on
    /// TMDB. Null when the source has no URL template.
    /// </summary>
    public static string? Url(IImageManager images, IImage image, string size)
    {
        var template = images.GetTemplateUrlForSource(image.Source);
        return string.IsNullOrEmpty(template) || !template.Contains("{0}", StringComparison.Ordinal) || string.IsNullOrEmpty(image.ResourceID)
            ? null
            : template.Replace("/original/", $"/{size}/", StringComparison.Ordinal).Replace("{0}", image.ResourceID, StringComparison.Ordinal);
    }

    /// <summary>As <see cref="Url"/>, but null when the source only offers the original.</summary>
    public static string? SmallUrl(IImageManager images, IImage image, string size)
        => images.GetTemplateUrlForSource(image.Source)?.Contains("/original/", StringComparison.Ordinal) == true
            ? Url(images, image, size)
            : null;

    /// <summary>Whether the image comes from TMDB's own image server.</summary>
    public static bool IsOnTmdb(IImageManager images, IImage image)
        => Uri.TryCreate(Url(images, image, "original"), UriKind.Absolute, out var url)
            && url.Host.Equals(TmdbImageHost, StringComparison.OrdinalIgnoreCase);
}
