using System.Text.Json;
using System.Text.Json.Serialization;
using Shoko.SeasonPosters.Planning;

namespace Shoko.SeasonPosters.Imaging;

/// <summary>Reads and writes <c>fingerprints.json</c>: each fingerprint's pixels as base64, by uniqueness key.</summary>
/// <remarks>
/// A large library's file runs to tens of megabytes, so it is streamed to and from the fingerprints themselves.
/// Holding the file as text takes one block of twice its size, and as much again for the base64 of each fingerprint,
/// on every read and write.
/// </remarks>
internal static class FingerprintStore
{
    /// <summary>Raise this when the fingerprint format changes, so stored fingerprints are made again.</summary>
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { Converters = { new Base64Converter() } };

    /// <summary>Returns the stored fingerprints, or none when there is no file or it holds another format.</summary>
    public static Dictionary<Guid, PosterFingerprint> Read(string path)
    {
        if (!File.Exists(path))
            return [];

        Stored? stored;
        using (var stream = File.OpenRead(path))
            stored = JsonSerializer.Deserialize<Stored>(stream, Options);
        if (stored?.Version != FormatVersion || stored.Fingerprints is not { } fingerprints)
            return [];

        // Removing while enumerating is allowed, and a fingerprint that could not be read is only made again.
        foreach (var (key, fingerprint) in fingerprints)
        {
            if (fingerprint is null)
                fingerprints.Remove(key);
        }

        return fingerprints!;
    }

    public static void Write(string path, Dictionary<Guid, PosterFingerprint> fingerprints)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
            JsonSerializer.Serialize(stream, new Stored { Version = FormatVersion, Fingerprints = fingerprints! }, Options);
        File.Move(temporary, path, overwrite: true);
    }

    private sealed class Stored
    {
        public int Version { get; set; }

        public Dictionary<Guid, PosterFingerprint?>? Fingerprints { get; set; }
    }

    /// <summary>Gives null for text that is not a fingerprint, so one bad entry does not cost the rest.</summary>
    private sealed class Base64Converter : JsonConverter<PosterFingerprint?>
    {
        public override PosterFingerprint? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is not JsonTokenType.String)
                throw new JsonException("A fingerprint is stored as text.");

            return reader.TryGetBytesFromBase64(out var pixels) && pixels.Length == PosterFingerprint.Width * PosterFingerprint.Height
                ? new PosterFingerprint(pixels)
                : null;
        }

        public override void Write(Utf8JsonWriter writer, PosterFingerprint? value, JsonSerializerOptions options)
        {
            if (value is null)
                writer.WriteNullValue();
            else
                writer.WriteBase64StringValue(value.Pixels);
        }
    }
}
