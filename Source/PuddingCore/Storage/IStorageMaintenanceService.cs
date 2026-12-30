namespace PuddingCode.Storage;

public interface IStorageMaintenanceService
{
    Task<StorageDatabaseAnalysis> AnalyzeAsync(CancellationToken cancellationToken = default);

    Task<StorageCleanupPreview> PreviewCleanupAsync(
        StorageCleanupPreviewRequest request,
        CancellationToken cancellationToken = default);

    Task<StorageCleanupResult> ExecuteCleanupAsync(
        Guid previewId,
        CancellationToken cancellationToken = default);
}
