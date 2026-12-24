namespace Shoko.SeasonPosters.Imaging;

/// <summary>
/// When to ask again for something that failed. The wait doubles with each failure in a row, so what stays broken
/// costs little however often a scan runs. It stays well under the six hours between scheduled scans, so each of
/// those asks again.
/// </summary>
/// <param name="At">When it may be asked for again.</param>
/// <param name="Failures">How many times in a row it has failed.</param>
internal readonly record struct RetryLater(DateTimeOffset At, int Failures)
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    public RetryLater AfterFailure(DateTimeOffset now)
    {
        var wait = FirstWait * Math.Pow(2, Math.Min(Failures, 10));
        return new(now + (wait < LongestWait ? wait : LongestWait), Failures + 1);
    }

    /// <summary>A short wait that does not count as a failure.</summary>
    public RetryLater AfterSkip(DateTimeOffset now) => this with { At = now + FirstWait };
}
