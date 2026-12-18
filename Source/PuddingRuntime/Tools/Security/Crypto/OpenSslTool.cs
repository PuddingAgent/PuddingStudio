using System.Diagnostics;
using System.Text;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "openssl",
    name: "OpenSSL CLI allowlisted runner",
    description: "受控 OpenSSL CLI 兜底工具（直调可执行文件，不经过 shell）。支持动作 action: version（查询 OpenSSL 版本）、run（执行受白名单限制的子命令：dgst、pkeyutl、genpkey、pkey、rsa、ec、enc、x509、asn1parse、pkcs12、verify；支持 inputBase64 传入 stdin，超时 20s，输出超 8 KiB 自动截断）。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Medium,
    safety: ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 35,
    CatalogPath = "运维与安全/密码学/CLI",
    ShortDescription = "OpenSSL 兜底")]
public sealed class OpenSslTool : PuddingToolBase<OpenSslArgs>
{
    internal static readonly string[] SupportedActions = ["version", "run"];

    internal static readonly HashSet<string> AllowedSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "dgst",
        "pkeyutl",
        "genpkey",
        "pkey",
        "rsa",
        "ec",
        "enc",
        "x509",
        "asn1parse",
        "pkcs12",
        "verify",
    };

    private const int DefaultTimeoutMs = 20_000;
    private const string DefaultGitOpenSslPath = @"C:\Program Files\Git\usr\bin\openssl.exe";

    private readonly string? _configuredExecutablePath;

    public OpenSslTool()
        : this(null)
    {
    }

    internal OpenSslTool(string? executablePath)
    {
        _configuredExecutablePath = executablePath;
    }

    internal static bool IsSubcommandAllowed(string? subcommand)
    {
        if (string.IsNullOrWhiteSpace(subcommand))
            return false;

        return AllowedSubcommands.Contains(subcommand.Trim());
    }

    internal string? ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_configuredExecutablePath))
            return File.Exists(_configuredExecutablePath) ? _configuredExecutablePath : null;

        var envPath = Environment.GetEnvironmentVariable("OPENSSL_BIN");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        if (File.Exists(DefaultGitOpenSslPath))
            return DefaultGitOpenSslPath;

        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVar))
        {
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), OperatingSystem.IsWindows() ? "openssl.exe" : "openssl");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        OpenSslArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var action = args.Action?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action))
            return CryptoToolHelper.Fail(action, $"Missing required parameter 'action'. Supported: {string.Join(", ", SupportedActions)}.");

        try
        {
            return action switch
            {
                "version" => await HandleVersionAsync(context, ct).ConfigureAwait(false),
                "run" => await HandleRunAsync(args, context, ct).ConfigureAwait(false),
                _ => CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}."),
            };
        }
        catch (Exception ex)
        {
            return CryptoToolHelper.Fail(action, ex.Message);
        }
    }

    private async Task<ToolExecutionResult> HandleVersionAsync(ToolExecutionContext context, CancellationToken ct)
    {
        var exe = ResolveExecutablePath();
        if (exe is null)
            return CryptoToolHelper.Fail("version", "OpenSSL executable was not found.");

        var run = await ExecuteProcessAsync(exe, ["version"], stdinBytes: null, context.WorkingDirectory, ct).ConfigureAwait(false);
        if (run.TimedOut)
            return CryptoToolHelper.Fail("version", "OpenSSL command timed out after 20s.");
        if (run.ExitCode != 0)
            return CryptoToolHelper.Fail("version", $"OpenSSL exited with code {run.ExitCode}: {run.StderrText.Trim()}", run.ExitCode);

        return CryptoToolHelper.Ok("version", new Dictionary<string, object?>
        {
            ["executable"] = exe,
            ["version"] = run.StdoutText.Trim(),
            ["exitCode"] = run.ExitCode,
        });
    }

    private async Task<ToolExecutionResult> HandleRunAsync(OpenSslArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Subcommand))
            return CryptoToolHelper.Fail("run", $"Missing required parameter 'subcommand'. Allowed: {string.Join(", ", AllowedSubcommands.Order())}.");

        var subcommand = args.Subcommand.Trim().ToLowerInvariant();
        if (!IsSubcommandAllowed(subcommand))
            return CryptoToolHelper.Fail("run", $"Subcommand '{args.Subcommand}' is not allowed. Allowed subcommands: {string.Join(", ", AllowedSubcommands.Order())}.");

        var exe = ResolveExecutablePath();
        if (exe is null)
            return CryptoToolHelper.Fail("run", "OpenSSL executable was not found.");

        byte[]? stdinBytes = null;
        if (!string.IsNullOrWhiteSpace(args.InputBase64))
        {
            CryptoToolHelper.ValidateTextSize(args.InputBase64, "input_base64");
            stdinBytes = Convert.FromBase64String(args.InputBase64.Trim());
        }

        var argList = new List<string> { subcommand };
        if (args.Args is not null)
        {
            foreach (var item in args.Args)
            {
                if (item is null) continue;
                CryptoToolHelper.ValidateTextSize(item, "args");
                argList.Add(item);
            }
        }

        var run = await ExecuteProcessAsync(exe, argList, stdinBytes, context.WorkingDirectory, ct).ConfigureAwait(false);
        if (run.TimedOut)
            return CryptoToolHelper.Fail("run", "OpenSSL command timed out after 20s.");

        if (run.ExitCode != 0)
        {
            var errMsg = string.IsNullOrWhiteSpace(run.StderrText)
                ? $"OpenSSL '{subcommand}' exited with code {run.ExitCode}."
                : run.StderrText.Trim();
            return CryptoToolHelper.Fail("run", errMsg, run.ExitCode);
        }

        var fields = new Dictionary<string, object?>
        {
            ["subcommand"] = subcommand,
            ["exitCode"] = run.ExitCode,
            ["stdout"] = run.StdoutText,
            ["stdoutBase64"] = Convert.ToBase64String(run.StdoutBytes),
            ["stdoutBytes"] = run.StdoutBytes.Length,
            ["stderr"] = string.IsNullOrEmpty(run.StderrText) ? null : run.StderrText.Trim(),
        };

        return CryptoToolHelper.Ok("run", fields);
    }

    private static async Task<ProcessRunResult> ExecuteProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        byte[]? stdinBytes,
        string? workingDirectory,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            startInfo.WorkingDirectory = workingDirectory;

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultTimeoutMs);
        var linkedCt = timeoutCts.Token;

        var stdoutStream = new MemoryStream();
        var stderrStream = new MemoryStream();

        var readStdout = process.StandardOutput.BaseStream.CopyToAsync(stdoutStream, linkedCt);
        var readStderr = process.StandardError.BaseStream.CopyToAsync(stderrStream, linkedCt);

        try
        {
            if (stdinBytes is { Length: > 0 })
            {
                await process.StandardInput.BaseStream.WriteAsync(stdinBytes, linkedCt).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(linkedCt).ConfigureAwait(false);
            }
            process.StandardInput.Close();

            await Task.WhenAll(readStdout, readStderr, process.WaitForExitAsync(linkedCt)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            return new ProcessRunResult(TimedOut: true, ExitCode: -1, [], string.Empty, "Timed out");
        }
        catch
        {
            TryKill(process);
            throw;
        }

        var stdoutBytes = stdoutStream.ToArray();
        var stderrBytes = stderrStream.ToArray();
        return new ProcessRunResult(
            TimedOut: false,
            ExitCode: process.ExitCode,
            StdoutBytes: stdoutBytes,
            StdoutText: Encoding.UTF8.GetString(stdoutBytes),
            StderrText: Encoding.UTF8.GetString(stderrBytes));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private sealed record ProcessRunResult(
        bool TimedOut,
        int ExitCode,
        byte[] StdoutBytes,
        string StdoutText,
        string StderrText);
}

public sealed record OpenSslArgs
{
    [ToolParam("操作类型，可选值：version、run。")]
    public string? Action { get; init; }

    [ToolParam("run 时的 OpenSSL 子命令（白名单：dgst、pkeyutl、genpkey、pkey、rsa、ec、enc、x509、asn1parse、pkcs12、verify）。")]
    public string? Subcommand { get; init; }

    [ToolParam("传递给 OpenSSL 子命令的参数数组（逐个进 ArgumentList，不经 shell）。")]
    public string[]? Args { get; init; }

    [ToolParam("可选，Base64 编码的标准输入数据（通过 stdin 传入 OpenSSL）。")]
    public string? InputBase64 { get; init; }
}
