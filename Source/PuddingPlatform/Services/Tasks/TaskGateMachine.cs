using System.Xml;
using System.Xml.Linq;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Services.Tasks;

internal interface ITaskGateTestProcess
{
    Task<int> ExecuteAsync(string name, string image, string source, string results, string project,
        string filter, CancellationToken ct);
}

// Only the disposable copy and the empty result directory are mounted. The SDK image must carry
// offline dependencies. No host fallback, daemon socket, network or host environment in the test.
internal sealed class TaskGateContainer : ITaskGateTestProcess
{
    public async Task<int> ExecuteAsync(string name, string image, string source, string results, string project,
        string filter, CancellationToken ct)
    {
        Task<int> Docker(CancellationToken token, params string[] args) =>
            GateProcess.ExecuteAsync("docker", source, Stream.Null, token, args);

        // Deterministic name per run. Reap an orphan before reusing its slot after a host crash.
        await Docker(ct, "rm", "-f", name);
        try
        {
            return await Docker(ct, "run", "--rm", "--pull=never", "--name", name, "--network=none",
                "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges", "--pids-limit=512",
                "--memory=4g", "--cpus=2", "--tmpfs=/tmp:rw,exec,size=1g", "--env=DOTNET_CLI_HOME=/tmp",
                "--mount", $"type=bind,source={source},target=/src", "--workdir=/src",
                "--mount", $"type=bind,source={results},target=/reports", "--entrypoint=dotnet", image,
                "test", "./" + project, "-p:NuGetAudit=false", "--filter", filter,
                "--logger", "trx;LogFileName=gate.trx", "--results-directory", "/reports");
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await Docker(cleanup.Token, "rm", "-f", name);
            }
        }
    }
}

internal sealed record GateMachineEvidence(TaskGateReport Report, byte[] Original, byte[]? Mutant);

internal sealed class TaskGateMachine(ITaskGateTestProcess process)
{
    internal async Task<GateMachineEvidence> RunAsync(string run, TaskGateSnapshot snapshot, TaskGateDefinition check,
        CancellationToken ct)
    {
        var start = DateTimeOffset.UtcNow;
        var (baseline, original) = await TestAsync(run, snapshot, check, null, ct);
        TaskGateTest? mutant = null;
        byte[]? mutated = null;
        string? failure = baseline.Failed > 0 ? "test_failed" : null;
        if (failure == null && check.Mutation is { } mutation)
        {
            (mutant, mutated) = await TestAsync(run, snapshot, check, mutation, ct);
            if (mutant.Failed == 0) failure = "mutation_survived";
        }
        return new(new(check.Id, GateJson.Hash(GateJson.Serialize(check)), start, DateTimeOffset.UtcNow,
            baseline, mutant, failure), original, mutated);
    }

    private async Task<(TaskGateTest, byte[])> TestAsync(string run, TaskGateSnapshot snapshot,
        TaskGateDefinition check, TaskGateMutation? mutation, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("pudding-gate-");
        try
        {
            var source = root.CreateSubdirectory("source").FullName;
            var results = root.CreateSubdirectory("results").FullName;
            await new TaskGateGit(snapshot.Policy).ExportAsync(snapshot.Commit, source, ct);
            if (!File.Exists(Path.Combine(source, check.Project))) throw new GateIssue("missing_project", true, check.Id);
            if (mutation != null)
            {
                var file = Path.Combine(source, mutation.File);
                if (!File.Exists(file)) throw new GateIssue("mutation_target_missing", true, check.Id);
                var text = await File.ReadAllTextAsync(file, ct);
                var i = text.IndexOf(mutation.Before, StringComparison.Ordinal);
                if (i < 0 || i != text.LastIndexOf(mutation.Before, StringComparison.Ordinal))
                    throw new GateIssue("mutation_not_unique", true, check.Id);
                await File.WriteAllTextAsync(file, text.Replace(mutation.Before, mutation.After, StringComparison.Ordinal), ct);
            }
            string[] targets = mutation == null ? check.Tests : [mutation.Test];
            var filter = string.Join('|', targets.Select(t => "FullyQualifiedName=" + t));
            var exit = await process.ExecuteAsync("pudding-gate-" + run, snapshot.Policy.Image, source,
                results, check.Project, filter, ct);
            var fileInfo = new FileInfo(Path.Combine(results, "gate.trx"));
            if (!fileInfo.Exists || exit is not (0 or 1))
            {
                if (exit == 0) throw new GateIssue("missing_trx", true, check.Id);
                throw new IOException("Test process failed without a usable report.");
            }
            if (fileInfo.LinkTarget != null || fileInfo.Length > 16 * 1024 * 1024)
                throw new GateIssue("invalid_trx");
            var bytes = await File.ReadAllBytesAsync(fileInfo.FullName, ct);
            return (Verify(bytes, targets, exit, mutation), bytes);
        }
        finally { root.Delete(true); }
    }

