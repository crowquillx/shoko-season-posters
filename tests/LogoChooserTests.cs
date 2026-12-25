using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Tests;

public sealed class LogoChooserTests
{
    private static readonly Guid Japanese = Guid.NewGuid();
    private static readonly Guid English = Guid.NewGuid();
    private static readonly Guid EnglishNotDownloaded = Guid.NewGuid();
    private static readonly Guid Textless = Guid.NewGuid();

    [Fact]
    public void TheFirstLanguageWinsOverShokosDefault()
    {
        LogoCandidate[] candidates = [new(Japanese, "ja", true), new(EnglishNotDownloaded, "en", false), new(English, "en", true)];

        Assert.Equal(English, LogoChooser.Choose(candidates, ["en", "none"]));
    }

    [Fact]
    public void LaterLanguagesAreUsedInOrder()
    {
        LogoCandidate[] candidates = [new(Japanese, "ja", true), new(Textless, null, true)];

        Assert.Equal(Textless, LogoChooser.Choose(candidates, ["en", "none"]));
        Assert.Equal(Japanese, LogoChooser.Choose(candidates, ["en", "ja", "none"]));
    }

    [Fact]
    public void ALogoInNoListedLanguageIsNeverChosen()
    {
        Assert.Null(LogoChooser.Choose([new(Japanese, "ja", true)], ["en"]));
        Assert.Null(LogoChooser.Choose([new(English, "EN", true)], []));
    }

    [Fact]
    public void ASeriesWithoutAPreferredLogoGetsTheBestOne()
        => Assert.Equal(English, LogoChooser.Decide(null, null, English));

    [Fact]
    public void ALogoSomeoneElsePickedStays()
        => Assert.Null(LogoChooser.Decide(Japanese, null, English));

    [Fact]
    public void ThePluginsOwnEarlierChoiceIsReplaced()
        => Assert.Equal(English, LogoChooser.Decide(Textless, Textless, English));

    [Fact]
    public void NothingChangesWithoutABetterLogo()
    {
        Assert.Null(LogoChooser.Decide(English, English, English));
        Assert.Null(LogoChooser.Decide(Textless, Textless, null));
        Assert.Null(LogoChooser.Decide(null, null, null));
    }
}
