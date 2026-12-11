using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PuddingCliRuntime;

public sealed record CliLaunch(string Node, string Worker, string Driver, string? Executable,
    string Directory, string Journal, bool DesktopAccount, TimeSpan Timeout, CliDriverSession? Session = null,
    string? HubPipe = null, CliTurnClients? HubClients = null);
public sealed record CliReceipt(bool Completed, string? Text, string? Reason);
public sealed record CliToolResult(bool Allowed, string Message);

/// <summary>One helper per active operation. On loss, the replacement reconciles the same SQLite receipt.</summary>
public sealed class HostedCliProcess(CliLaunch launch)
{
    public async Task<CliReceipt> RunAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(launch.Timeout);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try { return await StartOnceAsync(operation, text, tools, reverse, deadline.Token); }
                catch (Exception ex) when (ex is IOException or Win32Exception or JsonException)
                {
                    if (attempt == 2) return new(false, null, "cli.unavailable");
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * (1 << attempt)), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(false, null, "cli.timeout"); }
    }

    private async Task<CliReceipt> StartOnceAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse, CancellationToken ct)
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
                 "PROGRAMW6432", "HOME", "LANG", "USER", "USERNAME", "HOMEDRIVE", "HOMEPATH" })
            if (Environment.GetEnvironmentVariable(key) is string value) start.Environment[key] = value;
        using var child = Process.Start(start) ?? throw new IOException("CLI helper unavailable.");
        try
        {
            // No provider is launched until the ready handshake is answered, after job assignment.
            using var job = OperatingSystem.IsWindows() ? launch.HubClients?.BindWorker(child) ?? new CliProcessJob(child) : null;
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            async Task<JsonElement> ReadAsync(CancellationToken token)
            {
                var line = await child.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
                return JsonSerializer.Deserialize<JsonElement>(line);
            }
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(8));
            JsonElement ready;
            try { ready = await ReadAsync(startup.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("CLI readiness timed out."); }
            if (ready.GetProperty("type").GetString() != "ready") throw new InvalidDataException("Invalid CLI handshake.");
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "start", operation, text, tools,
                driver = launch.Driver, executable = launch.Executable, journal = launch.Journal, hubPipe = launch.HubPipe,
                session = launch.Session == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(launch.Session, JsonSerializerOptions.Web),
                desktopAccount = launch.DesktopAccount, timeoutMs = (int)launch.Timeout.TotalMilliseconds }).AsMemory(), ct);
            while (true)
            {
                var frame = await ReadAsync(ct);
                switch (frame.GetProperty("type").GetString())
                {
                    case "receipt" when frame.GetProperty("turnId").GetString() == operation:
                        child.StandardInput.Close();
                        await child.WaitForExitAsync(ct);
                        await errors.WaitAsync(ct);
                        return frame.GetProperty("state").GetString() == "completed"
                            ? new(true, frame.GetProperty("text").GetString(), null)
                            : new(false, null, frame.GetProperty("reason").GetString());
                    case "tool":
                        var id = frame.GetProperty("callId").GetString()!;
                        var decision = await reverse(id, frame.GetProperty("name").GetString()!, frame.GetProperty("args"), ct);
                        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "decision",
                            callId = id, allowed = decision.Allowed, message = decision.Message }).AsMemory(), ct);
                        break;
                    default: throw new InvalidDataException("Invalid CLI response.");
                }
            }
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
}
