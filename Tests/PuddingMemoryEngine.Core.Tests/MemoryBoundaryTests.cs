using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

public class MemoryBoundaryTests
{
    [Theory]
    [InlineData("chat_transcript", "turn\nmessage", "turn", "message")]
    [InlineData("chat_transcript", "\nmessage", null, "message")]
    [InlineData("chat_transcript", "turn\n", "turn", null)]
    [InlineData("chat_transcript", "other", null, null)]
    [InlineData("archive", "turn\nmessage", null, null)]
    public void OnlyCanonicalRowsCarryIdentity(string source, string metadata, string? turn, string? message)
    {
        var row = new MessageEntity { Source = source, Metadata = metadata };
        Assert.Equal((turn, message), TranscriptIdentity.ReadCanonicalIdentity(row));
    }

    [Fact]
    public void VectorRoundTripPreservesSignedValues()
    {
        float[] vector = [-1, 0, 0.75f];
        Assert.Equal(vector, VectorSimilarity.BytesToFloats(VectorSimilarity.FloatsToBytes(vector)));
    }
}
