using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PuddingAgentRuntimeBridge;

namespace PuddingCliRuntime;

public sealed record CliLaunch(string Node, string Worker, string Driver, string? Executable,
    string Directory, string Journal, bool DesktopAccount, TimeSpan Timeout, CliDriverSession? Session = null,
    string? HubPipe = null, CliTurnClients? HubClients = null, bool UserChat = false, bool PeerReply = false,
    string PermissionMode = "auto", bool PeerReadOnly = false, bool PeerNativeTools = false)
{
    public PuddingExecution.Contracts.ICliSessionPort? Remote { get; init; }
    public CancellationToken HostStopping { get; init; }
    public ICliTurnExecutor Executor(bool resumeOnly = false) => Remote == null
        ? new HostedCliProcess(this) : new RemoteNodeCliTurnExecutor(this, Remote, resumeOnly);
}

public interface ICliTurnExecutor
{
    Task<CliReceipt> RunAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse, CancellationToken ct,
        Func<string, CancellationToken, ValueTask>? onText = null,
        Func<CliStreamEvent, CancellationToken, ValueTask>? onEvent = null,
        IReadOnlyList<CliImageInput>? images = null);
}
public sealed record CliReceipt(bool Completed, string? Text, string? Reason, CliDiagnostic? Diagnostic = null);
public sealed record CliToolResult(bool Allowed, string Message)
{
    internal Func<Task>? ConfirmDelivery { get; init; }
}

/// <summary>One helper per active operation. On loss, the replacement reconciles the same SQLite receipt.</summary>
public sealed class HostedCliProcess(CliLaunch launch) : ICliTurnExecutor
{
    private static readonly JsonSerializerOptions StartFrameOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private sealed class WorkerExited(CliDiagnostic diagnostic) : IOException
    {
        internal CliDiagnostic Diagnostic { get; } = diagnostic;
    }

