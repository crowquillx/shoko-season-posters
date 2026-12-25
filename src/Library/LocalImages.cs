using Shoko.Abstractions.Metadata.Image;

namespace Shoko.SeasonPosters.Library;

internal static class LocalImages
{
    /// <summary>Reads a downloaded image into memory. Null when Shoko has no file for it.</summary>
    public static async Task<byte[]?> ReadBytesAsync(this IImage image, CancellationToken cancellationToken)
    {
        var stream = image.GetStream();
        if (stream is null)
            return null;

        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }
}
