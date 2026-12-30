using PuddingCode.Abstractions;
using PuddingCode.Models;
using System.Security.Cryptography;

namespace PuddingCode.Core;

/// <summary>
/// LlmVisualInputPlanner（ADR-077 §5.2.3）：对全部待发图片执行授权解析与限制预检。
/// 只要一张失败，整个请求失败（不允许部分成功）；同一 (artifactId, detail) 在单请求内只解析一次。
/// </summary>
public static class LlmVisualInputPlanner
{
    public static async Task<VisualInputPlan> PlanAsync(
        string workspaceId,
        IReadOnlyList<LlmImagePart> imageParts,
        IVisualArtifactResolver resolver,
        VisionRequestPolicy? policy = null,
        IDeepSeekFilesUploader? fileUploader = null,
        IFileRefStore? fileRefStore = null,
        string? providerId = null,
        string? credentialEpoch = null,
        VisualInputRequestBudget? budget = null,
        string? budgetSource = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imageParts);
        ArgumentNullException.ThrowIfNull(resolver);
        policy ??= VisionRequestPolicy.Default;

        if (imageParts.Count == 0)
            return new VisualInputPlan([], 0);

        if (imageParts.Count > policy.MaxImagesPerRequest)
            throw new VisionPipelineException(
                VisionErrorCodes.RequestLimitExceeded,
                $"This request references {imageParts.Count} images; the product limit is {policy.MaxImagesPerRequest}.");

        // V5 切片二：请求级账本批次开始（一次 PlanAsync = 一条消息的图片集，由 Gateway 传入 budgetSource
        // 标注来源与消息序号）；单独调用 Planner 时为当前图片集建立本地账本。
        var aggregate = budget ?? new VisualInputRequestBudget(policy, imageParts.Count);
        aggregate.BeginBatch(budgetSource);

        var planned = new List<PlannedVisualInput>(imageParts.Count);
        var resolveCache = new Dictionary<(string ArtifactId, string Detail), PlannedVisualInput>(
            imageParts.Count);
        long totalBytes = 0;
        long fileTotalBytes = 0;

