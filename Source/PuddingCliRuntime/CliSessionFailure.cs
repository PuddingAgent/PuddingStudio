namespace PuddingCliRuntime;

public sealed record CliDiagnostic(string Phase, int? RpcCode = null, string? Cause = null, string? Stderr = null,
    string? StopReason = null, string? ProviderStatus = null, int? ProviderCode = null)
{
    // Only render protocol fields and known classifications. Raw provider text can contain user data.
    public string Describe()
    {
        List<string> parts = [];
        if (Phase is "initialize" or "session/new" or "session/load" or "session/set_model" or "session/prompt" or "worker")
            parts.Add(Phase);
        if (RpcCode is { } code) parts.Add($"RPC {code}");
        if (ProviderStatus is ("FAILED_PRECONDITION" or "PERMISSION_DENIED" or "UNAUTHENTICATED" or "RESOURCE_EXHAUSTED" or
            "UNAVAILABLE" or "INTERNAL") && ProviderCode is >= 100 and <= 599) parts.Add($"{ProviderStatus} ({ProviderCode})");
        if (Label(Cause) is { } cause) parts.Add(cause);
        if (Label(Stderr) is { } stderr) parts.Add($"stderr {stderr}");
        if (StopReason is "cancelled" or "refusal" or "max_turn_requests" or "max_tokens" or "end_turn" or "unknown")
            parts.Add($"stopReason={StopReason}");
        return string.Join(" · ", parts);
    }

    private static string? Label(string? value) => value switch
    {
        "region_unsupported" => "服务商不支持当前地区",
        "session_not_found" => "线程不存在",
        "method_unavailable" => "当前 CLI 不支持此操作",
        "auth_required" => "需要重新登录",
        "access_denied" => "访问被拒绝",
        "network" => "网络连接中断",
        "model_unavailable" => "模型服务不可用",
        "module_missing" => "工作进程模块缺失",
        "hub_endpoint_missing" => "本轮未连接协作服务",
        "hub_list_missing" => "未收到协作工具清单",
        "hub_list_mismatch" => "协作工具清单与本轮权限不符",
        "hub_check_failed" => "无法核对协作工具清单",
        _ => null
    };
}

public sealed class CliSessionFailure(string reason, CliDiagnostic? diagnostic = null) : Exception(reason)
{
    public CliDiagnostic? Diagnostic { get; } = diagnostic;
}
