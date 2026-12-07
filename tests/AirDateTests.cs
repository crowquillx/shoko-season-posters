using Shoko.Abstractions.Metadata;
using Shoko.SeasonPosters.Library;

namespace Shoko.SeasonPosters.Tests;

public sealed class AirDateTests
{
    [Fact]
    public void AFullDateIsKept()
        => Assert.Equal(new DateOnly(2024, 3, 5), ShokoLibrary.AirDate(new PartialDateOnly(2024, 3, 5)));

    [Fact]
    public void APartialDateCountsFromItsFirstDay()
    {
        Assert.Equal(new DateOnly(2024, 3, 1), ShokoLibrary.AirDate(new PartialDateOnly(2024, 3)));
        Assert.Equal(new DateOnly(2024, 1, 1), ShokoLibrary.AirDate(new PartialDateOnly(2024)));
    }

    [Fact]
    public void NoDateStaysUnknown()
        => Assert.Null(ShokoLibrary.AirDate(null));
}