    public async Task<CliReceipt> RunAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse, CancellationToken ct,
        Func<string, CancellationToken, ValueTask>? onText = null,
        Func<CliStreamEvent, CancellationToken, ValueTask>? onEvent = null,
        IReadOnlyList<CliImageInput>? images = null)
    {
        var chat = launch.UserChat && !launch.PeerReply && launch.Session is not { TaskAssignment: true };
        var assignment = !launch.UserChat && launch.PeerReply && launch.Session is { TaskAssignment: true };
        if (images is { Count: > 0 } && ((!chat && !assignment) || launch.Session is { TaskDiscussion: true } ||
            !CliImagePolicy.Supports(launch.Driver)))
            return new(false, null, "cli.images_unsupported");

        var stream = new CliStreamReader(operation, launch.Driver);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(launch.Timeout);
        try
        {
            using var staged = images is { Count: > 0 } ? await CliImageStaging.CreateAsync(
                launch.Session?.StateDirectory ?? Path.GetDirectoryName(launch.Journal)!, operation, images, deadline.Token) : null;
            for (var attempt = 0; ; attempt++)
            {
                try { return await StartOnceAsync(operation, text, tools, reverse, onText, onEvent, stream, staged?.Images, deadline.Token); }
                catch (InvalidDataException) { return new(false, null, "cli.invalid_reply"); }
                catch (Exception ex) when (ex is IOException or Win32Exception or JsonException)
                {
                    if (attempt == 2) return ex is WorkerExited failed
                        ? new(false, null, "cli.worker_failed", failed.Diagnostic) : new(false, null, "cli.unavailable");
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * (1 << attempt)), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(false, null, "cli.timeout"); }
        catch (Exception ex) when (images is { Count: > 0 } && ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return new(false, null, "cli.images_invalid"); }
    }

    public async Task<IReadOnlyDictionary<string, string>> ListModelsAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(launch.Timeout > TimeSpan.Zero ? launch.Timeout : TimeSpan.FromSeconds(30));
        (Dictionary<string, string> Models, string? Error) result;
        try
        {
            result = await WithWorkerAsync<(Dictionary<string, string>, string?)>(async (child, read, token) =>
            {
                await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                    { type = "models", driver = launch.Driver, executable = launch.Executable }).AsMemory(), token);
                var frame = await read(token);
                var models = frame.GetProperty("models").Deserialize<Dictionary<string, string>>() ?? [];
                var error = frame.TryGetProperty("error", out var errorProp) ? errorProp.GetString() : null;
                return (models, error);
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("读取本机 CLI 模型列表超时，请点击重试。");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or JsonException or KeyNotFoundException)
        {
            throw new InvalidOperationException("无法启动本机 CLI 进程读取模型列表，请检查本机环境后重试。", ex);
        }
        if (result.Models.Count == 0 && !string.IsNullOrWhiteSpace(result.Error))
        {
            if (result.Error == "cli.models_timeout")
                throw new TimeoutException("读取本机 CLI 模型列表超时，请点击重试。");
            if (result.Error == "cli.executable_missing")
                throw new InvalidOperationException("未找到本机 CLI 可执行文件，请检查安装后重试。");
            throw new InvalidOperationException("未能从本机 CLI 读取模型列表，请稍后重试。");
        }
        return result.Models;
    }

    private async Task<T> WithWorkerAsync<T>(
        Func<Process, Func<CancellationToken, Task<JsonElement>>, CancellationToken, Task<T>> invoke, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(launch.Node)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = launch.Directory,
            RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(launch.Worker);
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "SystemDrive", "PATH", "PATHEXT", "COMSPEC",
                 "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "PROGRAMFILES", "PROGRAMFILES(X86)",
                 "PROGRAMW6432", "HOME", "LANG", "USER", "USERNAME", "HOMEDRIVE", "HOMEPATH",
                 "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
                 "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            if (Environment.GetEnvironmentVariable(key) is string value) start.Environment[key] = value;
        using var child = Process.Start(start) ?? throw new IOException("CLI helper unavailable.");
        try
        {
            // No provider is launched until the ready handshake is answered, after job assignment.
            using var job = OperatingSystem.IsWindows() ? launch.HubClients?.BindWorker(child) ?? new CliProcessJob(child) : null;
            var errors = ReadWorkerErrorAsync(child.StandardError, ct);
            async Task<JsonElement> ReadAsync(CancellationToken token)
            {
                var line = await child.StandardOutput.ReadLineAsync(token);
                if (line == null)
                {
                    if (await errors.WaitAsync(token) is { } error) throw new WorkerExited(error);
                    throw new EndOfStreamException();
                }
                return JsonSerializer.Deserialize<JsonElement>(line);
            }
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(8));
            JsonElement ready;
            try { ready = await ReadAsync(startup.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("CLI readiness timed out."); }
            if (ready.GetProperty("type").GetString() != "ready") throw new InvalidDataException("Invalid CLI handshake.");
            var result = await invoke(child, ReadAsync, ct);
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            await errors.WaitAsync(ct);
            return result;
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private Task<CliReceipt> StartOnceAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse,
        Func<string, CancellationToken, ValueTask>? onText,
        Func<CliStreamEvent, CancellationToken, ValueTask>? onEvent, CliStreamReader stream,
        IReadOnlyList<CliImageInput>? images, CancellationToken token) =>
        WithWorkerAsync<CliReceipt>(async (child, read, ct) =>
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "start", operation, text, tools,
                images = images?.Select(i => new { artifactId = i.ArtifactId, path = i.Path, mimeType = i.MimeType, sha256 = i.Sha256 }),
                driver = launch.Driver, executable = launch.Executable, journal = launch.Journal, hubPipe = launch.HubPipe,
                session = launch.Session == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(launch.Session, JsonSerializerOptions.Web),
                userChat = launch.UserChat, peerReply = launch.PeerReply, permissionMode = launch.PermissionMode,
                peerReadOnly = launch.PeerReadOnly, peerNativeTools = launch.PeerNativeTools,
                stream = onText != null || onEvent != null, progress = onEvent != null, desktopAccount = launch.DesktopAccount,
                timeoutMs = (int)launch.Timeout.TotalMilliseconds }, StartFrameOptions).AsMemory(), ct);
            while (true)
            {
                var frame = await read(ct);
                switch (frame.GetProperty("type").GetString())
                {
                    case "delta" when onText != null || onEvent != null:
                    case "progress" or "thinking" or "tool_start" or "tool_end" or "tool_checkpoint" when onEvent != null:
                        var item = stream.Read(frame);
                        if (onEvent != null) await onEvent(item, ct);
                        if (onText != null && item.Type == PuddingAgentRuntimeBridge.BridgeEventTypes.TextDelta)
                            await onText(item.Payload.GetProperty("delta").GetString()!, ct);
                        break;
                    case "receipt" when frame.GetProperty("turnId").GetString() == operation:
                        return frame.GetProperty("state").GetString() == "completed"
                            ? new(true, frame.GetProperty("text").GetString(), null)
                            : new(false, null, frame.GetProperty("reason").GetString(),
                                frame.TryGetProperty("diagnostic", out var d) ? d.Deserialize<CliDiagnostic>(JsonSerializerOptions.Web) : null);
                    case "tool":
                        var id = frame.GetProperty("callId").GetString()!;
                        var decision = await reverse(id, frame.GetProperty("name").GetString()!, frame.GetProperty("args"), ct);
                        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "decision",
                            callId = id, allowed = decision.Allowed, message = decision.Message }).AsMemory(), ct);
                        if (decision.ConfirmDelivery != null) await decision.ConfirmDelivery();
                        break;
                    default: throw new InvalidDataException("Invalid CLI response.");
                }
            }
        }, token);

    private static async Task<CliDiagnostic?> ReadWorkerErrorAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[1024];
        var tail = "";
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            tail += new string(buffer, 0, count);
            if (tail.Length > 4096) tail = tail[^4096..];
        }
        var category = tail.Contains("MODULE_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ? "module_missing"
            : tail.Contains("EACCES") || tail.Contains("EPERM") ? "access_denied" : null;
        return category == null ? null : new("worker", Stderr: category);
    }
}
