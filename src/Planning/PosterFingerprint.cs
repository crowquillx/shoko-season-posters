using System.Numerics;

namespace Shoko.SeasonPosters.Planning;

/// <summary>How much one poster looks like another.</summary>
public enum Likeness
{
    Different,

    /// <summary>The same artwork with different text, language, crop or zoom, such as a textless version.</summary>
    SameArtwork,

    /// <summary>Looks the same at a glance: the same image uploaded twice, re-encoded or resized.</summary>
    SameImage,
}

/// <summary>
/// A tiny grayscale copy of a poster, used to spot the same artwork uploaded as separate images. TMDB often holds a
/// show's key art several times over, in each language and textless, and those images share nothing but their pixels.
/// </summary>
/// <remarks>
/// <para>
/// The thresholds were tuned on real TMDB posters: every same-artwork pair in the sample scored below 0.34, and the
/// closest pair of different artworks, character posters on matching white backgrounds, scored 0.45. An exact
/// re-encode scores about 0.01.
/// </para>
/// <para>
/// A fingerprint holds only its pixels. The grids a comparison needs come to about 29 KB a poster, over thirty times
/// the fingerprint, and a server holds a fingerprint for every poster it has checked until it restarts. So the grids
/// go wherever the caller puts them: on the stack for one comparison, or in a few arrays that
/// <see cref="FingerprintLookalikes"/> reuses while it compares a show's posters with each other.
/// </para>
/// </remarks>
public sealed class PosterFingerprint
{
    public const int Width = 24;
    public const int Height = 36;

    private const int GridWidth = 16;
    private const int GridHeight = 24;
    private const int Cells = GridWidth * GridHeight;
    private const int Bands = 12;
    private const int RowsPerBand = GridHeight / Bands;
    private const int CellsPerBand = RowsPerBand * GridWidth;

    /// <summary>A title or logo usually fills a horizontal band, so the worst bands are left out when comparing artwork.</summary>
    private const int IgnoredBands = 2;
    private const double SameArtworkBelow = 0.40;
    private const double SameImageBelow = 0.12;

    /// <summary>Zooms and offsets tried, since uploads of one artwork are often cropped differently.</summary>
    private static readonly double[] Zooms = [0.9, 0.8];
    private static readonly double[] Offsets = [0, 0.5, 1];

    /// <summary>The whole poster, then each zoomed-in part of it.</summary>
    private static readonly Window[] Windows = [new(1, 0, 0), .. from zoom in Zooms from x in Offsets from y in Offsets select new Window(zoom, x, y)];

    public PosterFingerprint(byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != Width * Height)
            throw new ArgumentException($"A fingerprint has {Width * Height} pixels.", nameof(pixels));

