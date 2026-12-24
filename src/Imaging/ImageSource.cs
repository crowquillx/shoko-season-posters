namespace Shoko.SeasonPosters.Imaging;

/// <summary>
/// Notes whether one image server answers. A short outage is waited out, but once a server has gone too long without
/// a single useful answer it is left alone for a while, so a scan never waits out thousands of downloads one by one.
/// </summary>
/// <remarks>It is safe to use from several threads.</remarks>
internal sealed class ImageSource(TimeProvider clock)
{
    /// <summary>How long a server that was answering may be out of reach.</summary>
    private static readonly TimeSpan OutagePatience = TimeSpan.FromSeconds(15);

    /// <summary>How long a server may do nothing but turn requests away, since it can ask for waits of its own.</summary>
    private static readonly TimeSpan BusyPatience = TimeSpan.FromSeconds(100);

    /// <summary>
    /// The same for a server that has yet to answer, or that is still busy after being left alone: enough for one more
    /// try, so a single dropped connection does not end a scan.
    /// </summary>
    private static readonly TimeSpan ShortPatience = TimeSpan.FromSeconds(1);

    /// <summary>Failures further apart than this are separate troubles.</summary>
    private static readonly TimeSpan SeparateFailures = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private bool _works;
    private DateTimeOffset _failingSince;
    private DateTimeOffset? _lastFailure;
    private RetryLater _retry;

    /// <summary>False while the server is left alone.</summary>
    public bool CanAsk
    {
        get
        {
            lock (_lock)
                return clock.GetUtcNow() >= _retry.At;
        }
    }

    /// <summary>Whether the server has not answered since it was last left alone, so it is likely still away.</summary>
    public bool IsDoubtful
    {
        get
        {
            lock (_lock)
                return _retry.Failures > 0;
        }
    }

    /// <summary>The server gave an image, or said for certain that it has none.</summary>
    public void Answered()
    {
        lock (_lock)
        {
            _works = true;
            _lastFailure = null;
            _retry = default;
        }
    }

    /// <summary>
    /// The server could not be reached, or with <paramref name="busy"/> it answered that it cannot help now. Returns
    /// how long it will be left alone when this failure was one too many, or null.
    /// </summary>
    public TimeSpan? Failed(bool busy)
    {
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            if (now < _retry.At)
                return null;

            if (_lastFailure is not { } last || now - last > SeparateFailures)
                _failingSince = now;
            _lastFailure = now;

            // A server that is still away after being left alone gets no more time, so a server without internet does
            // not hold up each scan that checks. One that is busy from the start does exist, so it gets the full time.
            var patience = (busy, _retry.Failures > 0) switch
            {
                (true, false) => BusyPatience,
                (true, true) => ShortPatience,
                (false, false) => _works ? OutagePatience : ShortPatience,
                (false, true) => TimeSpan.Zero,
            };
            if (now - _failingSince < patience)
                return null;

            _works = false;
            _lastFailure = null;
            _retry = _retry.AfterFailure(now);
            return _retry.At - now;
        }
    }
}
