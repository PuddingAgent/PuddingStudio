using PuddingCode.Platform;
using PuddingMemoryEngine.Entities;

namespace PuddingMemoryEngine.Data;

public static class TranscriptIdentity
{
    public static string BuildCanonicalIdentity(ChatMessageRow row) =>
        $"{row.TurnId ?? string.Empty}\n{row.MessageId}";

    public static (string? TurnId, string? MessageId) ReadCanonicalIdentity(MessageEntity row)
    {
        if (row.Source != "chat_transcript" || row.Metadata is not { } metadata)
            return default;
        var separator = metadata.IndexOf('\n');
        if (separator < 0)
            return default;
        return (separator == 0 ? null : metadata[..separator],
            separator == metadata.Length - 1 ? null : metadata[(separator + 1)..]);
    }
}
