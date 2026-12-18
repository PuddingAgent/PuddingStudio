using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace PuddingDesktop.Foundation;

/// <summary>
/// 主工作台 WebView2 ↔ Shell 的「原生文件夹选择器」桥接协议（纯逻辑，无 UI 依赖）。
/// <para>
/// 为什么单独成类：<c>MainWindow.WebMessageReceived</c> 是 WinUI 代码，进不了单测；
/// 但「谁有资格发起选择」「请求长什么样」「回给网页什么」这三件事恰恰是**安全边界**，
/// 必须能在没有窗口的情况下钉死。MainWindow 只负责弹原生对话框，其余判定全部走这里。
/// </para>
/// <para>
/// 契约（与前端 <c>integration/shellBridge.ts</c> 逐字对应，改一边必须改另一边）：
/// </para>
/// <list type="bullet">
/// <item><description>Web → Shell：<c>{ type: 'pudding.folderPicker.request', requestId }</c></description></item>
/// <item><description>Shell → Web（立即）：<c>{ type: 'pudding.folderPicker.ack', requestId }</c>
/// —— 网页据此区分「旧外壳不认识这条消息」与「用户正在选」，前者降级到服务端目录浏览。</description></item>
/// <item><description>Shell → Web（用户操作后）：<c>{ type: 'pudding.folderPicker.result', requestId,
/// status: 'picked'|'cancelled'|'error', path?, message? }</c></description></item>
/// </list>
/// <para>
/// 不在这里的东西：目录是否「适合」当项目基路径（黑名单、是否被占用）仍由 Core 的
/// <c>WorkspacePathValidator</c> 在提交时强校验；原生选择器只保证「用户选了一个本机真实存在的目录」。
/// </para>
/// </summary>
public static class ShellFolderPickerProtocol
{
    public const string RequestType = "pudding.folderPicker.request";
    public const string AckType = "pudding.folderPicker.ack";
    public const string ResultType = "pudding.folderPicker.result";

    public const string StatusPicked = "picked";
    public const string StatusCancelled = "cancelled";
    public const string StatusError = "error";

    /// <summary>requestId 上限：它会被原样回显进网页，不能让任意长字符串往返。</summary>
    public const int MaxRequestIdLength = 64;

    /// <summary>
    /// 一次选择请求。刻意不带「起始目录」：Windows App SDK 1.8 的 <c>FolderPicker</c> 只有
    /// <c>SuggestedStartLocation</c>（枚举），没有按路径指定起点的 API（实测 <c>SuggestedFolder</c> 编译不过），
    /// 留一个收了不用的字段只会让契约说谎。
    /// </summary>
    public sealed record FolderPickerRequest(string RequestId);

    /// <summary>
    /// 解析网页发来的 JSON。只要不是「合法的 folderPicker 请求」一律返回 false ——
    /// 包括其他桥消息（docPanel 等），调用方据此静默忽略，不报错。
    /// </summary>
    public static bool TryParseRequest(string? json, [NotNullWhen(true)] out FolderPickerRequest? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return false;
            if (!string.Equals(type.GetString(), RequestType, StringComparison.Ordinal)) return false;

            if (!root.TryGetProperty("requestId", out var id) || id.ValueKind != JsonValueKind.String) return false;
            var requestId = id.GetString();
            if (!IsValidRequestId(requestId)) return false;

            request = new FolderPickerRequest(requestId);
            return true;
        }
        // GetString 对未配对的 UTF-16 代理项会抛 InvalidOperationException。
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>requestId 只允许字母数字与 <c>._:-</c>：回显进网页的内容必须是无害字符。</summary>
    public static bool IsValidRequestId([NotNullWhen(true)] string? requestId)
    {
        if (string.IsNullOrEmpty(requestId) || requestId.Length > MaxRequestIdLength) return false;
        foreach (var ch in requestId)
        {
            var ok = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or ':' or '-';
            if (!ok) return false;
        }

        return true;
    }

    /// <summary>
    /// 消息来源是否就是 Shell 正在承载的 Core 工作台页面（scheme + host + port 全等）。
    /// 外站页面、about:blank、解析失败一律不可信：原生对话框是特权能力，只借给自己的页面。
    /// </summary>
    public static bool IsTrustedSource(string? sourceUri, Uri? workbenchOrigin)
    {
        if (workbenchOrigin is null || !workbenchOrigin.IsAbsoluteUri) return false;
        if (!Uri.TryCreate(sourceUri, UriKind.Absolute, out var source)) return false;
        return source.Scheme is "http" or "https" && source.UserInfo.Length == 0
            && string.Equals(source.Scheme, workbenchOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(source.Host, workbenchOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && source.Port == workbenchOrigin.Port;
    }

    /// <summary>
    /// 校验原生对话框返回的路径：必须是已存在的本机绝对目录，返回规范化全路径；否则 null。
    /// 对话框理论上不会返回不存在的路径，但这是「写进用户配置」前最后一道门，不赌理论。
    /// </summary>
    public static string? ValidatePickedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0) return null;
        try
        {
            var trimmed = path.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) return null;
            var full = Path.GetFullPath(trimmed);
            // 项目基路径不支持 UNC 或设备路径，避免在 UI 线程探测网络位置。
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    public static string BuildAck(string requestId) =>
        Write(requestId, AckType, null, null, null);

    public static string BuildPicked(string requestId, string path) =>
        Write(requestId, ResultType, StatusPicked, path, null);

    public static string BuildCancelled(string requestId) =>
        Write(requestId, ResultType, StatusCancelled, null, null);

    public static string BuildError(string requestId, string message) =>
        Write(requestId, ResultType, StatusError, null, message);

    // 手写 Utf8JsonWriter 而不是匿名类型 + 反射序列化：避开 trimming/AOT 下的元数据依赖。
    private static string Write(string requestId, string type, string? status, string? path, string? message)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WriteString("requestId", requestId);
            if (status is not null) writer.WriteString("status", status);
            if (path is not null) writer.WriteString("path", path);
            if (message is not null) writer.WriteString("message", message);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
