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
/// A fingerprint holds only its pixels, and a comparison works out the grids it needs on the stack. Kept, the grids
/// come to about 29 KB a poster, over thirty times the fingerprint, and a server holds a fingerprint for every poster
/// it has checked until it restarts.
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

    /// <summary>A title or logo usually fills a horizontal band, so the worst bands are left out when comparing artwork.</summary>
    private const int IgnoredBands = 2;
    private const double SameArtworkBelow = 0.40;
    private const double SameImageBelow = 0.12;

    /// <summary>Zooms and offsets tried, since uploads of one artwork are often cropped differently.</summary>
    private static readonly double[] Zooms = [0.9, 0.8];
    private static readonly double[] Offsets = [0, 0.5, 1];

    private static readonly Window Whole = new(1, 0, 0);
    private static readonly Window[] ZoomedIn = [.. from zoom in Zooms from x in Offsets from y in Offsets select new Window(zoom, x, y)];

    public PosterFingerprint(byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != Width * Height)
            throw new ArgumentException($"A fingerprint has {Width * Height} pixels.", nameof(pixels));

        Pixels = pixels;
    }

    /// <summary>Grayscale values, row by row.</summary>
    public byte[] Pixels { get; }

    public static Likeness Compare(PosterFingerprint first, PosterFingerprint second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        Span<float> firstWhole = stackalloc float[Cells];
        Span<float> secondWhole = stackalloc float[Cells];
        Whole.Sample(first.Pixels, firstWhole);
        Whole.Sample(second.Pixels, secondWhole);
        if (Distance(firstWhole, secondWhole, 0) < SameImageBelow)
            return Likeness.SameImage;
        if (Distance(firstWhole, secondWhole, IgnoredBands) < SameArtworkBelow)
            return Likeness.SameArtwork;

        Span<float> part = stackalloc float[Cells];
        return ResemblesWithin(first, secondWhole, part) || ResemblesWithin(second, firstWhole, part) ? Likeness.SameArtwork : Likeness.Different;
    }

    /// <summary>
    /// Whether some zoomed-in part of <paramref name="wider"/> matches the whole of the other poster.
    /// <paramref name="part"/> is space to work in.
    /// </summary>
    private static bool ResemblesWithin(PosterFingerprint wider, ReadOnlySpan<float> tighterWhole, Span<float> part)
    {
        foreach (var window in ZoomedIn)
        {
            window.Sample(wider.Pixels, part);
            if (Distance(part, tighterWhole, IgnoredBands) < SameArtworkBelow)
                return true;
        }

        return false;
    }

    /// <summary>The mean difference per cell, leaving out the <paramref name="ignored"/> most different bands.</summary>
    private static double Distance(ReadOnlySpan<float> first, ReadOnlySpan<float> second, int ignored)
    {
        Span<double> bands = stackalloc double[Bands];
        for (var index = 0; index < first.Length; index++)
            bands[index / GridWidth / RowsPerBand] += Math.Abs(first[index] - second[index]);

        bands.Sort();
        var total = 0.0;
        for (var band = 0; band < Bands - ignored; band++)
            total += bands[band];
        return total / ((Bands - ignored) * RowsPerBand * GridWidth);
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
                for (var column = 0; column < GridWidth; column++)
                {
                    var x = _left[column];
                    var fx = _rightShare[column];
                    var cell = (float)(
                        (upper[x] * (1 - fx) * (1 - fy))
                        + (upper[x + 1] * fx * (1 - fy))
                        + (lower[x] * (1 - fx) * fy)
                        + (lower[x + 1] * fx * fy));
                    cells[(row * GridWidth) + column] = cell;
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
            foreach (ref var cell in cells)
                cell = (cell - mean) / spread;
        }
    }
}