        foreach (var part in imageParts)
        {
            if (resolveCache.TryGetValue((part.ArtifactId, part.Detail), out var cached))
            {
                // 解析缓存只影响 resolver 调用次数；预算按实际序列化份数计，缓存命中份同样计费。
                ChargeBudget(aggregate, cached, part.ArtifactId);
                planned.Add(cached);
                continue;
            }

            VisualArtifactResolveResult? resolved;
            try
            {
                resolved = resolver is IVisualArtifactPreprocessor preprocessor
                    ? await preprocessor.PrepareForRequestAsync(workspaceId, part.ArtifactId,
                        new VisualArtifactPreparationOptions(aggregate.PreparationMaxEdge, aggregate.PreparationMaxBytes), ct, part.Detail)
                    : await resolver.ResolveAsync(workspaceId, part.ArtifactId, ct, part.Detail);
            }
            catch (VisionPipelineException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new VisionPipelineException(
                    VisionErrorCodes.ArtifactMissing,
                    $"Image artifact {part.ArtifactId} could not be read: {ex.Message}",
                    ex);
            }

            if (resolved is null)
                throw new VisionPipelineException(
                    VisionErrorCodes.ArtifactMissing,
                    $"Image artifact {part.ArtifactId} does not exist in workspace {workspaceId}.");

            aggregate.ValidateDimensions(part.ArtifactId, resolved.Width, resolved.Height);
            var sourceBytes = EstimateDecodedBytes(resolved.DataUri);
            PlannedVisualInput entry;
            if (sourceBytes > policy.InlineMaxBytesPerImage)
            {
                if (sourceBytes > policy.FilesMaxBytesPerImage)
                    throw new VisionPipelineException(VisionErrorCodes.RequestLimitExceeded,
                        $"Image {part.ArtifactId} exceeds the {policy.FilesMaxBytesPerImage} byte file limit.");

                // ADR-077 V3-S2a：大图走 Files API「上传即用」得到 file_id；无 uploader 时保持 fail closed。
                if (fileUploader is null)
                    throw new VisionPipelineException(
                        VisionErrorCodes.RequestLimitExceeded,
                        $"Image artifact {part.ArtifactId} is {sourceBytes} bytes; the inline limit is " +
                        $"{policy.InlineMaxBytesPerImage} bytes (provider Files API is required beyond it).");

                if (!DeepSeekFilesApiClient.IsSupportedImageMime(resolved.MimeType))
                    throw new VisionPipelineException(
                        VisionErrorCodes.MediaInvalid,
                        $"Image artifact {part.ArtifactId} has unsupported MIME type " +
                        $"'{resolved.MimeType}' for the provider Files API.");

                // Resolver 只返回 data URI，上传需要原始字节：base64 解码（与 EstimateDecodedBytes 对偶）。
                var rawBytes = DecodeDataUriBytes(resolved.DataUri);
                fileTotalBytes += rawBytes.Length;
                if (fileTotalBytes > policy.FilesMaxTotalBytes)
                    throw new VisionPipelineException(
                        VisionErrorCodes.RequestLimitExceeded,
                        $"This request references {fileTotalBytes} file-uploaded image bytes in total; " +
                        $"the provider Files request limit is {policy.FilesMaxTotalBytes} bytes.");

                // ADR-077 V3-S2b-2：store 三要素（store/providerId/credentialEpoch）齐全时先查复用，
                // 未命中上传并落库 ready，命中但过期则 MarkExpired + 重传一次；任一缺失退化为
                // S2a「上传即用」（不查 store、不落库）。ArtifactSha256 只参与 store 键比较，不打印。
                var hasStoreContext = fileRefStore is not null
                                      && !string.IsNullOrWhiteSpace(providerId)
                                      && !string.IsNullOrWhiteSpace(credentialEpoch);
                var artifactSha256 = hasStoreContext ? ComputeArtifactSha256(rawBytes) : null;
                var cachedRef = hasStoreContext
                    ? await fileRefStore!.TryGetReadyRefAsync(providerId!, credentialEpoch!, artifactSha256!, ct)
                    : null;

                var now = DateTimeOffset.UtcNow;
                if (cachedRef is not null)
                {
                    try
                    {
                        // store 保证近过期不分配，但返回后可能恰在边界过期：防御性校验，过期即重建一次。
                        DeepSeekFilesApiClient.ThrowIfFileExpired(cachedRef.ToReference(), now);
                        entry = new PlannedVisualInput(
                            resolved.ArtifactId,
                            DataUri: null,
                            resolved.MimeType,
                            part.Detail,
                            sourceBytes,
                            FileId: cachedRef.RemoteFileId,
                            ExpiresAt: cachedRef.ExpiresAt,
                            ArtifactSha256: artifactSha256);
                    }
                    catch (VisionPipelineException ex) when (ex.Code == VisionErrorCodes.ProviderFileExpired)
                    {
                        // 恰好一次 MarkExpired + 重传 + 落库 ready；重建后仍失败（含 ProviderFileExpired）
                        // 由上传客户端原样重抛，不盲目重试。
                        await fileRefStore!.MarkExpiredAsync(
                            providerId!,
                            credentialEpoch!,
                            artifactSha256!,
                            now,
                            ct);
                        var upload = await fileUploader.UploadAsync(
                            rawBytes,
                            resolved.MimeType,
                            policy.FilesDefaultLifetimeSeconds,
                            ct);
                        await fileRefStore.SaveAsync(
                            new ProviderFileRefRecord(
                                providerId!,
                                credentialEpoch!,
                                resolved.ArtifactId,
                                artifactSha256!,
                                upload.FileId,
                                rawBytes.Length,
                                resolved.MimeType,
                                upload.ExpiresAt,
                                LastUsedAt: now,
                                ProviderFileRefStatus.Ready,
                                CreatedAt: now,
                                UpdatedAt: now),
                            ct);
                        entry = new PlannedVisualInput(
                            resolved.ArtifactId,
                            DataUri: null,
                            resolved.MimeType,
                            part.Detail,
                            sourceBytes,
                            FileId: upload.FileId,
                            ExpiresAt: upload.ExpiresAt,
                            ArtifactSha256: artifactSha256);
                    }
                }
                else
                {
                    // 上传失败（含 ProviderFileUploadFailed）由 client 抛出，不在此额外包装。
                    var upload = await fileUploader.UploadAsync(
                        rawBytes,
                        resolved.MimeType,
                        policy.FilesDefaultLifetimeSeconds,
                        ct);
                    if (hasStoreContext)
                    {
                        await fileRefStore!.SaveAsync(
                            new ProviderFileRefRecord(
                                providerId!,
                                credentialEpoch!,
                                resolved.ArtifactId,
                                artifactSha256!,
                                upload.FileId,
                                rawBytes.Length,
                                resolved.MimeType,
                                upload.ExpiresAt,
                                LastUsedAt: now,
                                ProviderFileRefStatus.Ready,
                                CreatedAt: now,
                                UpdatedAt: now),
                            ct);
                    }
                    entry = new PlannedVisualInput(
                        resolved.ArtifactId,
                        DataUri: null,
                        resolved.MimeType,
                        part.Detail,
                        sourceBytes,
                        FileId: upload.FileId,
                        ExpiresAt: upload.ExpiresAt,
                        ArtifactSha256: artifactSha256);
                }
            }
            else
            {
                totalBytes += sourceBytes;
                if (totalBytes > policy.InlineMaxTotalBytes)
                    throw new VisionPipelineException(
                        VisionErrorCodes.RequestLimitExceeded,
                        $"This request references {totalBytes} decoded image bytes in total; " +
                        $"the inline request limit is {policy.InlineMaxTotalBytes} bytes.");

                entry = new PlannedVisualInput(
                    resolved.ArtifactId,
                    resolved.DataUri,
                    resolved.MimeType,
                    part.Detail,
                    sourceBytes);
            }
            // file 与 inline 两个分支的公共出口：先把这一份 charge 进请求级账本（越界即整请求失败），
            // 再落入解析缓存与规划结果。不存在超限丢弃部分图片仍返回 plan 的路径。
            ChargeBudget(aggregate, entry, part.ArtifactId);
            resolveCache[(part.ArtifactId, part.Detail)] = entry;
            planned.Add(entry);
        }

