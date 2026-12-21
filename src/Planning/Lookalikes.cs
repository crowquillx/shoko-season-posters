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
/// Compares posters by their fingerprints. A poster without a fingerprint yet counts as different, and is listed in
/// <see cref="Missing"/> so the caller can fingerprint it and plan again.
/// </summary>
public sealed class FingerprintLookalikes(Func<Guid, PosterFingerprint?> find, LookalikePolicy policy) : ILookalikes
{
    /// <summary>
    /// How many posters' grids are kept at once, at about 29 KB each. Posters are compared within a show, so this
    /// covers nearly every show whole, and a larger show only makes some of its grids again.
    /// </summary>
    private const int GridsKept = 64;

    private readonly Dictionary<(Guid, Guid), Likeness> _compared = [];
    private readonly Dictionary<Guid, Guid> _missing = [];
    private readonly Dictionary<Guid, float[]> _grids = [];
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

        var pair = first.UniquenessKey.CompareTo(second.UniquenessKey) < 0
            ? (first.UniquenessKey, second.UniquenessKey)
            : (second.UniquenessKey, first.UniquenessKey);
        if (!_compared.TryGetValue(pair, out var likeness))
        {
            var a = Find(first);
            var b = Find(second);
            if (a is null || b is null)
                return Likeness.Different;

            // Make room for both before taking either, so the second cannot take the first's array.
            if (_grids.Count > GridsKept - 2)
            {
                foreach (var grids in _grids.Values)
                    _spareGrids.Push(grids);
                _grids.Clear();
            }

            likeness = _compared[pair] = PosterFingerprint.Compare(Grids(first.UniquenessKey, a), Grids(second.UniquenessKey, b));
        }

        return policy is LookalikePolicy.AvoidSameImageOnly && likeness is Likeness.SameArtwork ? Likeness.Different : likeness;
    }

    public bool IsKnown(PosterCandidate poster)
    {
        ArgumentNullException.ThrowIfNull(poster);
        return policy is LookalikePolicy.Off || Find(poster) is not null;
    }

    private float[] Grids(Guid key, PosterFingerprint fingerprint)
    {
        if (!_grids.TryGetValue(key, out var grids))
        {
            grids = _spareGrids.Count > 0 ? _spareGrids.Pop() : new float[PosterFingerprint.GridsLength];
            fingerprint.FillGrids(grids);
            _grids[key] = grids;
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
