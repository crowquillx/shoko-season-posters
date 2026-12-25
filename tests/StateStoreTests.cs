using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shoko.SeasonPosters.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void ChoicesSurviveARestart()
    {
        var path = Path.Combine(_directory, "nested", "state.json");
        var image = Guid.NewGuid();
        new StateStore(path).Update(state =>
        {
            state.Pins[4] = image;
            state.Assigned[5] = image;
            state.Shows["group:1"] = new ShowSettings { PinnedShowPosterImageId = image };
            return (true, true);
        });

        var reloaded = new StateStore(path);

        Assert.Equal(image, reloaded.Read(state => state.Pins[4]));
        Assert.Equal(image, reloaded.Read(state => state.Assigned[5]));
        Assert.Equal(image, reloaded.Read(state => state.Shows["group:1"].PinnedShowPosterImageId));
    }

    [Fact]
    public void EnumsAreStoredByNameSoReorderingThemCannotChangeAChoice()
    {
        var path = Path.Combine(_directory, "state.json");
        new StateStore(path).Update(state =>
        {
            state.Shows["group:1"] = new ShowSettings { SplitPolicy = Planning.SplitSeasonPolicy.NextTmdbPoster };
            return (true, true);
        });

        Assert.Contains("NextTmdbPoster", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(Planning.SplitSeasonPolicy.NextTmdbPoster, new StateStore(path).Read(state => state.Shows["group:1"].SplitPolicy));
    }

    [Fact]
    public void NothingIsWrittenWhenNothingChanged()
    {
        var path = Path.Combine(_directory, "state.json");

        new StateStore(path).Update(_ => (true, false));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ShowPostersSurviveARestart()
    {
        var path = Path.Combine(_directory, "state.json");
        var image = Guid.NewGuid();
        new StateStore(path).Update(state =>
        {
            state.ShowPosters["group:933"] = new AppliedShowPoster { GroupId = 933, MainSeriesId = 102, ImageId = image };
            return (true, true);
        });

        var record = new StateStore(path).Read(state => state.ShowPosters["group:933"]);

        Assert.Equal((933, 102, image), (record.GroupId, record.MainSeriesId, record.ImageId));
    }

    [Fact]
    public void ARecordedPosterIsOnDiskWithoutSavingTheWholeState()
    {
        var store = Saved();
        var before = File.ReadAllText(StatePath);

        store.Record(state => state.Assigned[5] = Image(5));
        store.Record(state => state.AssignedLogos[6] = Image(6));
        store.Record(state => state.Uploads["group:7"] = new JellyfinUpload { ItemId = "item", ImageId = Image(7), Tag = "tag" });

        Assert.Equal(before, File.ReadAllText(StatePath));
        Assert.Equal(Image(5), store.Read(state => state.Assigned[5]));
        var reloaded = new StateStore(StatePath);
        Assert.Equal(Image(1), reloaded.Read(state => state.Pins[1]));
        Assert.Equal(Image(5), reloaded.Read(state => state.Assigned[5]));
        Assert.Equal(Image(6), reloaded.Read(state => state.AssignedLogos[6]));
        Assert.Equal(("item", Image(7), "tag"), reloaded.Read(state => (state.Uploads["group:7"].ItemId, state.Uploads["group:7"].ImageId, state.Uploads["group:7"].Tag)));
    }

    [Fact]
    public void EveryRecordedEntrySurvivesACrashAtAnyPoint()
    {
        var store = Saved();
        for (var id = 1; id <= (2 * StateStore.MaxRecent) + 3; id++)
        {
            store.Record(state => state.Assigned[id] = Image(id));

            // Load a copy, since loading tidies the files up.
            var copy = CopyFiles();
            Assert.Equal(Enumerable.Range(1, id), new StateStore(copy).Read(state => state.Assigned.Keys.Order().ToArray()));
            Assert.True(JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement.GetProperty("Assigned").EnumerateObject().Count() > id - StateStore.MaxRecent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAFlushOrARestartTheStateFileHoldsEverything(bool restart)
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));

        if (restart)
            new StateStore(StatePath).Read(_ => true);
        else
            store.Flush();

        Assert.False(File.Exists(RecentPath));
        Assert.Contains(Image(5).ToString(), File.ReadAllText(StatePath), StringComparison.Ordinal);
    }

    [Fact]
    public void EntriesLeftBehindByACrashAfterAFullSaveDoNotReplaceNewerOnes()
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));
        var left = File.ReadAllText(RecentPath);
        store.Update(state => (true, (state.Assigned[5] = Image(6)) != default));
        Assert.False(File.Exists(RecentPath));
        File.WriteAllText(RecentPath, left);

        Assert.Equal(Image(6), new StateStore(StatePath).Read(state => state.Assigned[5]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EntriesAreNotAddedToARestoredOrDeletedStateFile(bool delete)
    {
        var store = Saved();
        var backup = File.ReadAllText(StatePath);
        store.Update(state => (true, (state.Assigned[4] = Image(4)) != default));
        store.Record(state => state.Assigned[5] = Image(5));

        if (delete)
            File.Delete(StatePath);
        else
            File.WriteAllText(StatePath, backup);

        Assert.Empty(new StateStore(StatePath).Read(state => state.Assigned.Keys.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordingSavesEverythingWhenTheStateFileChangedMeanwhile(bool delete)
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));
        if (delete)
            File.Delete(StatePath);
        else
            File.WriteAllText(StatePath, "{}");

        store.Record(state => state.Assigned[6] = Image(6));

        Assert.Equal([5, 6], new StateStore(StatePath).Read(state => state.Assigned.Keys.Order().ToArray()));
        Assert.Equal(Image(1), new StateStore(StatePath).Read(state => state.Pins[1]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB12")]
    [InlineData("not a hash\n{\"Assigned\":{}}\n")]
    public void AFileOfRecentEntriesWithoutTheRightHashIsIgnored(string text)
    {
        Saved();
        File.WriteAllText(RecentPath, text);

        Assert.Equal(Image(1), new StateStore(StatePath).Read(state => state.Pins[1]));
    }

    [Fact]
    public void ALastLineCutOffAnywhereOnlyLosesItself()
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));
        var whole = new FileInfo(RecentPath).Length;
        store.Record(state => state.Assigned[6] = Image(6));
        var state = File.ReadAllText(StatePath);
        var recent = File.ReadAllBytes(RecentPath);

        for (var length = whole; length < recent.Length - 1; length++)
        {
            File.WriteAllText(StatePath, state);
            File.WriteAllBytes(RecentPath, recent[..(int)length]);
            var reloaded = new StateStore(StatePath);
            Assert.Equal([5], reloaded.Read(state => state.Assigned.Keys.ToArray()));

            reloaded.Record(state => state.Assigned[7] = Image(7));
            Assert.Equal([5, 7], new StateStore(StatePath).Read(state => state.Assigned.Keys.Order().ToArray()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordingSavesEverythingWhenTheRecentEntriesChangedMeanwhile(bool delete)
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));
        if (delete)
            File.Delete(RecentPath);
        else
            File.AppendAllText(RecentPath, "{");

        store.Record(state => state.Assigned[6] = Image(6));

        Assert.Equal([5, 6], new StateStore(StatePath).Read(state => state.Assigned.Keys.Order().ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEntryThatCouldNotBeWrittenIsWrittenWithTheNextOne(bool first)
    {
        var store = Saved();
        if (!first)
            store.Record(state => state.Assigned[4] = Image(4));
        var before = first ? null : File.ReadAllBytes(RecentPath);
        File.Delete(RecentPath);
        Directory.CreateDirectory(RecentPath);
        Directory.CreateDirectory(StatePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => store.Record(state => state.Assigned[5] = Image(5)));
        Directory.Delete(StatePath + ".tmp");
        Directory.Delete(RecentPath);
        if (before is not null)
            File.WriteAllBytes(RecentPath, before);

        store.Record(state => state.Assigned[6] = Image(6));

        Assert.Equal(first ? [5, 6] : [4, 5, 6], new StateStore(StatePath).Read(state => state.Assigned.Keys.Order().ToArray()));
    }

    [Fact]
    public void RecordingSavesEverythingWhenTheRecentEntriesCannotBeWritten()
    {
        var store = Saved();
        Directory.CreateDirectory(RecentPath);

        store.Record(state => state.Assigned[5] = Image(5));

        Directory.Delete(RecentPath);
        Assert.Equal(Image(5), new StateStore(StatePath).Read(state => state.Assigned[5]));
    }

    [Fact]
    public void AFlushSavesAnEntryThatCouldNotBeWritten()
    {
        var store = Saved();
        Directory.CreateDirectory(RecentPath);
        Directory.CreateDirectory(StatePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => store.Record(state => state.Assigned[5] = Image(5)));
        Directory.Delete(StatePath + ".tmp");
        Directory.Delete(RecentPath);

        store.Flush();

        Assert.Equal(Image(5), new StateStore(StatePath).Read(state => state.Assigned[5]));
    }

    [Fact]
    public void ARemovedUploadStaysRemovedWhenTheStateIsAsItWasBefore()
    {
        var store = Saved();
        store.Record(state => state.Uploads["group:7"] = new JellyfinUpload { ItemId = "item", ImageId = Image(7), Tag = "tag" });
        var left = File.ReadAllText(RecentPath);
        store.Update(state => (true, state.Uploads.Remove("group:7")));

        // As if the file could not be deleted.
        File.WriteAllText(RecentPath, left);

        Assert.Empty(new StateStore(StatePath).Read(state => state.Uploads.Keys.ToArray()));
    }

    [Theory]
    [InlineData("state.json")]
    [InlineData("state.recent.jsonl")]
    public void AFileThatCannotBeReadIsNamedInTheLog(string name)
    {
        var path = Path.Combine(_directory, "state.json");
        var store = new StateStore(path);
        store.Update(state => (true, (state.Pins[1] = Guid.NewGuid()) != Guid.Empty));
        store.Record(state => state.Assigned[2] = Guid.NewGuid());
        var log = new ErrorLog();
        var reloaded = new StateStore(path, log);

        using (new FileStream(Path.Combine(_directory, name), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => reloaded.Read(state => state.Assigned.Count));

        Assert.EndsWith(name, Assert.Single(log.Paths), StringComparison.Ordinal);
        Assert.Equal(1, reloaded.Read(state => state.Assigned.Count));
    }

    [Fact]
    public void ACorruptStateFileIsNamedInTheLogAndLeftAsItIs()
    {
        var path = Path.Combine(_directory, "state.json");
        File.WriteAllText(path, "{ \"Pins\": ");
        var log = new ErrorLog();
        var store = new StateStore(path, log);

        Assert.Throws<JsonException>(() => store.Read(state => state.Assigned.Count));

        Assert.Equal(path, Assert.Single(log.Paths));
        Assert.Equal("{ \"Pins\": ", File.ReadAllText(path));
    }

    [Fact]
    public void AStateFileFromAnOlderVersionIsReadAndAddedTo()
    {
        File.WriteAllText(StatePath, $$"""{ "Assigned": { "4": "{{Image(4)}}" } }""");

        new StateStore(StatePath).Record(state => state.Assigned[5] = Image(5));

        Assert.True(File.Exists(RecentPath));
        Assert.Equal([4, 5], new StateStore(StatePath).Read(state => state.Assigned.Keys.Order().ToArray()));
    }

    [Fact]
    public void AChoiceThatCouldNotBeSavedIsSavedWithTheNextRecordedEntry()
    {
        var store = Saved();
        Directory.CreateDirectory(StatePath + ".tmp");
        Assert.ThrowsAny<Exception>(() => store.Update(state => (true, (state.Pins[2] = Image(2)) != default)));
        Directory.Delete(StatePath + ".tmp");

        store.Record(state => state.Assigned[6] = Image(6));

        Assert.Equal(Image(2), new StateStore(StatePath).Read(state => state.Pins[2]));
    }

    [Fact]
    public void AFailedFlushLosesNothing()
    {
        var store = Saved();
        store.Record(state => state.Assigned[5] = Image(5));
        Directory.CreateDirectory(StatePath + ".tmp");

        store.Flush();

        Assert.Equal(Image(5), new StateStore(StatePath).Read(state => state.Assigned[5]));
        Directory.Delete(StatePath + ".tmp");
        store.Flush();
        Assert.False(File.Exists(RecentPath));
        Assert.Equal(Image(5), new StateStore(StatePath).Read(state => state.Assigned[5]));
    }

    [Fact]
    public void AnAppliedShowRecordsItsOwnPoster()
    {
        var image = Guid.NewGuid();
        var records = new Dictionary<string, AppliedShowPoster>();

        var changed = ShowPosterRecords.Update(records, [Show("group:5", 5, image)], new HashSet<Guid> { image });

        Assert.True(changed);
        Assert.Equal((5, 7, image), (records["group:5"].GroupId, records["group:5"].MainSeriesId, records["group:5"].ImageId));
        Assert.False(ShowPosterRecords.Update(records, [Show("group:5", 5, image)], new HashSet<Guid> { image }));
    }

    [Fact]
    public void AShowThatSharesItsMainSeasonPosterIsForgotten()
    {
        var records = new Dictionary<string, AppliedShowPoster>
        {
            ["group:5"] = new() { GroupId = 5, MainSeriesId = 7, ImageId = Guid.NewGuid() },
        };

        var changed = ShowPosterRecords.Update(records, [Show("group:5", 5, null)], new HashSet<Guid>());

        Assert.True(changed);
        Assert.Empty(records);
    }

    [Fact]
    public void APosterThatCouldNotBeDownloadedKeepsTheEarlierRecord()
    {
        var earlier = Guid.NewGuid();
        var records = new Dictionary<string, AppliedShowPoster>
        {
            ["group:5"] = new() { GroupId = 5, MainSeriesId = 7, ImageId = earlier },
        };

        var changed = ShowPosterRecords.Update(records, [Show("group:5", 5, Guid.NewGuid())], new HashSet<Guid>());

        Assert.False(changed);
        Assert.Equal(earlier, records["group:5"].ImageId);
    }

    [Fact]
    public void ShowsOutsideTheAppliedSetAreLeftAlone()
    {
        var other = new AppliedShowPoster { GroupId = 9, MainSeriesId = 90, ImageId = Guid.NewGuid() };
        var records = new Dictionary<string, AppliedShowPoster> { ["group:9"] = other };
        var image = Guid.NewGuid();

        ShowPosterRecords.Update(records, [Show("group:5", 5, image)], new HashSet<Guid> { image });

        Assert.Same(other, records["group:9"]);
        Assert.Equal(2, records.Count);
    }

    [Fact]
    public void ASpecialsPosterIsRecordedEvenWithoutAShowPoster()
    {
        var specials = Guid.NewGuid();
        var records = new Dictionary<string, AppliedShowPoster>();

        ShowPosterRecords.Update(records, [Show("group:5", 5, null) with { SpecialsPosterImageId = specials }], new HashSet<Guid> { specials });

        Assert.Null(records["group:5"].ImageId);
        Assert.Equal(specials, records["group:5"].SpecialsImageId);
    }

    [Fact]
    public void ASpecialsPosterThatCouldNotBeDownloadedKeepsTheEarlierOne()
    {
        var show = Guid.NewGuid();
        var earlier = Guid.NewGuid();
        var records = new Dictionary<string, AppliedShowPoster>
        {
            ["group:5"] = new() { GroupId = 5, MainSeriesId = 7, ImageId = show, SpecialsImageId = earlier },
        };

        ShowPosterRecords.Update(records, [Show("group:5", 5, show) with { SpecialsPosterImageId = Guid.NewGuid() }], new HashSet<Guid> { show });

        Assert.Equal(earlier, records["group:5"].SpecialsImageId);
    }

    private string StatePath => Path.Combine(_directory, "state.json");

    private string RecentPath => Path.Combine(_directory, "state.recent.jsonl");

    private static Guid Image(int number) => new(number, 0, 0, new byte[8]);

    /// <summary>A store whose state file exists and holds one choice.</summary>
    private StateStore Saved()
    {
        var store = new StateStore(StatePath);
        store.Update(state => (true, (state.Pins[1] = Image(1)) != default));
        return store;
    }

    private string CopyFiles()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "copy")).FullName;
        File.Delete(Path.Combine(folder, "state.recent.jsonl"));
        foreach (var path in Directory.GetFiles(_directory))
            File.Copy(path, Path.Combine(folder, Path.GetFileName(path)), overwrite: true);
        return Path.Combine(folder, "state.json");
    }

    private static Planning.ShowPlan Show(string key, int? groupId, Guid? showPoster)
        => new(key, groupId, "Show", 7, Planning.SplitSeasonPolicy.AniDbPoster, Planning.ShowPosterMode.JellyfinUpload, showPoster, [], []);

    private sealed class ErrorLog : ILogger
    {
        public List<string> Paths { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel is LogLevel.Error && state is IEnumerable<KeyValuePair<string, object?>> values)
                Paths.Add($"{values.First(value => value.Key == "Path").Value}");
        }
    }
}
