using System.Security.Cryptography;
using System.Text.Json;

namespace Listenarr.Application.Audiobooks.Files;

public sealed record RecordingSnapshot(int Count, string Version)
{
    // Bind a decision to the registered tracks, never to a title or ASIN alone.
    public sealed record Track(int Id, int AudiobookId, string? Identity, DateTime CreatedAt,
        long? Size, double? Seconds, string? Narrator, string? Language, bool? Abridged);

    public static readonly System.Linq.Expressions.Expression<Func<AudiobookFile, Track>> Projection =
        f => new Track(f.Id, f.AudiobookId, f.PhysicalObjectIdentity, f.CreatedAt, f.Size, f.DurationSeconds,
            f.EmbeddedNarrator, f.EmbeddedLanguage, f.EmbeddedAbridged);

    public const string ImportVersion = "VerifiedRecordingVersion";
    private static readonly Func<AudiobookFile, Track> ToTrack = Projection.Compile();

    public static RecordingSnapshot FromFiles(IEnumerable<AudiobookFile> files) => Create(files.Select(ToTrack));

    public static RecordingSnapshot Create(IEnumerable<Track> files)
    {
        var rows = files.OrderBy(f => f.Id).ToArray();
        return new(rows.Length, Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows))));
    }
}
