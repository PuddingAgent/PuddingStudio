using System.Text.Json;
using PuddingCode.Core;

namespace PuddingCode.Configuration;

/// <summary>
/// 文件配置加载器 — 从 data/config/*.json 加载类型化配置，验证后返回结构化结果。
/// 验证错误不抛异常，由调用方通过 ConfigLoadResult 处理。
/// </summary>
public sealed class PuddingFileConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly PuddingDataPaths _paths;

    public PuddingFileConfigLoader(PuddingDataPaths paths)
    {
        _paths = paths;
    }

    /// <summary>加载并验证 LLM 服务商/模型/Profile 配置。</summary>
    public async Task<ConfigLoadResult<PuddingLlmProvidersConfig>> LoadLlmProvidersAsync(CancellationToken ct = default)
    {
        var loadResult = await LoadJsonAsync<PuddingLlmProvidersConfig>(
            _paths.SystemConfigFile("llm.providers.json"),
            ct).ConfigureAwait(false);

        if (!loadResult.Success)
            return loadResult;

        var config = loadResult.Config!;
        var errors = ValidateLlmProviders(config);
        return errors.Count > 0
            ? ConfigLoadResult<PuddingLlmProvidersConfig>.Fail(errors)
            : ConfigLoadResult<PuddingLlmProvidersConfig>.Ok(config);
    }

    /// <summary>加载系统配置。</summary>
    public async Task<ConfigLoadResult<PuddingSystemConfig>> LoadSystemAsync(CancellationToken ct = default)
    {
        var loadResult = await LoadJsonAsync<PuddingSystemConfig>(
            _paths.SystemConfigFile("system.json"),
            ct).ConfigureAwait(false);

        if (!loadResult.Success)
            return loadResult;

        return ConfigLoadResult<PuddingSystemConfig>.Ok(loadResult.Config!);
    }

    /// <summary>加载安全配置。</summary>
    public async Task<ConfigLoadResult<PuddingSecurityConfig>> LoadSecurityAsync(CancellationToken ct = default)
    {
        var loadResult = await LoadJsonAsync<PuddingSecurityConfig>(
            _paths.SystemConfigFile("security.json"),
            ct).ConfigureAwait(false);

        if (!loadResult.Success)
            return loadResult;

        return ConfigLoadResult<PuddingSecurityConfig>.Ok(loadResult.Config!);
    }

    /// <summary>加载连接器配置。</summary>
    public async Task<ConfigLoadResult<PuddingConnectorsConfig>> LoadConnectorsAsync(CancellationToken ct = default)
    {
        var loadResult = await LoadJsonAsync<PuddingConnectorsConfig>(
            _paths.SystemConfigFile("connectors.json"),
            ct).ConfigureAwait(false);

        if (!loadResult.Success)
            return loadResult;

        return ConfigLoadResult<PuddingConnectorsConfig>.Ok(loadResult.Config!);
    }

    /// <summary>底层 JSON 反序列化。文件不存在、JSON 损坏、IO 异常均返回 Fail，不抛异常。</summary>
    private async Task<ConfigLoadResult<T>> LoadJsonAsync<T>(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return ConfigLoadResult<T>.Fail($"File not found: {path}");

        try
        {
            await using var stream = File.OpenRead(path);
            var config = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
            return config is null
                ? ConfigLoadResult<T>.Fail($"{Path.GetFileName(path)}: deserialization returned null")
                : ConfigLoadResult<T>.Ok(config);
        }
        catch (JsonException ex)
        {
            return ConfigLoadResult<T>.Fail($"{Path.GetFileName(path)}: JSON format error — {ex.Message}");
        }
        catch (IOException ex)
        {
            return ConfigLoadResult<T>.Fail($"{Path.GetFileName(path)}: IO error — {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return ConfigLoadResult<T>.Fail($"{Path.GetFileName(path)}: Access denied — {ex.Message}");
        }
    }

    /// <summary>验证 LLM 配置，返回错误列表（空列表表示通过）。</summary>
    public static List<string> ValidateLlmProviders(PuddingLlmProvidersConfig config)
    {
        var errors = new List<string>();

        if (config.Providers.Count == 0)
        {
            errors.Add("llm.providers.json must define at least one provider.");
            return errors;
        }

        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in config.Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.ProviderId))
            {
                errors.Add("llm.providers.json contains a provider with empty providerId.");
                continue;
            }
            if (!providerIds.Add(provider.ProviderId))
            {
                errors.Add($"llm.providers.json contains duplicate providerId '{provider.ProviderId}'.");
                continue;
            }
            if (PuddingCode.Security.ModelNetworkScope.Find(provider.NetworkScope) is null)
                errors.Add($"llm.providers.json provider '{provider.ProviderId}' networkScope must be public, private or local.");
            if (string.IsNullOrWhiteSpace(provider.BaseUrl))
                errors.Add($"llm.providers.json provider '{provider.ProviderId}' has empty baseUrl.");
            if (provider.MaxConcurrentRequests is <= 0)
                errors.Add($"llm.providers.json provider '{provider.ProviderId}' maxConcurrentRequests must be greater than zero.");
            if (provider.TokensPerMinute is <= 0)
                errors.Add($"llm.providers.json provider '{provider.ProviderId}' tokensPerMinute must be greater than zero.");
            if (provider.RequestsPerMinute is <= 0)
                errors.Add($"llm.providers.json provider '{provider.ProviderId}' requestsPerMinute must be greater than zero.");

            var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in provider.Models)
            {
                if (string.IsNullOrWhiteSpace(model.ModelId))
                    errors.Add($"llm.providers.json provider '{provider.ProviderId}' contains a model with empty modelId.");
                else if (!modelIds.Add(model.ModelId))
                    errors.Add($"llm.providers.json provider '{provider.ProviderId}' contains duplicate modelId '{model.ModelId}'.");
                if (!IsSupportedLlmProtocol(model.Protocol))
                    errors.Add($"llm.providers.json provider '{provider.ProviderId}' model '{model.ModelId}' protocol must be 'openai', 'responses', or 'anthropic'.");
                if (model.MaxConcurrentRequests is <= 0)
                    errors.Add($"llm.providers.json provider '{provider.ProviderId}' model '{model.ModelId}' maxConcurrentRequests must be greater than zero.");
                ValidatePriceWindows(provider.ProviderId, model, errors);
                ValidateVisionContract(provider.ProviderId, model, errors);
                ValidateTokenWindow(provider.ProviderId, model, errors);
            }
        }

        foreach (var (profileId, profile) in config.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profileId))
            {
                errors.Add("llm.providers.json contains an empty profile id.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(profile.ProviderId))
                errors.Add($"llm.providers.json profile '{profileId}' has empty providerId.");
            if (string.IsNullOrWhiteSpace(profile.ModelId))
                errors.Add($"llm.providers.json profile '{profileId}' has empty modelId.");
            if (!ProviderHasModel(config, profile.ProviderId, profile.ModelId))
                errors.Add($"llm.providers.json profile '{profileId}' references missing provider/model '{profile.ProviderId}/{profile.ModelId}'.");
        }

        if (config.ImageGeneration is { } imageGeneration)
        {
            if (string.IsNullOrWhiteSpace(imageGeneration.ProviderId)
                || string.IsNullOrWhiteSpace(imageGeneration.ModelId))
            {
                errors.Add(
                    "llm.providers.json imageGeneration must define providerId and modelId.");
            }
            else if (!ProviderHasModel(
                         config,
                         imageGeneration.ProviderId,
                         imageGeneration.ModelId))
            {
                errors.Add(
                    $"llm.providers.json imageGeneration references missing provider/model '{imageGeneration.ProviderId}/{imageGeneration.ModelId}'.");
            }
            else
            {
                var imageModel = config.Providers
                    .First(provider => string.Equals(
                        provider.ProviderId,
                        imageGeneration.ProviderId,
                        StringComparison.OrdinalIgnoreCase))
                    .Models
                    .First(model => string.Equals(
                        model.ModelId,
                        imageGeneration.ModelId,
                        StringComparison.OrdinalIgnoreCase));
                if (!imageModel.CapabilityTags.Contains(
                        "image-generation",
                        StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add(
                        $"llm.providers.json imageGeneration model '{imageGeneration.ProviderId}/{imageGeneration.ModelId}' lacks the image-generation capability tag.");
                }
            }
        }

        // Profiles and role aliases are optional legacy metadata. Agent execution
        // is bound explicitly by manifest.json preferredProviderId/preferredModelId,
        // so dangling role aliases must not prevent the provider/model registry from starting.

        return errors;
    }

    /// <summary>
    /// 窗口算术校验：模型声明的上下文窗口必须容得下它自己的输出预留加安全缓冲。
    ///
    /// 为何在加载期拦：运行期把上限算成 <c>max(1, window − reservedOutput − buffer)</c>，
    /// 所以「窗口装不下自己的预留」会被静默夹到 1 —— 该模型此后对任何真实请求都报
    /// <c>input is too large</c>，而根因是配置矛盾。2026-08-24 的 id=1030
    /// （<c>estimated=18154, limit=1</c>）就是这个形态。只在第一次请求时暴露太晚。
    ///
    /// 数字真源与运行期同为 <see cref="LlmTokenBudgetDefaults"/>：两个判据各写一份常量，
    /// 就会出现「加载期通过、运行期算出 1」的漂移。
    ///
    /// 未声明窗口（null 或 ≤ 0）一律跳过 —— 此时运行期不做窗口推导，不存在这个矛盾。
    /// </summary>
    private static void ValidateTokenWindow(
        string providerId,
        PuddingLlmModelConfig model,
        ICollection<string> errors)
    {
        if (model.MaxContextTokens is not > 0)
            return;

        var contextWindow = model.MaxContextTokens.Value;
        var reservedOutput = Math.Min(
            Math.Max(0, model.MaxOutputTokens ?? 0),
            LlmTokenBudgetDefaults.PerTurnOutputCapTokens);
        var safetyBuffer = LlmTokenBudgetDefaults.SafetyBufferTokens;

        if (!LlmTokenBudgetDefaults.LeavesNoInputRoom(contextWindow, reservedOutput, safetyBuffer))
            return;

        errors.Add(
            $"llm.providers.json provider '{providerId}' model '{model.ModelId}' declares maxContextTokens={contextWindow}, "
            + $"but its own output reservation ({reservedOutput}) plus safety buffer ({safetyBuffer}) leave no input room "
            + $"({contextWindow} − {reservedOutput} − {safetyBuffer} < 1). The runtime would clamp the input limit to 1 and reject "
            + "every request; raise maxContextTokens or lower maxOutputTokens.");
    }

    /// <summary>
    /// V5-T2：vision 合同节校验 — 存在即必须完整有效（显式合同，fail-fast）。
    /// 非法值不允许以「静默忽略」方式伪装成产品默认策略：配置错误必须在加载期显式失败，
    /// 与 protocol / priceWindows 等其他模型级字段的校验风格一致。
    /// V5-T4：上限类维度「只能收紧、不得放宽」—— 配置值超过产品天花板
    /// （VisionRequestPolicy.Default）时加载期显式拒绝，不静默钳制后放行。
    /// </summary>
    private static void ValidateVisionContract(
        string providerId,
        PuddingLlmModelConfig model,
        ICollection<string> errors)
    {
        var vision = model.Vision;
        if (vision is null)
            return;

        var prefix = $"llm.providers.json provider '{providerId}' model '{model.ModelId}' vision";
        if (string.IsNullOrWhiteSpace(vision.Version))
            errors.Add($"{prefix} version is required when a vision contract is configured.");
        if (vision.MaxImagesPerRequest is <= 0)
            errors.Add($"{prefix} maxImagesPerRequest must be greater than zero.");
        if (vision.InlineMaxBytesPerImage is <= 0)
            errors.Add($"{prefix} inlineMaxBytesPerImage (decoded bytes) must be greater than zero.");
        if (vision.InlineMaxTotalBytes is <= 0)
            errors.Add($"{prefix} inlineMaxTotalBytes (decoded bytes) must be greater than zero.");
        if (vision.InlineMaxTotalWireBytes is <= 0)
            errors.Add($"{prefix} inlineMaxTotalWireBytes (wire bytes) must be greater than zero.");
        if (vision.FilesMaxBytesPerImage is <= 0)
            errors.Add($"{prefix} filesMaxBytesPerImage (uploaded bytes) must be greater than zero.");
        if (vision.FilesMaxTotalBytes is <= 0)
            errors.Add($"{prefix} filesMaxTotalBytes (wire bytes) must be greater than zero.");
        if (vision.EstimatedTokensPerImageUpperBound is <= 0)
            errors.Add($"{prefix} estimatedTokensPerImageUpperBound must be greater than zero.");

        // V5-T4：上限类维度只能收紧、不得放宽——逐维度对照产品天花板校验；
        // 字节口径逐维度标注（解码后字节 / wire 字节 / 上传原始编码字节），不得混用。
        RejectVisionLimitAboveCeiling(prefix, vision.MaxImagesPerRequest, VisionRequestPolicy.Default.MaxImagesPerRequest, "maxImagesPerRequest", "images per invocation", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.InlineMaxBytesPerImage, VisionRequestPolicy.Default.InlineMaxBytesPerImage, "inlineMaxBytesPerImage", "decoded bytes per image", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.InlineMaxTotalBytes, VisionRequestPolicy.Default.InlineMaxTotalBytes, "inlineMaxTotalBytes", "decoded bytes total", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.InlineMaxTotalWireBytes, VisionRequestPolicy.Default.InlineMaxTotalWireBytes, "inlineMaxTotalWireBytes", "wire bytes (base64 data URI) total", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.FilesMaxBytesPerImage, VisionRequestPolicy.Default.FilesMaxBytesPerImage, "filesMaxBytesPerImage", "uploaded raw encoded bytes per file", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.FilesMaxTotalBytes, VisionRequestPolicy.Default.FilesMaxTotalBytes, "filesMaxTotalBytes", "wire bytes total", errors);
        RejectVisionLimitAboveCeiling(prefix, vision.EstimatedTokensPerImageUpperBound, VisionRequestPolicy.Default.EstimatedTokensPerImageUpperBound, "estimatedTokensPerImageUpperBound", "conservative per-image token estimate", errors);
    }

    /// <summary>
    /// V5-T4：单维度天花板校验。仅对已通过正值校验（>0）的配置值比较产品天花板；
    /// 错误信息同时含 provider/model、维度名、配置值与天花板四个要素。
    /// </summary>
    private static void RejectVisionLimitAboveCeiling(
        string prefix,
        long? configured,
        long ceiling,
        string dimensionName,
        string unit,
        ICollection<string> errors)
    {
        if (configured is > 0 && configured.GetValueOrDefault() > ceiling)
        {
            errors.Add(
                $"{prefix} {dimensionName}={configured.GetValueOrDefault()} ({unit}) exceeds the product limit {ceiling}; a model contract may only tighten limits.");
        }
    }

    private static void ValidatePriceWindows(
        string providerId,
        PuddingLlmModelConfig model,
        ICollection<string> errors)
    {
        var windows = model.PriceWindows ?? [];
        if (windows.Count == 0)
            return;

        if (string.IsNullOrWhiteSpace(model.PriceWindowProfileVersion))
            errors.Add($"llm.providers.json provider '{providerId}' model '{model.ModelId}' priceWindowProfileVersion is required when priceWindows are configured.");

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var window in windows)
        {
            var prefix = $"llm.providers.json provider '{providerId}' model '{model.ModelId}' price window";
            if (string.IsNullOrWhiteSpace(window.WindowKey) || !keys.Add(window.WindowKey))
                errors.Add($"{prefix} has an empty or duplicate windowKey '{window.WindowKey}'.");
            if (string.IsNullOrWhiteSpace(window.TimeZoneId))
                errors.Add($"{prefix} '{window.WindowKey}' has an empty timeZoneId.");
            if (!TimeOnly.TryParseExact(window.StartLocalTime, "HH:mm", out var start)
                || !TimeOnly.TryParseExact(window.EndLocalTime, "HH:mm", out var end)
                || start == end)
            {
                errors.Add($"{prefix} '{window.WindowKey}' must define distinct HH:mm startLocalTime/endLocalTime values.");
            }
            foreach (var day in window.DaysOfWeek ?? [])
            {
                if (!Enum.TryParse<DayOfWeek>(day, ignoreCase: true, out _))
                    errors.Add($"{prefix} '{window.WindowKey}' contains invalid dayOfWeek '{day}'.");
            }
            if (window.EffectiveAtUtc is { } effective
                && window.ExpiresAtUtc is { } expires
                && expires <= effective)
            {
                errors.Add($"{prefix} '{window.WindowKey}' expiresAtUtc must be after effectiveAtUtc.");
            }
        }
    }

    private static bool IsSupportedLlmProtocol(string? protocol)
        => string.Equals(protocol, "openai", StringComparison.OrdinalIgnoreCase)
            || string.Equals(protocol, "responses", StringComparison.OrdinalIgnoreCase)
            || string.Equals(protocol, "anthropic", StringComparison.OrdinalIgnoreCase);

    private static bool ProviderHasModel(PuddingLlmProvidersConfig config, string providerId, string modelId)
    {
        var provider = config.Providers.FirstOrDefault(p =>
            string.Equals(p.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        return provider?.Models.Any(m =>
            string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase)) == true;
    }
}
