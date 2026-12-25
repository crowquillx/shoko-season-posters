namespace Shoko.SeasonPosters.Tests;

public sealed class ProgressRangeTests
{
    internal sealed class Recorder : IProgress<decimal>
    {
        public List<decimal> Values { get; } = [];

        public void Report(decimal value) => Values.Add(value);
    }

    [Fact]
    public void APartIsScaledIntoItsShareOfTheWhole()
    {
        var recorder = new Recorder();
        var scan = new ProgressRange(recorder).Part(0, 60);

        scan.Report(0);
        scan.Report(50);
        scan.Report(100);

        Assert.Equal([0m, 30m, 60m], recorder.Values);
    }

    [Fact]
    public void NestedPartsScaleThroughEachOther()
    {
        var recorder = new Recorder();
        var round = new ProgressRange(recorder).Part(0, 90).Part(80, 96);

        round.Report(50);

        Assert.Equal([79.2m], recorder.Values);
    }

    [Fact]
    public void ValuesOnlyGoUpAndStayInRange()
    {
        var recorder = new Recorder();
        var progress = new ProgressRange(recorder);

        progress.Report(40);
        progress.Report(30);
        progress.Report(40);
        progress.Report(250);
        progress.Report(-5);

        Assert.Equal([40m, 100m], recorder.Values);
    }

    [Fact]
    public void CountsReportTheirShareAndNothingToDoIsDone()
    {
        var recorder = new Recorder();
        new ProgressRange(recorder).Report(1, 4);
        new ProgressRange(recorder).Report(0, 0);

        Assert.Equal([25m, 100m], recorder.Values);
    }

    [Fact]
    public void WithoutAParentNothingIsReported()
        => new ProgressRange(null).Part(10, 20).Report(50);
}