        return new VisualInputPlan(
            planned,
            planned.Count * policy.EstimatedTokensPerImageUpperBound,
            budget?.EstimatedTokens,
            policy.ImageTokenEstimatorVersion);
    }

    /// <summary>
    /// V5 切片二：把一份实际序列化的图片 charge 进请求级账本（budget 为 null 时不参与，保持旧行为）。
    /// inline 模式计解码后字节 + wire 字节（data URI UTF-8 字节）；file 模式计上传原始编码字节——
    /// SourceBytes 扣除 Base64 padding，缓存命中份与新建份保持一致。
    /// </summary>
    private static void ChargeBudget(VisualInputRequestBudget? budget, PlannedVisualInput entry, string artifactId)
    {
        if (budget is null)
            return;
        if (entry.FileId is null)
        {
            budget.ChargeInline(artifactId, entry.SourceBytes, System.Text.Encoding.UTF8.GetByteCount(entry.DataUri!));
            budget.RecordSerializedImage(entry.DataUri!);
        }
        else
            budget.ChargeFile(artifactId, entry.SourceBytes);
    }

    /// <summary>Base64 估算：不先构造超大字符串再判断。</summary>
    internal static long EstimateDecodedBytes(string dataUri)
    {
        var base64Length = dataUri.Contains(',', StringComparison.Ordinal)
            ? dataUri.Length - dataUri.IndexOf(',', StringComparison.Ordinal) - 1
            : dataUri.Length;
        var padding = dataUri.EndsWith("==", StringComparison.Ordinal) ? 2
            : dataUri.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
        return (long)Math.Ceiling(base64Length / 4.0) * 3 - padding;
    }

    /// <summary>把 resolver 返回的 data URI 反解码为原始字节（Files 上传用；与 <see cref="EstimateDecodedBytes"/> 对偶）。</summary>
    private static byte[] DecodeDataUriBytes(string dataUri)
    {
        var commaIndex = dataUri.IndexOf(',');
        if (!dataUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || commaIndex < 0)
            throw new VisionPipelineException(
                VisionErrorCodes.MediaInvalid,
                "Image data URI is malformed; a base64 payload is required for the provider Files API.");

        try
        {
            return Convert.FromBase64String(dataUri[(commaIndex + 1)..]);
        }
        catch (FormatException ex)
        {
            throw new VisionPipelineException(
                VisionErrorCodes.MediaInvalid,
                "Image data URI payload is not valid base64.",
                ex);
        }
    }

    /// <summary>
    /// ADR-077 V3-S2b-2：图片内容指纹，store 唯一键 <c>(provider_id, credential_epoch, artifact_sha256)</c>
    /// 的一部分。返回值只参与 store 键比较，不打印完整值（ADR-077 §8 泄漏约束）。
    /// </summary>
    internal static string ComputeArtifactSha256(byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        return Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
    }

    /// <summary>接受 data URI（内部解码后计算）或原始字节字符串；委托 <see cref="ComputeArtifactSha256(byte[])"/>。</summary>
    internal static string ComputeArtifactSha256(string dataUriOrBytes)
    {
        ArgumentNullException.ThrowIfNull(dataUriOrBytes);
        var bytes = dataUriOrBytes.Contains(',', StringComparison.Ordinal)
            ? DecodeDataUriBytes(dataUriOrBytes)
            : System.Text.Encoding.UTF8.GetBytes(dataUriOrBytes);
        return ComputeArtifactSha256(bytes);
    }
}
