using Shoko.SeasonPosters.Imaging;

namespace Shoko.SeasonPosters.Tests;

public class ImageSourceTests
{
    private readonly ManualClock _clock = new();
    private readonly ImageSource _source;

    public ImageSourceTests() => _source = new(_clock);

    [Fact]
    public void WorkingSourceIsGivenTimeToComeBack()
    {
        _source.Answered();
        Assert.Null(_source.Failed(busy: false));
        _clock.Now += TimeSpan.FromSeconds(14);
        Assert.Null(_source.Failed(busy: false));
        Assert.True(_source.CanAsk);

        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromMinutes(1), _source.Failed(busy: false));
        Assert.False(_source.CanAsk);
    }

    [Fact]
    public void AnswerEndsAnOutage()
    {
        _source.Answered();
        _source.Failed(busy: false);
        _clock.Now += TimeSpan.FromSeconds(14);
        _source.Answered();
        _clock.Now += TimeSpan.FromSeconds(14);

        Assert.Null(_source.Failed(busy: false));
    }

    [Fact]
    public void SourceThatStaysAwayIsAskedLessAndLess()
    {
        // A server that never answered gets one more try the first time, and none after that.
        Assert.Null(_source.Failed(busy: false));
        _clock.Now += TimeSpan.FromSeconds(2);
        var waits = new List<double>();
        for (var scan = 0; scan < 8; scan++)
        {
            Assert.True(_source.CanAsk);
            var wait = _source.Failed(busy: false);
            Assert.NotNull(wait);
            Assert.Null(_source.Failed(busy: false));
            waits.Add(wait.Value.TotalMinutes);
            _clock.Now += wait.Value;
        }

        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60], waits);
    }

    [Fact]
    public void BusySourceMayAskForLongWaits()
    {
        Assert.Null(_source.Failed(busy: true));
        _clock.Now += TimeSpan.FromSeconds(30);
        Assert.Null(_source.Failed(busy: true));
        _clock.Now += TimeSpan.FromSeconds(30);
        Assert.Null(_source.Failed(busy: true));
        _clock.Now += TimeSpan.FromSeconds(40);
        Assert.NotNull(_source.Failed(busy: true));
    }

    [Fact]
    public void FailuresFarApartAreNotOneOutage()
    {
        _source.Answered();
        _source.Failed(busy: false);
        _clock.Now += TimeSpan.FromHours(6);

        Assert.Null(_source.Failed(busy: false));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(50);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