    internal static TaskGateTest Verify(byte[] bytes, string[] targets, int exit, TaskGateMutation? mutation)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        try
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            var ns = root.Name.Namespace;
            // MSTest's displayed testName may be just the method. Bind it through the TRX testId.
            var definitions = root.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest")
                .ToDictionary(x => (string)x.Attribute("id")!, x => x.Element(ns + "TestMethod"));
            if (definitions != null)
                foreach (var row in root.Element(ns + "Results")!.Elements())
                {
                    if (!definitions.TryGetValue((string?)row.Attribute("testId") ?? "", out var method) || method == null)
                        throw new GateIssue("invalid_trx");
                    var cls = ((string?)method.Attribute("className"))?.Split(',')[0];
                    var name = (string?)method.Attribute("name");
                    var resolved = $"{cls}.{name}";
                    var displayed = (string?)row.Attribute("testName");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cls) ||
                        displayed != name && displayed != resolved) throw new GateIssue("unknown_test_identity");
                    row.SetAttributeValue("testName", resolved);
                }
            if (exit == 0)
            {
                using var normalized = new MemoryStream();
                root.Save(normalized);
                normalized.Position = 0;
                PuddingPipelinePolicy.Contracts.PipelineTrxEvidence trx;
                try { trx = PipelineTrxReader.Read(normalized, targets); }
                catch (InvalidDataException ex)
                {
                    throw new GateIssue("coverage_gap", true, GateJson.Serialize(new { targets, hash, issue = ex.Message }));
                }
                if (trx.Skipped != 0 || trx.Executed != targets.Length || !targets.ToHashSet().SetEquals(trx.PassedTargets))
                    throw new GateIssue("coverage_gap", true, GateJson.Serialize(new { missing = targets.Except(trx.PassedTargets), hash }));
                return new(exit, trx.Executed, trx.Passed, trx.Failed, hash, targets);
            }

            // Non-zero alone may be a compilation failure, timeout or crash. Require exact rows and counters.
            var summary = root.Elements(ns + "ResultSummary").Single();
            var counts = summary.Elements(ns + "Counters").Single();
            var results = root.Elements(ns + "Results").Single().Elements().ToArray();
            var failed = results.Where(x => (string?)x.Attribute("outcome") == "Failed").ToArray();
            if (exit != 1 || root.Name.LocalName != "TestRun" || (string?)summary.Attribute("outcome") != "Failed" ||
                results.Length != targets.Length || failed.Length == 0 ||
                results.Any(x => x.Name != ns + "UnitTestResult" || (string?)x.Attribute("outcome") is not ("Passed" or "Failed")) ||
                !targets.ToHashSet().SetEquals(results.Select(x => (string?)x.Attribute("testName") ?? "")) ||
                (int?)counts.Attribute("total") != targets.Length || (int?)counts.Attribute("executed") != targets.Length ||
                (int?)counts.Attribute("failed") != failed.Length || (int?)counts.Attribute("passed") != targets.Length - failed.Length ||
                counts.Attributes().Any(a => a.Name.LocalName is not ("failed" or "passed" or "total" or "executed") && a.Value != "0"))
                throw new IOException("Abnormal test process.");
            if (mutation != null && (failed.Length != 1 || (string?)failed[0].Attribute("testName") != mutation.Test ||
                failed[0].Element(ns + "Output")?.Element(ns + "ErrorInfo")?.Element(ns + "Message")?.Value
                    .Contains(mutation.Assertion, StringComparison.Ordinal) != true))
                throw new GateIssue("mutation_unrelated_failure");
            return new(exit, results.Length, results.Length - failed.Length, failed.Length, hash, targets,
                failed.Select(x => (string)x.Attribute("testName")!).Order(StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new GateIssue("invalid_trx");
        }
    }
}
