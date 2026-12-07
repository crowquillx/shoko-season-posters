namespace Shoko.SeasonPosters;

/// <summary>
/// Reports one step of a run as its share of the whole, so each step can count from 0 to 100 on its own. Shoko shows
/// a scheduled action's progress on its queue job.
/// </summary>
/// <remarks>
/// Values outside 0 to 100 are clamped, and a value below one already reported is dropped, since parallel work can
/// finish out of order. It is safe to report from several threads.
/// </remarks>
internal sealed class ProgressRange : IProgress<decimal>
{
    private readonly IProgress<decimal>? _parent;
    private readonly decimal _from;
    private readonly decimal _to;
    private readonly Lock _lock = new();
    private decimal _last = -1;

    /// <param name="parent">Where the scaled values go, or null to report nowhere.</param>
    /// <param name="from">The parent's value at 0.</param>
    /// <param name="to">The parent's value at 100.</param>
    public ProgressRange(IProgress<decimal>? parent, decimal from = 0, decimal to = 100)
    {
        _parent = parent;
        _from = from;
        _to = to;
    }

    public void Report(decimal value)
    {
        var scaled = _from + ((_to - _from) * Math.Clamp(value, 0, 100) / 100);
        lock (_lock)
        {
            if (scaled <= _last)
                return;

            _last = scaled;
            _parent?.Report(scaled);
        }
    }

    /// <summary>Reports <paramref name="done"/> of <paramref name="total"/>, or all of it when there is nothing to do.</summary>
    public void Report(int done, int total) => Report(total <= 0 ? 100 : 100m * done / total);

    /// <summary>A step from <paramref name="from"/> to <paramref name="to"/> of this one.</summary>
    public ProgressRange Part(decimal from, decimal to) => new(this, from, to);
}
