using System.Text.Json;
using Listenarr.Tests.Common;
using Listenarr.Infrastructure.Ffmpeg.Metadata;

namespace Listenarr.Tests.Features.Infrastructure.Ffmpeg;

[Trait("Name", nameof(RecordingTagsTests))]
[Trait("Category", "Infrastructure")]
public class RecordingTagsTests : BaseTests
{
    [Fact]
    public void ExplicitCreditsAndAudioStreamLanguageAreIndependentOfArtist()
    {
        using var doc = JsonDocument.Parse("""
        {"format":{"tags":{"NARRATED_BY":"Jane Doe","artist":"Author","language":"und","edition":"Unabridged"}},
         "streams":[{"codec_type":"video","tags":{"language":"fra"}},
                    {"codec_type":"audio","tags":{"language":"eng"}}]}
        """);
        var tags = FfprobeMetadataMapper.Map(doc.RootElement, "file.m4b");
        Assert.Equal("Jane Doe", tags.EmbeddedNarrator);
        Assert.Equal("eng", tags.EmbeddedLanguage);
        Assert.False(tags.EmbeddedAbridged);
    }

    [Fact]
    public void UnrelatedCreditsAndTitleAreNotRecordingEvidence()
    {
        using var doc = JsonDocument.Parse("""
        {"format":{"tags":{"artist":"Author","composer":"Composer","language":"und","title":"Abridged"}}}
        """);
        var tags = FfprobeMetadataMapper.Map(doc.RootElement, "book.m4b");
        Assert.Null(tags.EmbeddedNarrator);
        Assert.Null(tags.EmbeddedLanguage);
        Assert.Null(tags.EmbeddedAbridged);
    }
}
