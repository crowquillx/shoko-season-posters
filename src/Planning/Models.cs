namespace Shoko.SeasonPosters.Planning;

/// <summary>What to do for later parts that share one TMDB season or movie with an earlier part.</summary>
public enum SplitSeasonPolicy
{
    /// <summary>Use the entry's own AniDB poster: accurate, but low resolution.</summary>
    AniDbPoster,

    /// <summary>Use the next unused TMDB poster: sharp, but it may show the wrong part.</summary>
    NextTmdbPoster,

    /// <summary>Change nothing and wait for a choice on the review page.</summary>
    LeaveForManualChoice,
}

/// <summary>How the show poster relates to the poster of its main season.</summary>
public enum ShowPosterMode
{
    /// <summary>
    /// The main season keeps its season poster, and the show gets the TMDB show poster: uploaded straight to Jellyfin,
    /// and listed for the Silo ShokoAnime plugin. The value keeps its first name so stored settings still load.
    /// </summary>
    JellyfinUpload,

    /// <summary>The main series uses the TMDB show poster, so the show and that season share it.</summary>
    TmdbShowPosterOnMainSeason,

    /// <summary>The main series uses its season poster, so the show and that season share it.</summary>
    SameAsMainSeason,
}

/// <summary>Whether the show's own poster should be textless.</summary>
public enum ShowPosterText
{
    /// <summary>Follow the show poster languages, preferring artwork unlike the seasons'.</summary>
    FollowLanguages,

    /// <summary>
    /// A textless poster first, even another version of a season's artwork, as long as it does not look the same.
    /// Textless artwork unlike every season's comes first.
    /// </summary>
    TextlessFirst,
}

/// <summary>Whether a show's specials season gets a poster of its own.</summary>
public enum SpecialsPosterMode
{
    /// <summary>
    /// The specials season gets a poster unlike its show's other posters: TMDB's own specials poster first, then an
    /// unused season, movie or show poster. Clients otherwise show the main season's poster for it.
    /// </summary>
    OwnPoster,

    /// <summary>Leave the specials season as clients show it, with the main season's poster.</summary>
    LeaveAlone,
}

public enum PosterKind
{
    TmdbSeason,
    TmdbMovie,
    TmdbShow,
    AniDb,

    /// <summary>A poster of a TMDB show's specials season, season 0.</summary>
    TmdbSpecials,

    /// <summary>An image that is not one of the entry's own posters, such as an upload.</summary>
    Other,
}

public enum DecisionReason
{
    /// <summary>Matched one TMDB season.</summary>
    SeasonMatch,

    /// <summary>Matched one TMDB movie.</summary>
    MovieMatch,

    /// <summary>The main season deliberately uses the TMDB show poster.</summary>
    ShowPosterOnMainSeason,

    /// <summary>An earlier part in this show already took the shared TMDB season or movie.</summary>
    SharedWithEarlierPart,

    /// <summary>Episodes spread over TMDB seasons with no clear majority.</summary>
    MixedSeasons,

    /// <summary>One entry links to several TMDB movies.</summary>
    MultipleMovies,

    /// <summary>A movie entry links to a TMDB TV season instead of a movie.</summary>
    MovieLinkedToSeason,

    /// <summary>Only TMDB's specials season matches, and its posters are not specific to the entry.</summary>
    SpecialsOnly,

    /// <summary>No TMDB link for this entry.</summary>
    NoTmdbLink,

    /// <summary>The matched TMDB season or movie has no unused posters, often because its data has not downloaded yet.</summary>
    NoTmdbPosters,

    /// <summary>Every unused TMDB poster for the matched season or movie looks like a poster used elsewhere in the show.</summary>
    LooksLikeAnotherPoster,

    /// <summary>A choice made on the review page.</summary>
    Pinned,

    /// <summary>A preferred poster set outside this plugin, which it will not replace.</summary>
    SetOutsidePlugin,
}

/// <summary>
/// A poster to choose from. RemotePreviewUrl shows one Shoko has not downloaded, and is null for one on disk.
/// ThumbnailUrl is a small version of one on disk at its source, since Shoko only serves the original, and is null
/// when the source has none.
/// </summary>
public sealed record PosterCandidate(
    Guid ImageId,
    Guid UniquenessKey,
    PosterKind Kind,
    string? Language = null,
    int? Width = null,
    int? Height = null,
    double? Rating = null,
    int? Votes = null,
    bool IsAvailable = true,
    string? RemotePreviewUrl = null,
    string? ThumbnailUrl = null);

/// <summary>A TMDB season and how many of the entry's episodes link to it.</summary>
public sealed record SeasonLink(string Key, int Number, int EpisodeCount, string? ShowKey, IReadOnlyList<PosterCandidate> Posters);

public sealed record MovieLink(string Key, string Title, IReadOnlyList<PosterCandidate> Posters);