        Pixels = pixels;
    }

    /// <summary>How many numbers <see cref="FillGrids"/> fills.</summary>
    public static int GridsLength { get; } = Windows.Length * Cells;

    /// <summary>Grayscale values, row by row.</summary>
    public byte[] Pixels { get; }

    public static Likeness Compare(PosterFingerprint first, PosterFingerprint second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        Span<float> firstGrids = stackalloc float[GridsLength];
        Span<float> secondGrids = stackalloc float[GridsLength];
        first.FillGrids(firstGrids);
        second.FillGrids(secondGrids);
        return Compare(firstGrids, secondGrids);
    }

    /// <summary>
    /// Compares two posters by the grids <see cref="FillGrids"/> made for them, which is several times quicker than
    /// making the grids again for every poster a poster is compared with.
    /// </summary>
    public static Likeness Compare(ReadOnlySpan<float> firstGrids, ReadOnlySpan<float> secondGrids)
    {
        if (firstGrids.Length != GridsLength || secondGrids.Length != GridsLength)
            throw new ArgumentException($"A poster's grids are {GridsLength} numbers.");

        var firstWhole = firstGrids[..Cells];
        var secondWhole = secondGrids[..Cells];
        Span<double> bands = stackalloc double[Bands];
        for (var band = 0; band < Bands; band++)
            bands[band] = BandDifference(firstWhole, secondWhole, band);
        bands.Sort();
        if (Mean(bands, 0) < SameImageBelow)
            return Likeness.SameImage;
        if (Mean(bands, IgnoredBands) < SameArtworkBelow)
            return Likeness.SameArtwork;

        return ResemblesWithin(firstGrids, secondWhole) || ResemblesWithin(secondGrids, firstWhole) ? Likeness.SameArtwork : Likeness.Different;
    }

    /// <summary>
    /// Fills <paramref name="grids"/>, <see cref="GridsLength"/> long, with what a comparison needs of this poster:
    /// the whole of it and each zoomed-in part, sampled onto the comparison grid.
    /// </summary>
    public void FillGrids(Span<float> grids)
    {
        if (grids.Length != GridsLength)
            throw new ArgumentException($"A poster's grids are {GridsLength} numbers.", nameof(grids));

        for (var index = 0; index < Windows.Length; index++)
            Windows[index].Sample(Pixels, grids.Slice(index * Cells, Cells));
    }

    /// <summary>Whether some zoomed-in part of the poster with <paramref name="widerGrids"/> matches the whole of the other.</summary>
    private static bool ResemblesWithin(ReadOnlySpan<float> widerGrids, ReadOnlySpan<float> tighterWhole)
    {
        for (var index = 1; index < Windows.Length; index++)
        {
            if (IsSameArtwork(widerGrids.Slice(index * Cells, Cells), tighterWhole))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether the mean difference per cell, leaving out the most different bands, is that of the same artwork. Most
    /// grids are nothing alike, which shows within a few bands, so this stops once the bands so far rule a match out.
    /// </summary>
    private static bool IsSameArtwork(ReadOnlySpan<float> first, ReadOnlySpan<float> second)
    {
        // The margin covers the rounding between this running total and the sorted one below, which decides.
        const double RuledOutAbove = (SameArtworkBelow * (Bands - IgnoredBands) * CellsPerBand) + 1e-6;
        Span<double> bands = stackalloc double[Bands];
        Span<double> largest = stackalloc double[IgnoredBands];
        var rest = 0.0;
        for (var band = 0; band < Bands; band++)
        {
            // The new band takes its place among the largest so far, and whichever falls out joins the rest. The
            // final total can only be more than the rest is now.
            var leaving = bands[band] = BandDifference(first, second, band);
            for (var index = 0; index < IgnoredBands; index++)
            {
                if (leaving > largest[index])
                    (leaving, largest[index]) = (largest[index], leaving);
            }

            rest += leaving;
            if (rest > RuledOutAbove)
                return false;
        }

        bands.Sort();
        return Mean(bands, IgnoredBands) < SameArtworkBelow;
    }

    /// <summary>The total difference between two grids over one horizontal band.</summary>
    private static double BandDifference(ReadOnlySpan<float> first, ReadOnlySpan<float> second, int band)
    {
        var from = first.Slice(band * CellsPerBand, CellsPerBand);
        var to = second.Slice(band * CellsPerBand, CellsPerBand);
        var total = 0.0;
        for (var index = 0; index < from.Length; index++)
            total += Math.Abs(from[index] - to[index]);
        return total;
    }

    /// <summary>The mean difference per cell from band totals sorted smallest first, leaving out the <paramref name="ignored"/> largest.</summary>
    private static double Mean(ReadOnlySpan<double> sortedBands, int ignored)
    {
        var total = 0.0;
        for (var band = 0; band < Bands - ignored; band++)
            total += sortedBands[band];
        return total / ((Bands - ignored) * CellsPerBand);
    }

    /// <summary>
    /// Where part of a poster falls on the comparison grid. Each cell blends four neighbouring pixels, and where they
    /// are depends only on the window, so it is worked out once and shared by every fingerprint.
    /// </summary>
    private sealed class Window
    {
        /// <summary>For each grid column, the left pixel of the two it blends, and the share the right one gets.</summary>
        private readonly int[] _left = new int[GridWidth];
        private readonly double[] _rightShare = new double[GridWidth];

        /// <summary>For each grid row, the upper pixel row of the two it blends, and the share the lower one gets.</summary>
        private readonly int[] _upper = new int[GridHeight];
        private readonly double[] _lowerShare = new double[GridHeight];

        /// <param name="zoom">How much of the poster's width and height the window covers, up to 1.</param>
        /// <param name="x">Where the window sits in the width the zoom leaves, from 0 at the left to 1.</param>
        /// <param name="y">Where the window sits in the height the zoom leaves, from 0 at the top to 1.</param>
        public Window(double zoom, double x, double y)
        {
            var width = Width * zoom;
            var height = Height * zoom;
            var left = (Width - width) * x;
            var top = (Height - height) * y;
            for (var column = 0; column < GridWidth; column++)
            {
                var source = left + ((column + 0.5) * width / GridWidth) - 0.5;
                _left[column] = Math.Clamp((int)Math.Floor(source), 0, Width - 2);
                _rightShare[column] = Math.Clamp(source - _left[column], 0, 1);
            }

            for (var row = 0; row < GridHeight; row++)
            {
                var source = top + ((row + 0.5) * height / GridHeight) - 0.5;
                _upper[row] = Math.Clamp((int)Math.Floor(source), 0, Height - 2);
                _lowerShare[row] = Math.Clamp(source - _upper[row], 0, 1);
            }
        }

        /// <summary>Samples the window onto the comparison grid and normalizes its brightness and contrast.</summary>
        public void Sample(ReadOnlySpan<byte> pixels, Span<float> cells)
        {
            var sum = 0.0;
            for (var row = 0; row < GridHeight; row++)
            {
                var upper = pixels.Slice(_upper[row] * Width, Width);
                var lower = pixels.Slice((_upper[row] + 1) * Width, Width);
                var fy = _lowerShare[row];
                var line = cells.Slice(row * GridWidth, GridWidth);
                for (var column = 0; column < line.Length; column++)
                {
                    var x = _left[column];
                    var fx = _rightShare[column];
                    var cell = (float)(
                        (upper[x] * (1 - fx) * (1 - fy))
                        + (upper[x + 1] * fx * (1 - fy))
                        + (lower[x] * (1 - fx) * fy)
                        + (lower[x + 1] * fx * fy));
                    line[column] = cell;
                    sum += cell;
                }
            }

            var mean = (float)(sum / Cells);
            var squares = 0.0;
            foreach (var cell in cells)
            {
                var square = (cell - mean) * (cell - mean);
                squares += square;
            }

            var spread = MathF.Sqrt((float)(squares / Cells));
            if (spread < 1e-3f)
                spread = 1;

            // Several cells at a time gives each cell the same value as one at a time would. The sums above would not.
            var means = new Vector<float>(mean);
            var spreads = new Vector<float>(spread);
            var index = 0;
            for (; index <= Cells - Vector<float>.Count; index += Vector<float>.Count)
                ((new Vector<float>(cells[index..]) - means) / spreads).CopyTo(cells[index..]);
            for (; index < Cells; index++)
                cells[index] = (cells[index] - mean) / spread;
        }
    }
}
