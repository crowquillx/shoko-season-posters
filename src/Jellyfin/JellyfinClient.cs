using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoko.SeasonPosters.Jellyfin;

/// <summary>A Jellyfin show or season. A season's <paramref name="IndexNumber"/> is its number, 0 for specials.</summary>
public sealed record JellyfinShow(string Id, string Name, IReadOnlyDictionary<string, string> ProviderIds, string? PrimaryTag, int? IndexNumber = null);

/// <summary>The few Jellyfin calls the show poster upload needs.</summary>
public sealed class JellyfinClient(HttpClient http)
{
    private const int PageSize = 500;

    /// <summary>
    /// Keeps lists in one order between pages, so none is skipped or listed twice. Specials seasons all have the same
    /// name, so their show's name comes first.
    /// </summary>
    private const string PageOrder = "SortBy=SeriesSortName,SortName,DateCreated";

    /// <summary>
    /// The most items <see cref="GetItemsByIdAsync"/> takes. They make a URL of about 3.4 KB, and Jellyfin refuses
    /// URLs of more than 8 KB.
    /// </summary>
    internal const int IdsPerRequest = 100;

    public async Task<IReadOnlyList<JellyfinShow>> ListShowsAsync(string baseUrl, string apiKey, CancellationToken cancellationToken)
    {
        var shows = new List<JellyfinShow>();
        for (var start = 0; ; start += PageSize)
        {
            var path = $"Items?IncludeItemTypes=Series&Recursive=true&{PageOrder}&Fields=ProviderIds&EnableImageTypes=Primary&EnableUserData=false&StartIndex={start}&Limit={PageSize}";
            var page = await GetItemsAsync(baseUrl, apiKey, path, cancellationToken).ConfigureAwait(false);
            shows.AddRange(page.Items.Select(ToShow));
            if (page.Items.Count < PageSize)
                return shows;
        }
    }

    public async Task<JellyfinShow?> GetShowAsync(string baseUrl, string apiKey, string itemId, CancellationToken cancellationToken)
    {
        var path = $"Items?Ids={Uri.EscapeDataString(itemId)}&Fields=ProviderIds&EnableImageTypes=Primary&EnableUserData=false";
        var page = await GetItemsAsync(baseUrl, apiKey, path, cancellationToken).ConfigureAwait(false);
        return page.Items.Count > 0 ? ToShow(page.Items[0]) : null;
    }

    /// <summary>
    /// The given items that Jellyfin still has, by ID. An item Jellyfin does not know is left out. Anything but a
    /// complete reply throws, so a missing item really is gone.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, JellyfinShow>> GetItemsByIdAsync(string baseUrl, string apiKey, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(itemIds.Count, IdsPerRequest);
        var ids = string.Join(',', itemIds.Select(Uri.EscapeDataString));
        var path = $"Items?Ids={ids}&Fields=ProviderIds&EnableImageTypes=Primary&EnableUserData=false&Limit={IdsPerRequest}";
        var page = await GetItemsAsync(baseUrl, apiKey, path, cancellationToken).ConfigureAwait(false);
        if (page.TotalRecordCount > page.Items.Count)
            throw new JsonException($"Jellyfin returned only {page.Items.Count} of {page.TotalRecordCount} items.");

        var items = new Dictionary<string, JellyfinShow>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in page.Items)
            items.TryAdd(item.Id, ToShow(item));
        return items;
    }

    /// <summary>
    /// Every show's specials season, by show ID. Jellyfin filters on the season number, which is several times faster
    /// than listing every season. The number is checked here too, in case a version ignores the filter.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, JellyfinShow>> ListSpecialsAsync(string baseUrl, string apiKey, CancellationToken cancellationToken)
    {
        var specials = new Dictionary<string, JellyfinShow>();
        for (var start = 0; ; start += PageSize)
        {
            var path = $"Items?IncludeItemTypes=Season&Recursive=true&IndexNumber=0&{PageOrder}&Fields=ProviderIds&EnableImageTypes=Primary&EnableUserData=false&StartIndex={start}&Limit={PageSize}";
            var page = await GetItemsAsync(baseUrl, apiKey, path, cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Items)
            {
                if (item is { IndexNumber: 0, SeriesId: { } showId })
                    specials.TryAdd(showId, ToShow(item));
            }

            if (page.Items.Count < PageSize)
                return specials;
        }
    }

    public async Task<IReadOnlyList<JellyfinShow>> ListSeasonsAsync(string baseUrl, string apiKey, string showId, CancellationToken cancellationToken)
    {
        var path = $"Items?ParentId={Uri.EscapeDataString(showId)}&IncludeItemTypes=Season&Fields=ProviderIds&EnableImageTypes=Primary&EnableUserData=false";
        var page = await GetItemsAsync(baseUrl, apiKey, path, cancellationToken).ConfigureAwait(false);
        return page.Items.Select(ToShow).ToArray();
    }

    /// <summary>Jellyfin takes a new image as a base64 body, with the image's own type as the content type.</summary>
    public async Task UploadPrimaryImageAsync(string baseUrl, string apiKey, string itemId, byte[] image, string contentType, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(baseUrl, $"Items/{Uri.EscapeDataString(itemId)}/Images/Primary"));
        Authorize(request, apiKey);
        request.Content = new StringContent(Convert.ToBase64String(image), Encoding.ASCII);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private async Task<ItemsPage> GetItemsAsync(string baseUrl, string apiKey, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(baseUrl, path));
        Authorize(request, apiKey);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var page = await JsonSerializer.DeserializeAsync<ItemsPage>(body, cancellationToken: cancellationToken).ConfigureAwait(false);

        // A reply without a list is an error and not an empty library.
        return page?.Items is null ? throw new JsonException("Jellyfin returned no list of items.") : page;
    }

    private static Uri Url(string baseUrl, string path) => new($"{baseUrl.TrimEnd('/')}/{path}");

    private static void Authorize(HttpRequestMessage request, string apiKey)
        => request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{apiKey}\"");

    private static JellyfinShow ToShow(Item item)
        => new(
            item.Id,
            item.Name ?? string.Empty,
            item.ProviderIds is null ? new Dictionary<string, string>() : new Dictionary<string, string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase),
            item.ImageTags?.GetValueOrDefault("Primary"),
            item.IndexNumber);

    private sealed class ItemsPage
    {
        [JsonPropertyName("Items")]
        public List<Item> Items { get; set; } = null!;

        [JsonPropertyName("TotalRecordCount")]
        public int TotalRecordCount { get; set; }
    }

    private sealed class Item
    {
        [JsonPropertyName("Id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("Name")]
        public string? Name { get; set; }

        [JsonPropertyName("ProviderIds")]
        public Dictionary<string, string>? ProviderIds { get; set; }

        [JsonPropertyName("ImageTags")]
        public Dictionary<string, string>? ImageTags { get; set; }

        [JsonPropertyName("SeriesId")]
        public string? SeriesId { get; set; }

        [JsonPropertyName("IndexNumber")]
        public int? IndexNumber { get; set; }
    }
}
