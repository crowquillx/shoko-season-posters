using System.Globalization;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Jellyfin;

/// <summary>Finds each plan's show among Jellyfin's shows, without going through all of them for every plan.</summary>
internal sealed class JellyfinShowIndex(IReadOnlyList<JellyfinShow> shows)
{
    // Shokofin's provider ID names, which it sets on every show it creates.
    internal const string ShokoGroupProviderId = "Shoko Group";
    internal const string ShokoSeriesProviderId = "Shoko Series";

    private readonly ILookup<string?, JellyfinShow> _byGroup = shows.ToLookup(show => show.ProviderIds.GetValueOrDefault(ShokoGroupProviderId));
    private readonly ILookup<string?, JellyfinShow> _bySeries = shows.ToLookup(show => show.ProviderIds.GetValueOrDefault(ShokoSeriesProviderId));

    /// <summary>
    /// Shows carry their group's ID, and with Shokofin's separate-movies setting a movie's own show carries it as
    /// well. Those movie shows are left out so the group's real show is the one that matches.
    /// </summary>
    public JellyfinShow? Find(ShowPlan plan, IReadOnlySet<int> movieSeriesIds)
    {
        if (plan.GroupId is not { } groupId)
        {
            var standalone = _bySeries[plan.MainSeriesId.ToString(CultureInfo.InvariantCulture)].ToArray();
            return standalone.Length == 1 ? standalone[0] : null;
        }

        var matches = _byGroup[groupId.ToString(CultureInfo.InvariantCulture)].ToArray();
        if (matches.Length <= 1)
            return matches.FirstOrDefault();

        var notMovies = matches
            .Where(show => !(int.TryParse(show.ProviderIds.GetValueOrDefault(ShokoSeriesProviderId), out var seriesId) && movieSeriesIds.Contains(seriesId)))
            .ToArray();
        return notMovies.Length == 1 ? notMovies[0] : null;
    }
}
