using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PuddingPlatform.Services.Tasks;

internal sealed record StageExit(int Code, string Tail);

internal interface ITaskStageCheckProcess
{
    Task<StageExit> RunAsync(string worktree, string[] arguments, string log, CancellationToken ct);
}

// Host SDK execution is only for trusted local checkouts explicitly listed in TaskStageChecks.Cards.
// No shell, no arguments from comments/events, no fallback from the isolated acceptance gate.
internal sealed class TaskStageCheckProcess : ITaskStageCheckProcess
{
    public async Task<StageExit> RunAsync(string worktree, string[] arguments, string log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = worktree, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "HOME", "USERPROFILE", "LOCALAPPDATA",
            "APPDATA", "ProgramFiles", "ProgramFiles(x86)", "DOTNET_ROOT", "NUGET_PACKAGES", "ComSpec", "PATHEXT" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var output = new StreamWriter(new FileStream(log, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        var tail = new StringBuilder();
        using var process = Process.Start(start) ?? throw new IOException();
        process.StandardInput.Close();
        async Task DrainAsync(StreamReader stream)
        {
            while (await stream.ReadLineAsync(ct) is { } line)
            {
                line = StageCheck.Redact(line);
                lock (output)
                {
                    output.WriteLine(line);
                    tail.AppendLine(line);
                    if (tail.Length > 1200) tail.Remove(0, tail.Length - 1200);
                }
            }
        }

        try
        {
            await Task.WhenAll(DrainAsync(process.StandardOutput), DrainAsync(process.StandardError),
                process.WaitForExitAsync(ct));
            return new(process.ExitCode, tail.ToString().TrimEnd());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}

internal sealed record StageCheck(string Name, bool Passed, long ElapsedMs, string Detail, string? LogPath = null,
    string? TrxHash = null, StageFinding[]? Findings = null)
{
    private static readonly Regex Sensitive = new(
        @"(?im)^.*(?:authorization|bearer\s|(?:control|access|refresh)[_-]?token|api[_-]?key|password|secret|sk-[a-z0-9]{12}).*$",
        RegexOptions.NonBacktracking);
    internal static string Redact(string text) => Sensitive.Replace(text, "[redacted]");
    internal static string Error(Exception ex) => ex switch
    {
        GateIssue issue => issue.Message + (issue.Detail == null ? "" : " " + issue.Detail),
        PuddingReviews.Contracts.ReviewException review => review.Code,
        OperationCanceledException or TimeoutException => "check_timeout",
        _ => ex.GetType().Name
    };

    internal static async Task<StageCheck> MeasureAsync(string name, Func<Task<StageCheck>> action, string? log = null)
    {
        var watch = Stopwatch.StartNew();
        StageCheck result;
        try { result = await action(); }
        catch (Exception ex) { result = new(name, false, 0, Error(ex)); }
        return result with { Name = name, ElapsedMs = watch.ElapsedMilliseconds, LogPath = log };
    }

    internal static async Task<StageCheck[]> MachineAsync(TaskGateSnapshot snapshot,
        ITaskStageCheckProcess process, CancellationToken ct)
    {
        var checks = new List<StageCheck>();
        var root = Directory.CreateTempSubdirectory("pudding-stage-");
        var tree = snapshot.Policy.Worktree;
        var built = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var check in snapshot.Policy.Checks.Where(c => snapshot.Selected.Contains(c.Id)))
        {
            var project = "./" + check.Project;
            if (!built.TryGetValue(project, out var ok))
            {
                var log = Path.Combine(root.FullName, check.Id + ".build.log");
                var build = await MeasureAsync("build/" + check.Id, async () =>
                {
                    if (!File.Exists(Path.Combine(tree, project))) throw new GateIssue("missing_project", true, project);
                    var exit = await process.RunAsync(tree, ["build", project, "--nologo", "-p:NuGetAudit=false"], log, ct).WaitAsync(ct);
                    return new("", exit.Code == 0, 0, $"exit={exit.Code} {exit.Tail}");
                }, log);
                checks.Add(build);
                built[project] = ok = build.Passed;
            }
            if (!ok || ct.IsCancellationRequested) continue;
            var testLog = Path.Combine(root.FullName, check.Id + ".test.log");
            checks.Add(await MeasureAsync("test/" + check.Id, async () =>
            {
                var trx = check.Id + ".trx";
                var filter = string.Join('|', check.Tests.Select(t => "FullyQualifiedName=" + t));
                var exit = await process.RunAsync(tree, ["test", project, "--no-build", "--no-restore", "-p:CollectCoverage=false", "--filter", filter,
                    "--logger", "trx;LogFileName=" + trx, "--results-directory", root.FullName], testLog, ct).WaitAsync(ct);
                var info = new FileInfo(Path.Combine(root.FullName, trx));
                try
                {
                    if (!info.Exists) throw new GateIssue("missing_trx");
                    if (info.LinkTarget != null || info.Length > 16 * 1024 * 1024) throw new GateIssue("invalid_trx");
                    var report = TaskGateMachine.Verify(await File.ReadAllBytesAsync(info.FullName, ct), check.Tests, exit.Code, null);
                    var failed = string.Join(", ", report.FailedTargets ?? []);
                    return new("", report.Failed == 0, 0, $"{report.Passed}/{report.Executed} {failed} {exit.Tail}", TrxHash: report.TrxHash);
                }
                catch (Exception ex)
                {
                    return new("", false, 0, $"{Error(ex)} exit={exit.Code} {exit.Tail}");
                }
            }, testLog));
        }
        return checks.ToArray();
    }
}
