namespace PuddingDeliverables;

public static class DeliverableLimits
{
    private const int MiB = 1024 * 1024;
    public const int MaxDownloadBytes = 200 * MiB;
    public const int MaxInlinePdfBytes = 32 * MiB;
    public const int MaxOoxmlFileBytes = 16 * MiB;
    public const int MaxOoxmlEntries = 2000;
    public const int MaxOoxmlUncompressedBytes = 8 * MiB;
    public const int MaxOoxmlEntryBytes = 4 * MiB;
    public const int MaxOoxmlCharacters = 512_000;
    public static readonly TimeSpan OoxmlTimeout = TimeSpan.FromSeconds(3);
    public const int MaxZipPreviewEntries = 5000;
    public const int MaxZipDisplayedEntries = 200;
    public const int MaxZipMetadataBytes = 4 * MiB;
    public const int MaxArchiveEntries = 500;
    public const int MaxArchiveDepth = 8;
    public const int MaxArchiveTotalBytes = 200 * MiB;
    public const int MaxConcurrentArchives = 2;
}

public sealed class DeliverableLimitException(string message) : IOException(message);
