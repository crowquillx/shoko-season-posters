using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Shoko.SeasonPosters.Web;

/// <summary>
/// Writes JSON, gzipped when the client accepts it, since Shoko does not compress what plugins send. It goes out as
/// it is made rather than being held in memory first.
/// </summary>
internal sealed class CompressedJsonResult(object value) : ActionResult
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public override async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.HttpContext.Response;
        var aborted = context.HttpContext.RequestAborted;
        response.ContentType = "application/json";
        response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        try
        {
            if (!AcceptsGzip(context.HttpContext.Request))
            {
                await JsonSerializer.SerializeAsync(response.Body, value, Json, aborted).ConfigureAwait(false);
                return;
            }

            response.Headers.ContentEncoding = "gzip";
            var gzip = new GZipStream(response.Body, CompressionLevel.Optimal, leaveOpen: true);
            await using (gzip.ConfigureAwait(false))
                await JsonSerializer.SerializeAsync(gzip, value, Json, aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            // The client has gone, so there is nobody to answer.
        }
    }

    /// <summary>Whether the client accepts gzip, by name or with a wildcard. A quality of zero refuses it.</summary>
    private static bool AcceptsGzip(HttpRequest request)
    {
        var accepted = request.GetTypedHeaders().AcceptEncoding;
        var match = accepted.FirstOrDefault(item => item.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase))
            ?? accepted.FirstOrDefault(item => item.Value.Equals("*", StringComparison.Ordinal));
        return match is not null && match.Quality is not 0;
    }
}
