namespace PuddingCode.Core;

/// <summary>DeepSeek documented request limits. Model contracts may select stricter values.
/// Image preparation is separate from validation; the final serialized request remains authoritative.</summary>
public sealed record VisionRequestPolicy
{
    /// <summary>整次模型请求最多600份图片，包含历史、附件和工具输出。</summary>
    public int MaxImagesPerRequest { get; init; } = 600;

    /// <summary>inline 单图编码文件字节上限（非 base64/wire 体积）。
    /// DeepSeek inline 单图32 MiB；超出时先预处理，Files API单文件最多64 MiB。</summary>
    public long InlineMaxBytesPerImage { get; init; } = 32L * 1024 * 1024;

    /// <summary>整次请求 inline 编码文件字节累计上限。
    /// DeepSeek非file_id图片累计64 MiB；含file_id累计200 MiB。</summary>
    public long InlineMaxTotalBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// inline wire 字节请求级上限（仅传入 <c>VisualInputRequestBudget</c> 时生效）。
    /// 口径 = data URI 字符串 UTF-8 字节（"data:" 前缀 + mime + ";base64," + base64 4×ceil(decoded/3)）。
    /// 默认48 MiB，与最终JSON请求体上限一致；Gateway另行计算包含文本和工具定义的完整请求体。
    /// </summary>
    public long InlineMaxTotalWireBytes { get; init; } = 48L * 1024 * 1024;

    /// <summary>Files API 单文件字节上限（官方 64 MiB；任务书以官方为准，非 ADR §3.2 的 32 MiB）。</summary>
    public const long FilesMaxBytesPerImageLimit = 64L * 1024 * 1024;

    /// <summary>Files API lifetime 下限（官方 1 小时）。</summary>
    public const long FilesLifetimeMinLimit = 3_600;

    /// <summary>Files API lifetime 上限（官方 30 天 = 2,592,000 秒）。</summary>
    public const long FilesLifetimeMaxLimit = 2_592_000;

    /// <summary>Files API 单文件字节上限（上传的原始编码字节，默认官方 64 MiB；与 inline 解码后口径区分）。</summary>
    public long FilesMaxBytesPerImage { get; init; } = FilesMaxBytesPerImageLimit;

    /// <summary>默认 file lifetime：7 天（官方 1h–30d 范围内；本地 Workspace Artifact 才是 durable source of truth）。</summary>
    public long FilesDefaultLifetimeSeconds { get; init; } = 7L * 24 * 3_600;

    /// <summary>file lifetime 下限（官方 1 小时）。</summary>
    public long FilesLifetimeMinSeconds { get; init; } = FilesLifetimeMinLimit;

    /// <summary>file lifetime 上限（官方 30 天）。</summary>
    public long FilesLifetimeMaxSeconds { get; init; } = FilesLifetimeMaxLimit;

    /// <summary>含 file_id 图片的整请求累计文件字节上限（官方 200 MiB；包含 inline 图片）。</summary>
    public long FilesMaxTotalBytes { get; init; } = 200L * 1024 * 1024;

    /// <summary>
    /// 每张图片的 token 消耗保守上界估计（仅用于 Run 快照与请求 manifest 记录，不参与任何硬校验）。
    /// 依据（2026-09-12 核验）：DeepSeek 官方文档当前公开的单图 token 上界为 1024；
    /// GLM 具备原生多模态但未公开图像 token 明细、本机 usage 亦无图像分量，故沿用同一保守上界（该项未逐项验证）。
    /// 版本标识见 <see cref="ImageTokenEstimatorVersion"/>。
    /// </summary>
    public int EstimatedTokensPerImageUpperBound { get; init; } = 1024;

    /// <summary>token 估计值对应的模型/日期/来源版本（当前 "deepseek-2026-09-12-1024"），供 Run 快照与请求 manifest 记录。</summary>
    public string ImageTokenEstimatorVersion { get; init; } = "deepseek-2026-09-12-1024";

    /// <summary>
    /// 请求级 token 估计上限（仅传入 <c>VisualInputRequestBudget</c> 时生效；账本累计 = 份数 × 本策略单图上界）。
    /// null（默认）= 只累计不硬校验，由份数上限兜底；注入小值可触发 token 维度拦截（测试口径）。
    /// 估计值无 provider usage 明细支撑（usage.input_tokens_details 只含 cached_tokens），仅为产品侧护栏。
    /// </summary>
    public int? EstimatedTokensPerRequestUpperBound { get; init; } = null;

    public static VisionRequestPolicy Default { get; } = new();
}

/// <summary>
/// 已规划完成、可直接序列化为 provider input_image 的图片。
/// 两种互斥模式（ADR-077 §5.2/§6.1）：inline 模式 <see cref="DataUri"/> 非 null 且 <see cref="FileId"/> 为 null；
/// file 模式 <see cref="FileId"/> 非 null 且 <see cref="DataUri"/> 为 null（大图经 DeepSeek Files API 上传后以 file_id 引用）。
/// </summary>
public sealed record PlannedVisualInput(
    string ArtifactId,
    string? DataUri,
    string MimeType,
    string Detail,
    long SourceBytes,
    string? FileId = null,
    DateTimeOffset? ExpiresAt = null,
    string? ArtifactSha256 = null);

/// <summary>一次 invocation 的完整图片规划结果。请求级聚合字段仅在调用方传入 <c>VisualInputRequestBudget</c> 时填充。</summary>
public sealed record VisualInputPlan(
    IReadOnlyList<PlannedVisualInput> Images,
    int EstimatedTokenUpperBound,
    long? RequestScopedEstimatedTokens = null,
    string? ImageTokenEstimatorVersion = null);
