using System.Text.Json;
using Shoko.SeasonPosters.Imaging;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Tests;

public sealed class FingerprintStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static byte[] Pixels(int seed)
    {
        var pixels = new byte[PosterFingerprint.Width * PosterFingerprint.Height];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    [Fact]
    public void FingerprintsSurviveStorage()
    {
        var path = Path.Combine(_directory, "nested", "fingerprints.json");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        FingerprintStore.Write(path, new() { [first] = new(Pixels(1)), [second] = new(Pixels(2)) });
        var read = FingerprintStore.Read(path);

        Assert.Equal(2, read.Count);
        Assert.Equal(Pixels(1), read[first].Pixels);
        Assert.Equal(Pixels(2), read[second].Pixels);
    }

    [Fact]
    public void ReadsAFileWrittenAsTextByEarlierVersions()
    {
        // Earlier versions stored each fingerprint as a string, in which the serializer escapes every plus sign.
        var path = Path.Combine(_directory, "fingerprints.json");
        var key = Guid.NewGuid();
        var pixels = Enumerable.Repeat<byte>(0xFB, PosterFingerprint.Width * PosterFingerprint.Height).ToArray();
        var text = JsonSerializer.Serialize(new { Version = 1, Fingerprints = new Dictionary<Guid, string> { [key] = Convert.ToBase64String(pixels) } });
        Assert.Contains("\\u002B", text, StringComparison.Ordinal);
        File.WriteAllText(path, text);

        Assert.Equal(pixels, Assert.Single(FingerprintStore.Read(path)).Value.Pixels);
    }

    [Fact]
    public void EarlierVersionsCanReadWhatIsWritten()
    {
        var path = Path.Combine(_directory, "fingerprints.json");
        var key = Guid.NewGuid();
        FingerprintStore.Write(path, new() { [key] = new(Pixels(3)) });

        using var document = JsonDocument.Parse(File.ReadAllText(path));

        Assert.Equal(1, document.RootElement.GetProperty("Version").GetInt32());
        Assert.Equal(Pixels(3), Convert.FromBase64String(document.RootElement.GetProperty("Fingerprints").GetProperty(key.ToString()).GetString()!));
    }

    [Fact]
    public void OneUnreadableFingerprintDoesNotCostTheRest()
    {
        var path = Path.Combine(_directory, "fingerprints.json");
        var good = Guid.NewGuid();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Version = 1,
            Fingerprints = new Dictionary<Guid, string?>
            {
                [Guid.NewGuid()] = "not base64",
                [good] = Convert.ToBase64String(Pixels(4)),
                [Guid.NewGuid()] = Convert.ToBase64String(new byte[3]),
                [Guid.NewGuid()] = null,
            },
        }));

        var read = FingerprintStore.Read(path);

        Assert.Equal(good, Assert.Single(read).Key);
        Assert.Equal(Pixels(4), read[good].Pixels);
    }

    [Fact]
    public void AMissingFileOrAnotherFormatHoldsNothing()
    {
        var path = Path.Combine(_directory, "fingerprints.json");
        Assert.Empty(FingerprintStore.Read(path));

        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 2, Fingerprints = new Dictionary<Guid, string> { [Guid.NewGuid()] = Convert.ToBase64String(Pixels(5)) } }));
        Assert.Empty(FingerprintStore.Read(path));
    }
}
