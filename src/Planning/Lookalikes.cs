namespace Shoko.SeasonPosters.Planning;

/// <summary>Which posters count as lookalikes that the planner keeps apart within a show.</summary>
public enum LookalikePolicy
{
    /// <summary>
    /// Avoid the same artwork, even with different text. A textless or other-language version is used only when
    /// nothing else is left.
    /// </summary>
    AvoidSameArtwork,

    /// <summary>Avoid only images that look the same. Textless and other-language versions count as different.</summary>
    AvoidSameImageOnly,

    /// <summary>Only the image itself counts as a duplicate, as before lookalikes were detected.</summary>
    Off,
}

/// <summary>Tells the planner how much two posters look alike.</summary>
public interface ILookalikes
{
    Likeness Compare(PosterCandidate first, PosterCandidate second);

    /// <summary>Whether the poster can be compared yet. Asking about one that cannot queues it to be fingerprinted.</summary>
    bool IsKnown(PosterCandidate poster);
}

/// <summary>Treats every pair of different images as different.</summary>
public sealed class NoLookalikes : ILookalikes
{
    public static readonly NoLookalikes Instance = new();

    private NoLookalikes()
    {
    }

    public Likeness Compare(PosterCandidate first, PosterCandidate second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return first.UniquenessKey == second.UniquenessKey ? Likeness.SameImage : Likeness.Different;
    }

    public bool IsKnown(PosterCandidate poster) => true;
}

/// <summary>
/// The comparisons one scan makes, so each of its planning rounds only makes the new ones, and those an earlier scan
/// left. Used by one thread at a time, but what <see cref="Keep"/> returns never changes, so any number can start from it.
/// </summary>
/// <remarks>
/// A comparison is found by the two fingerprints themselves and not by their posters' keys. A poster that is
/// fingerprinted again gets a new fingerprint, so what was found for its old one is never used for it.
/// </remarks>
public sealed class PosterComparisons(IReadOnlyDictionary<(PosterFingerprint, PosterFingerprint), Likeness>? earlier = null)
{
    /// <summary>
    /// The most comparisons kept between scans, at about 36 bytes each: 9 MB in all. A library of a thousand entries
    /// needs about 5,000. Any more are made again by the next scan.
    /// </summary>
    internal const int MostKept = 250_000;

    private readonly Dictionary<(PosterFingerprint, PosterFingerprint), Likeness> _used = [];

    /// <summary>How many comparisons had to be made, for tests.</summary>
    internal int Made { get; private set; }

    internal bool TryGet((PosterFingerprint, PosterFingerprint) pair, out Likeness likeness)
    {
        if (_used.TryGetValue(pair, out likeness))
            return true;
        if (earlier is null || !earlier.TryGetValue(pair, out likeness))
            return false;

        _used[pair] = likeness;
        return true;
    }

    internal void Add((PosterFingerprint, PosterFingerprint) pair, Likeness likeness)
    {
        _used[pair] = likeness;
        Made++;
    }

    /// <summary>
    /// Returns the comparisons this scan used, for the next one to start from. Leaving out the others keeps posters
    /// that are no longer compared from adding up.
    /// </summary>
    public IReadOnlyDictionary<(PosterFingerprint, PosterFingerprint), Likeness> Keep()
    {
        // Sized to fit, without the spare room a growing dictionary has.
        var kept = new Dictionary<(PosterFingerprint, PosterFingerprint), Likeness>(Math.Min(_used.Count, MostKept));
        foreach (var (pair, likeness) in _used.Take(MostKept))
            kept.Add(pair, likeness);
        return kept;
    }
}

/// <summary>
/// Compares posters by their fingerprints. A poster without a fingerprint yet counts as different, and is listed in
/// <see cref="Missing"/> so the caller can fingerprint it and plan again.
/// </summary>
/// <param name="find">Finds a poster's fingerprint by its uniqueness key.</param>
/// <param name="policy">What counts as a lookalike. Comparisons are kept as they were before this is applied.</param>
/// <param name="comparisons">Where to keep comparisons, or null to keep them only here.</param>
public sealed class FingerprintLookalikes(Func<Guid, PosterFingerprint?> find, LookalikePolicy policy, PosterComparisons? comparisons = null) : ILookalikes
{
    /// <summary>
    /// How many posters' grids are kept at once, at about 29 KB each: 15 MB in all, for as long as one planning round
    /// takes. Every poster considered for a show is compared with every one in use there, so a show with more in use
    /// than this makes nearly all of its grids again for each poster it considers.
    /// </summary>
    internal int GridsKept { get; init; } = 512;

    private readonly PosterComparisons _comparisons = comparisons ?? new();
    private readonly Dictionary<Guid, Guid> _missing = [];
    private readonly Dictionary<PosterFingerprint, float[]> _grids = [];
    private readonly Stack<float[]> _spareGrids = [];

    /// <summary>Posters that were compared without a fingerprint, as uniqueness key to image ID.</summary>
    public IReadOnlyDictionary<Guid, Guid> Missing => _missing;

    public Likeness Compare(PosterCandidate first, PosterCandidate second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.UniquenessKey == second.UniquenessKey)
            return Likeness.SameImage;
        if (policy is LookalikePolicy.Off)
            return Likeness.Different;

        var a = Find(first);
        var b = Find(second);
        if (a is null || b is null)
            return Likeness.Different;

        var pair = first.UniquenessKey.CompareTo(second.UniquenessKey) < 0 ? (a, b) : (b, a);
        if (!_comparisons.TryGet(pair, out var likeness))
        {
            // Make room for both before taking either, so the second cannot take the first's array.
            if (_grids.Count > GridsKept - 2)
            {
                foreach (var grids in _grids.Values)
                    _spareGrids.Push(grids);
                _grids.Clear();
            }

            likeness = PosterFingerprint.Compare(Grids(a), Grids(b));
            _comparisons.Add(pair, likeness);
        }

        return policy is LookalikePolicy.AvoidSameImageOnly && likeness is Likeness.SameArtwork ? Likeness.Different : likeness;
    }

    public bool IsKnown(PosterCandidate poster)
    {
        ArgumentNullException.ThrowIfNull(poster);
        return policy is LookalikePolicy.Off || Find(poster) is not null;
    }

    private float[] Grids(PosterFingerprint fingerprint)
    {
        if (!_grids.TryGetValue(fingerprint, out var grids))
        {
            grids = _spareGrids.Count > 0 ? _spareGrids.Pop() : new float[PosterFingerprint.GridsLength];
            fingerprint.FillGrids(grids);
            _grids[fingerprint] = grids;
        }

        return grids;
    }

    private PosterFingerprint? Find(PosterCandidate poster)
    {
        var fingerprint = find(poster.UniquenessKey);
        if (fingerprint is null)
            _missing.TryAdd(poster.UniquenessKey, poster.ImageId);
        return fingerprint;
    }
}
