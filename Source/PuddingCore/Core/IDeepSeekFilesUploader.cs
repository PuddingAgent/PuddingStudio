namespace PuddingCode.Core;

/// <summary>DeepSeek Files API 上传器抽象（ADR-077 §3.3）；便于 V3-S2 注入 fake/装饰实现。</summary>
public interface IDeepSeekFilesUploader
{
    Task<ProviderFileUploadResult> UploadAsync(
        byte[] imageBytes,
        string mimeType,
        long lifetimeSeconds,
        CancellationToken ct = default);
}
