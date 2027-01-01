using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace PuddingMechanicalGates;

/// <summary>Independent pre-verification check. The caller owns task state, retries and session routing.</summary>
public sealed class MechanicalStaticGateRunner
{
    private readonly string repository;
    private readonly string workspace;
    private readonly ReceiptSigner signer;

    public MechanicalStaticGateRunner(string repositoryRoot, string workspaceRoot, ReadOnlySpan<byte> signingKey)
    {
        repository = GatePaths.Root(repositoryRoot);
        workspace = GatePaths.Root(workspaceRoot);
        signer = new(signingKey);
    }

    public bool VerifyReceipt(MechanicalGateRequest request, MechanicalGateReceipt receipt)
    {
        try { return signer.Verify(request, repository, GateOptions.Load(workspace), receipt); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public Task<MechanicalGateResult> RunAsync(MechanicalGateRequest request, CancellationToken cancellation = default)
    {
        var snapshot = request with { WriteScopes = request.WriteScopes?.ToArray() ?? [] };
        return new MechanicalGateRun(this, snapshot, cancellation).ExecuteAsync();
    }

    private sealed class MechanicalGateRun(MechanicalStaticGateRunner owner, MechanicalGateRequest request, CancellationToken cancellation)
    {
        private readonly List<MechanicalCheck> checks = [];
        private GateOptions options = new();
        private string root = "";
        private string suite = GateOptions.Git;
        private string step = "validate worktree";

        internal async Task<MechanicalGateResult> ExecuteAsync()
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                root = GatePaths.Validate(owner.repository, owner.workspace, request);
                step = "load config/static-gates.json";
                options = GateOptions.Load(owner.workspace);
                await CheckCheckoutAsync();
                var diff = await GitAsync("diff", "--name-only", "--no-renames", "-z", request.BaseCommit + "..HEAD", "--");
                var changed = diff.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                var started = Stopwatch.GetTimestamp();
                step = "check WriteScopes";
                GitHygiene.CheckScopes(changed, request.WriteScopes);
                List<string> current = [];
                foreach (var batch in GatePlan.Batches(changed))
                {
                    var tree = await GitAsync(["ls-tree", "-l", "-z", "HEAD", "--", .. batch]);
                    step = "check package-lock.json, file size and credential patterns";
                    current.AddRange(GitHygiene.CheckFiles(root, tree, options.MaxFileBytes));
                }
                checks.Add(Check(GateOptions.Git, ".", "check WriteScopes and file hygiene", 0,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    $"{changed.Length} changed paths, {current.Count} files checked."));

                string[] projects = [];
                if (changed.Any(GatePlan.DotNetChange) && !options.DisabledSuites.Contains(GateOptions.DotNet))
                    projects = (await GitAsync("ls-files", "-z", "--", "*.csproj")).Split('\0', StringSplitOptions.RemoveEmptyEntries);

                suite = GateOptions.DotNet;
                step = "resolve affected projects";
                foreach (var command in GatePlan.Select(root, changed, current.ToArray(), projects, options))
                {
                    suite = GateOptions.Git;
                    step = "validate worktree";
                    GatePaths.Validate(owner.repository, owner.workspace, request);
                    await ExecuteCommandAsync(command);
                    if (checks[^1] is { Required: true, ExitCode: not 0 }) return Failed();
                }

                // Build scripts may have changed HEAD or left tracked or untracked edits.
                await CheckCheckoutAsync();
                cancellation.ThrowIfCancellationRequested();
                var evidence = checks.ToArray();
                var signature = owner.signer.Sign(request, owner.repository, options, evidence);
                return new(new(request.HeadCommit, request.BaseCommit, request.Branch, evidence, signature), null, evidence);
            }
            catch (Exception ex) when (ExpectedError(ex))
            {
                if (checks.LastOrDefault() is not { Required: true, ExitCode: not 0 })
                    checks.Add(Check(suite, ".", step, 1, 0, ex.Message));
                return Failed();
            }
        }

        private MechanicalGateResult Failed() => new(null, checks[^1], checks.ToArray());

        private async Task CheckCheckoutAsync()
        {
            suite = GateOptions.Git;
            step = "validate worktree";
            GatePaths.Validate(owner.repository, owner.workspace, request);
            var info = (await GitAsync("rev-parse", "--show-toplevel", "HEAD", "--symbolic-full-name", "HEAD"))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var branch = request.Branch.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? request.Branch : "refs/heads/" + request.Branch;
            if (info.Length != 3 || !Path.GetFullPath(info[0]).Equals(root, GatePaths.Comparison) ||
                !info[1].Equals(request.HeadCommit, StringComparison.OrdinalIgnoreCase) || info[2] != branch)
                throw new InvalidDataException("Worktree, branch or head_commit differs from assignment.");
            // The frontend ignores this file, so even a clean Git status cannot rule it out.
            const string lockFile = GatePlan.Web + "/package-lock.json";
            step = "check " + lockFile;
            if (File.Exists(Path.Combine(root, lockFile)))
                throw new InvalidDataException($"Forbidden package-lock.json: {lockFile}");
            var status = await GitAsync("status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none");
            if (status.Length > 0) throw new InvalidDataException("Dirty worktree:\n" + status);
        }

        private async Task<string> GitAsync(params string[] args)
        {
            var command = new GateCommand(GateOptions.Git, "git", args);
            step = command.ToString();
            var output = await ExecuteCommandAsync(command);
            if (checks[^1].ExitCode != 0) throw new InvalidDataException(checks[^1].Diagnostic);
            // Never allow a truncated list of paths to narrow the scope of a check.
            if (output!.Truncated || output.GitOutput.Contains('\uFFFD'))
                throw new InvalidDataException("Incomplete or invalid UTF-8 Git output.");
            return output.GitOutput;
        }

        private async Task<GateProcessOutput?> ExecuteCommandAsync(GateCommand command)
        {
            var started = Stopwatch.GetTimestamp();
            GateProcessOutput? output = null;
            string diagnostic;
            try
            {
                output = await GateProcess.ExecuteAsync(root, command, options, cancellation);
                diagnostic = output.TimedOut ? $"Timed out after {options.TimeoutSeconds}s.\n" : "";
                diagnostic += output.Diagnostic;
            }
            catch (Exception ex) when (ExpectedError(ex))
            {
                diagnostic = ex.Message;
            }
            checks.Add(Check(command.Suite, command.Directory, command.ToString(), output?.ExitCode ?? -1,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, diagnostic,
                output?.Truncated ?? false, output?.TimedOut ?? false, command.Required));
            return output;
        }

        private MechanicalCheck Check(string suite, string directory, string command, int exit, long elapsed,
            string diagnostic, bool truncated = false, bool timedOut = false, bool required = true)
        {
            using var lines = new StringReader(GitHygiene.Redact(diagnostic));
            var text = new StringBuilder();
            for (int i = 0; i < GateDiagnostics.MaxLines && lines.ReadLine() is { } line; i++)
            {
                if (i != 0) text.Append('\n');
                text.Append(line);
            }
            var clipped = GateDiagnostics.Clip(text.ToString(), options.MaxOutputBytes);
            return new(suite, directory, command, exit, elapsed, clipped,
                truncated || lines.Peek() >= 0 || clipped.Length < text.Length, timedOut, required);
        }

        private static bool ExpectedError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or Win32Exception or JsonException or XmlException or NotSupportedException;
    }
}