/// <summary>A linked TMDB show, with its own posters and those of its specials season.</summary>
public sealed record ShowLink(string Key, IReadOnlyList<PosterCandidate> Posters, IReadOnlyList<PosterCandidate>? SpecialsPosters = null);

public sealed record SeriesFacts(
    int Id,
    string Title,
    DateOnly? AirDate,
    bool IsMovieType,
    IReadOnlyList<SeasonLink> Seasons,
    IReadOnlyList<MovieLink> Movies,
    IReadOnlyList<ShowLink> Shows,
    IReadOnlyList<PosterCandidate> AniDbPosters,
    Guid? CurrentPreferredImageId = null,
    Guid? PluginAssignedImageId = null,
    Guid? PinnedImageId = null,
    bool IsTvType = true,
    bool HasSpecials = false);

/// <summary>
/// One show: a Shoko group, or a series that Shokofin makes standalone. Shokofin makes each direct series of a group
/// with sub-groups a show of its own, but Silo makes them one show of the group, so those groups are also planned as
/// a show only Silo sees, marked <paramref name="IsSiloOnly"/>. Its seasons keep the posters planned for their own
/// shows, and only its show and specials posters are chosen.
/// </summary>
public sealed record ShowFacts(
    string Key,
    int? GroupId,
    string Title,
    int MainSeriesId,
    IReadOnlyList<SeriesFacts> Series,
    SplitSeasonPolicy SplitPolicy,
    ShowPosterMode ShowMode,
    Guid? PinnedShowPosterImageId = null,
    ShowPosterText ShowText = ShowPosterText.FollowLanguages,
    SpecialsPosterMode SpecialsMode = SpecialsPosterMode.OwnPoster,
    Guid? PinnedSpecialsPosterImageId = null,
    bool IsSiloOnly = false);

public enum DecisionAction
{
    /// <summary>Make <see cref="SeriesDecision.ImageId"/> the preferred poster.</summary>
    SetPreferred,

    /// <summary>The right poster is already preferred.</summary>
    AlreadySet,

    /// <summary>Leave the entry as it is.</summary>
    LeaveAlone,
}

/// <summary>Another poster in the same show that this one looks like, named by what uses it.</summary>
public sealed record Resemblance(string UsedBy, Likeness Likeness);

/// <summary>Planning settings that apply to every show.</summary>
/// <param name="Languages">Season poster languages, best first.</param>
/// <param name="MinimumSeasonSharePercent">The share of linked episodes that must point at one TMDB season.</param>
/// <param name="ShowLanguages">Show poster languages, best first. Empty uses <paramref name="Languages"/>.</param>
public sealed record PlanOptions(IReadOnlyList<string> Languages, int MinimumSeasonSharePercent, IReadOnlyList<string>? ShowLanguages = null)
{
    public IReadOnlyList<string> ShowPosterLanguages => ShowLanguages is { Count: > 0 } ? ShowLanguages : Languages;
}

public sealed record SeriesDecision(
    int SeriesId,
    string Title,
    bool IsMovieType,
    string Match,
    DecisionReason Reason,
    bool NeedsReview,
    DecisionAction Action,
    Guid? ImageId,
    PosterKind? Kind,
    Guid? CurrentPreferredImageId,
    IReadOnlyList<PosterCandidate> Alternatives,
    IReadOnlyList<Resemblance> LooksLike);

public sealed record ShowPlan(
    string Key,
    int? GroupId,
    string Title,
    int MainSeriesId,
    SplitSeasonPolicy SplitPolicy,
    ShowPosterMode ShowMode,
    Guid? JellyfinPosterImageId,
    IReadOnlyList<SeriesDecision> Series,
    IReadOnlyList<PosterCandidate> ShowPosterAlternatives,
    ShowPosterChoice? ShowPoster = null,
    ShowPosterText ShowText = ShowPosterText.FollowLanguages,
    bool IsSiloOnly = false,
    bool HasSpecials = false,
    SpecialsPosterMode SpecialsMode = SpecialsPosterMode.OwnPoster,
    Guid? SpecialsPosterImageId = null,
    ShowPosterChoice? SpecialsPoster = null,
    IReadOnlyList<PosterCandidate>? SpecialsPosterAlternatives = null)
{
    public bool NeedsReview => Series.Any(item => item.NeedsReview) || ShowPoster?.NeedsReview == true;
}

/// <summary>Why the show has the own poster it has, for the review page.</summary>
/// <param name="Source">Where the poster comes from, such as "TMDB show poster".</param>
/// <param name="IsPinned">Chosen on the review page.</param>
/// <param name="NeedsReview">Every candidate looked the same as a poster already used in the show.</param>
/// <param name="LooksLike">The show's other posters that this one looks like.</param>
public sealed record ShowPosterChoice(string Source, bool IsPinned, bool NeedsReview, IReadOnlyList<Resemblance> LooksLike);
