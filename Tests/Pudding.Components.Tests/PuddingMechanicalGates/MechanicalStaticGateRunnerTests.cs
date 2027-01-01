using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingMechanicalGates;

namespace PuddingMechanicalGatesTests;

[TestClass]
[TestCategory("Component.PuddingMechanicalGates")]
public sealed class MechanicalStaticGateRunnerTests
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("gate tests ");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private string Main => Path.Combine(sandbox.FullName, "main");
    private string Tree => Path.Combine(sandbox.FullName, "交付 tree");
    private string Workspace => Path.Combine(sandbox.FullName, "workspace");
    private MechanicalStaticGateRunner Runner => new(Main, Workspace, key);
    private string baseline = "";

    [TestInitialize]
    public void SetUp()
    {
        Directory.CreateDirectory(Main);
        Directory.CreateDirectory(Workspace);
        Git(Main, "init", "-b", "main");
        File.WriteAllText(Path.Combine(Main, "untouched.txt"), "original");
        Git(Main, "add", "untouched.txt");
        Git(Main, "commit", "-m", "base");
        baseline = Git(Main, "rev-parse", "HEAD");
        Git(Main, "worktree", "add", "-b", "feature", Tree);
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var file in sandbox.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        sandbox.Delete(true);
    }

    private static string Git(string root, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var k in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(k);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var arg in new[] { "-c", "core.hooksPath=/dev/null", "-c", "user.name=gate", "-c", "user.email=gate@example.org" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        if (!p.WaitForExit(15000))
        {
            p.Kill(true);
            Assert.Fail("Git fixture timed out.");
        }
        Assert.AreEqual(0, p.ExitCode, p.StandardError.ReadToEnd());
        return p.StandardOutput.ReadToEnd().Trim();
    }

    private static void Write(string root, string file, string content)
    {
        var target = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, content);
    }

    private void Configure(string json) => Write(Workspace, "config/static-gates.json", json);

    // The fixture uses only Git and the SDK already running this suite. No Python or pnpm installation needed.
    private MechanicalGateRequest Script(string body, bool required = true, int timeout = 30, int maxBytes = 16384)
    {
        Configure(JsonSerializer.Serialize(new
        {
            timeoutSeconds = timeout, maxOutputBytes = maxBytes,
            extensions = new[] { new { id = "fixture", fileName = "dotnet", arguments = new[] { "msbuild", "-nologo", "check.proj" }, required } }
        }));
        return Commit("check.proj", $"<Project><Target Name=\"Check\">{body}</Target></Project>");
    }

    private MechanicalGateRequest Commit(string path = "area/file.txt", string text = "hello")
    {
        Write(Tree, path, text);
        Git(Tree, "add", "--", path);
        Git(Tree, "commit", "-m", "deliver");
        return new(Tree, "feature", baseline, Git(Tree, "rev-parse", "HEAD"), ["."]);
    }

    private static MechanicalCheck Failed(MechanicalGateResult result, string suite = GateOptions.Git)
    {
        Assert.IsFalse(result.Passed);
        Assert.IsNull(result.Receipt);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(suite, result.Failure.SuiteId, result.Failure.Diagnostic);
        Assert.AreNotEqual(0, result.Failure.ExitCode);
        Assert.AreSame(result.Checks[^1], result.Failure);
        return result.Failure;
    }

    [TestMethod]
    public async Task SignedReceiptBindsAssignmentConfigurationAndAllCommands()
    {
        var request = Commit("area/中文 文件.txt") with { WriteScopes = ["area"] };
        var result = await Runner.RunAsync(request);
        Assert.IsTrue(result.Passed, result.Failure?.Diagnostic);
        var receipt = JsonSerializer.Deserialize<MechanicalGateReceipt>(JsonSerializer.Serialize(result.Receipt))!;
        Assert.AreEqual(request.HeadCommit, receipt.HeadCommit);
        Assert.IsTrue(receipt.Checks.All(c => c.ExitCode == 0 && c.ElapsedMilliseconds >= 0));
        Assert.IsTrue(receipt.Checks.Any(c => c.Command.Contains(request.BaseCommit + "..HEAD", StringComparison.Ordinal)));
        Assert.IsTrue(Runner.VerifyReceipt(request, receipt));
        Assert.IsFalse(new MechanicalStaticGateRunner(Main, Workspace, RandomNumberGenerator.GetBytes(32)).VerifyReceipt(request, receipt));
        Assert.IsFalse(Runner.VerifyReceipt(request with { WriteScopes = ["."] }, receipt));
        Assert.IsFalse(Runner.VerifyReceipt(request with { HeadCommit = baseline }, receipt with { HeadCommit = baseline }));
        Assert.IsFalse(Runner.VerifyReceipt(request, receipt with { Checks = receipt.Checks[1..] }));
        Assert.IsFalse(Runner.VerifyReceipt(request, receipt with { Signature = "invalid" }));
        Configure("""{"disabledSuites":["frontend_static_budget"]}""");
        Assert.IsFalse(Runner.VerifyReceipt(request, receipt));
        Configure("{}");
        receipt.Checks[0] = receipt.Checks[0] with { ExitCode = 2 };
        Assert.IsFalse(Runner.VerifyReceipt(request, receipt));
    }

    [TestMethod]
    public async Task RejectsMainNestedUnregisteredWrongBranchHeadAndInvalidBase()
    {
        var request = Commit();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            GatePaths.Validate(Main, Workspace, request with { Worktree = Main }));
        // A copied gitfile alone must not authorize a different directory to use this checkout.
        var impostor = Directory.CreateDirectory(Path.Combine(sandbox.FullName, "copy")).FullName;
        File.Copy(Path.Combine(Tree, ".git"), Path.Combine(impostor, ".git"));
        foreach (var invalid in new[]
        {
            request with { Worktree = impostor },
            request with { Worktree = Main, Branch = "main", HeadCommit = baseline },
            request with { Worktree = Workspace }, request with { Worktree = Path.Combine(Tree, "area") },
            request with { Branch = "other" }, request with { HeadCommit = baseline },
            request with { BaseCommit = "--help" }, request with { WriteScopes = [] },
            request with { WriteScopes = ["../area"] }
        })
            Failed(await Runner.RunAsync(invalid));
        Assert.AreEqual("", Git(Main, "status", "--porcelain"));
    }

    [TestMethod]
    public async Task DirtyTrackedAndUntrackedFilesBlockBeforeBuild()
    {
        var request = Commit("area/new.cs");
        Write(Tree, "extra.txt", "untracked");
        Assert.Contains("extra.txt", Failed(await Runner.RunAsync(request)).Diagnostic);
        File.Delete(Path.Combine(Tree, "extra.txt"));
        Write(Tree, "untouched.txt", "modified");
        Assert.Contains("untouched.txt", Failed(await Runner.RunAsync(request)).Diagnostic);
    }

    [TestMethod]
    public async Task ScopeMatchesWholeSegmentsAndChecksBothSidesOfRenames()
    {
        var request = Commit("area2/page.ts") with { WriteScopes = ["area"] };
        Assert.Contains("area2/page.ts", Failed(await Runner.RunAsync(request)).Diagnostic);
        Git(Tree, "mv", "untouched.txt", "area2/renamed.txt");
        request = Commit("area2/file.txt") with { WriteScopes = ["area2"] };
        Assert.Contains("untouched.txt", Failed(await Runner.RunAsync(request)).Diagnostic);
    }

    [TestMethod]
    [DataRow("area/package-lock.json", "{}", "package-lock")]
    [DataRow("area/secret.txt", "private", "credential")]
    [DataRow("area/oversize.bin", "0123456789", "exceeds")]
    public async Task HygieneBlocksLockFilesCredentialPatternsAndLargeFiles(string path, string content, string rule)
    {
        if (rule == "credential") content = "apiKey=" + new string('a', 32);
        if (rule == "exceeds") Configure("""{"maxFileBytes":9}""");
        var result = await Runner.RunAsync(Commit(path, content));
        Assert.Contains(rule, Failed(result).Diagnostic);
        if (rule == "credential") Assert.DoesNotContain(content, JsonSerializer.Serialize(result));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task IgnoredFrontendLockBlocksBeforeAndAfterCommands(bool preexisting)
    {
        const string path = GatePlan.Web + "/package-lock.json";
        baseline = Commit(GatePlan.Web + "/.gitignore", "package-lock.json\n").HeadCommit;
        var request = Script($"<WriteLinesToFile File=\"{path}\" Lines=\"generated\"/>");
        if (preexisting) Write(Tree, path, "{}");
        Assert.AreEqual(path, Git(Tree, "check-ignore", path));

        var result = await Runner.RunAsync(request);
        Assert.Contains(path, Failed(result).Diagnostic);
        Assert.AreEqual(!preexisting, result.Checks.Any(c => c.SuiteId == "fixture"));
        Assert.IsTrue(File.Exists(Path.Combine(Tree, path)));
        Assert.AreEqual("", Git(Tree, "status", "--porcelain"));
    }

    [TestMethod]
    public async Task TruncatedGitDataIsNeverTreatedAsACompleteDiff()
    {
        Configure("""{"maxOutputBytes":256}""");
        string[] files = Enumerable.Range(0, 24).Select(i => $"area/long-name-{i}.txt").ToArray();
        foreach (var file in files) Write(Tree, file, "hello");
        Git(Tree, ["add", "--", .. files]);
        var failure = Failed(await Runner.RunAsync(Commit()));
        Assert.Contains("git diff", failure.Command);
        Assert.Contains("Incomplete", failure.Diagnostic);
    }

    [TestMethod]
    public async Task RequiredFailureKeepsExitCodeAndFirstEightyLinesAndStopsLaterCommands()
    {
        var messages = string.Concat(Enumerable.Range(0, 100).Select(i => $"<Message Importance=\"high\" Text=\"error {i}\"/>"));
        var request = Script(messages + "<Error Text=\"reject\"/>");
        Configure("""
            {"extensions":[
              {"id":"first","fileName":"dotnet","arguments":["msbuild","-nologo","check.proj"]},
              {"id":"later","fileName":"dotnet","arguments":["--version"]}]}
            """);
        var result = await Runner.RunAsync(request);
        var failure = Failed(result, "first");
        Assert.IsFalse(result.Checks.Any(c => c.SuiteId == "later"));
        Assert.AreEqual("dotnet msbuild -nologo check.proj", failure.Command);
        Assert.AreEqual(1, failure.ExitCode);
        Assert.IsTrue(failure.Truncated);
        Assert.HasCount(80, failure.Diagnostic.Split('\n'));
        Assert.StartsWith("error 0\n", failure.Diagnostic.TrimStart());
        Assert.EndsWith("error 79", failure.Diagnostic);
    }

    [TestMethod]
    [DataRow(16384)]
    [DataRow(512)]
    public async Task LateCompilerErrorSurvivesProgressBeyondLineOrByteLimit(int maxBytes)
    {
        var progress = string.Concat(Enumerable.Range(0, 90)
            .Select(i => $"<Message Importance=\"high\" Text=\"building project {i}\"/>"));
        var request = Script(progress + "<Error Code=\"CS1002\" Text=\"missing semicolon\"/>", maxBytes: maxBytes);
        var failure = Failed(await Runner.RunAsync(request), "fixture");
        Assert.IsTrue(failure.Truncated);
        Assert.Contains("CS1002", failure.Diagnostic.Split('\n')[0]);
        Assert.Contains("missing semicolon", failure.Diagnostic);
        Assert.Contains("building project", failure.Diagnostic);
        Assert.IsLessThanOrEqualTo(80, failure.Diagnostic.Split('\n').Length);
        if (maxBytes == 16384) Assert.HasCount(80, failure.Diagnostic.Split('\n'));
        Assert.IsLessThanOrEqualTo(maxBytes, Encoding.UTF8.GetByteCount(failure.Diagnostic));
    }

    [TestMethod]
    [DataRow(79, 262144)]
    [DataRow(80, 262144)]
    [DataRow(90, 262144)]
    [DataRow(10, 512)]
    public async Task CompilerErrorSurvivesNumberedWarnings(int warningCount, int maxBytes)
    {
        var source = string.Concat(Enumerable.Repeat("#warning noisy build\n", warningCount))
            + "class Foo { public int Value() { return 1 } }";
        baseline = Commit("Foo.cs", source).HeadCommit;
        var request = Script("""<Csc Sources="Foo.cs" TargetType="library" />""", maxBytes: maxBytes);
        var failure = Failed(await Runner.RunAsync(request), "fixture");

        Assert.AreEqual(1, failure.ExitCode);
        Assert.AreEqual("dotnet msbuild -nologo check.proj", failure.Command);
        var lines = failure.Diagnostic.Split('\n');
        Assert.Contains($"Foo.cs({warningCount + 1},", lines[0]);
        Assert.Contains("CS1002", lines[0]);
        Assert.Contains("CS1030", lines[1]);
        Assert.IsLessThanOrEqualTo(maxBytes, Encoding.UTF8.GetByteCount(failure.Diagnostic));
        Assert.AreEqual(warningCount > 79 || maxBytes == 512, failure.Truncated);
        if (maxBytes == 512)
        {
            Assert.IsLessThan(warningCount + 1, lines.Length);
            return;
        }
        Assert.HasCount(80, lines);
        Assert.AreEqual(79, lines.Count(line => line.Contains("CS1030", StringComparison.Ordinal)));
        Assert.Contains("Foo.cs(79,", lines[^1]);
    }

    [TestMethod]
    [DataRow("warning TS6133: unused variable", "error TS2322: incompatible types", true)]
    [DataRow("warning CS1030: #warning: 'error'", "fatal: build aborted", false)]
    [DataRow("警告 CS1030: 可能发生错误", "错误 CS1002: 缺少分号", true)]
    [DataRow("警告 TS6133: 未使用", "Foo.cs(91,43): 应输入 ;", false)]
    [DataRow("TS6133: unused variable", "error: compilation aborted", false)]
    public async Task ExplicitErrorDisplacesFullDiagnosticBudgetAcrossPipes(string context, string error, bool errorOnStderr)
    {
        const int limit = 256;
        var output = new GateDiagnostics(limit);
        var full = context + new string('x', limit - Encoding.UTF8.GetByteCount(context));
        using var diagnostics = new MemoryStream(Encoding.UTF8.GetBytes(full));
        using var failure = new MemoryStream(Encoding.UTF8.GetBytes(error));
        await output.DrainAsync(diagnostics, !errorOnStderr, CancellationToken.None);
        Assert.AreEqual(full, output.Text);
        Assert.IsFalse(output.Truncated);

        await output.DrainAsync(failure, errorOnStderr, CancellationToken.None);
        Assert.IsTrue(output.Truncated);
        Assert.StartsWith(error + "\n" + context, output.Text);
        Assert.AreEqual(limit, Encoding.UTF8.GetByteCount(output.Text));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DiagnosticsShareUtf8BudgetAcrossPipesAndKeepUnterminatedError(bool errorOnStderr)
    {
        var output = new GateDiagnostics(256);
        using var noise = new MemoryStream(Encoding.UTF8.GetBytes(new string('进', 9000) + "\r\n"));
        using var failure = new MemoryStream(Encoding.UTF8.GetBytes("错误 CS1002 缺少分号"));
        await output.DrainAsync(noise, !errorOnStderr, CancellationToken.None);
        await output.DrainAsync(failure, errorOnStderr, CancellationToken.None);
        Assert.IsTrue(output.Truncated);
        Assert.StartsWith("错误 CS1002 缺少分号\n进", output.Text);
        Assert.DoesNotContain("\uFFFD", output.Text);
        Assert.IsLessThanOrEqualTo(256, Encoding.UTF8.GetByteCount(output.Text));
    }

    [TestMethod]
    public async Task OptionalFailureIsBoundedAndSuccessfulReceiptIncludesIt()
    {
        var request = Script($"<Error Text=\"{new string('汉', 30000)}\"/>", required: false, maxBytes: 512);
        var result = await Runner.RunAsync(request);
        Assert.IsTrue(result.Passed, result.Failure?.Diagnostic);
        var check = result.Checks.Single(c => c.SuiteId == "fixture");
        Assert.AreEqual(1, check.ExitCode);
        Assert.IsTrue(check.Truncated);
        Assert.IsLessThanOrEqualTo(512, Encoding.UTF8.GetByteCount(check.Diagnostic));
        Assert.IsTrue(Runner.VerifyReceipt(request, result.Receipt!));
    }

    [TestMethod]
    public async Task TimeoutFailsAndCallerCancellationIsNotAReceipt()
    {
        string sleep = OperatingSystem.IsWindows() ? "powershell.exe -NoProfile -Command Start-Sleep 20" : "sleep 20";
        var request = Script($"<Exec Command=\"{sleep}\"/>", timeout: 1);
        var failure = Failed(await Runner.RunAsync(request), "fixture");
        Assert.IsTrue(failure.TimedOut);
        Assert.AreEqual(124, failure.ExitCode);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Runner.RunAsync(request, new CancellationToken(true)));
    }

    [TestMethod]
    public async Task CommandsOnlyRunInsideAssignedTreeAndFinalStatusMustRemainClean()
    {
        var request = Script("<WriteLinesToFile File=\"changed.txt\" Lines=\"post\"/>");
        var failure = Failed(await Runner.RunAsync(request));
        Assert.Contains("changed.txt", failure.Diagnostic);
        Assert.IsTrue(File.Exists(Path.Combine(Tree, "changed.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(Main, "changed.txt")));
    }

    [TestMethod]
    public async Task CannotIssueAReceiptForAnEarlierHead()
    {
        var request = Script("<Exec Command=\"git -c core.hooksPath=/dev/null -c user.name=test -c user.email=test@example.org commit --allow-empty -m drift\"/>");
        var failure = Failed(await Runner.RunAsync(request));
        Assert.Contains("head_commit", failure.Diagnostic);
        Assert.AreNotEqual(request.HeadCommit, Git(Tree, "rev-parse", "HEAD"));
        Assert.AreEqual(baseline, Git(Main, "rev-parse", "HEAD"));
    }

    [TestMethod]
    public async Task DisabledDocsAreSkippedAndMissingRequiredScriptFailsClosed()
    {
        Configure("""{"disabledSuites":["docs_frontmatter_links"]}""");
        var request = Commit("Docs/example.md");
        Assert.IsTrue((await Runner.RunAsync(request)).Passed);
        Configure("{}");
        var failure = Failed(await Runner.RunAsync(request), GateOptions.Docs);
        Assert.AreEqual("python Tools/Docs/front_matter.py --check --paths Docs/example.md", failure.Command);
    }

    [TestMethod]
    public async Task CheckoutCannotDisableHygieneOrInjectAWorkspaceCommand()
    {
        var request = Commit("config/static-gates.json", """{"extensions":[{"id":"not-trusted","fileName":"node","arguments":["no.js"]}]}""");
        Assert.IsTrue((await Runner.RunAsync(request)).Passed);
        foreach (var config in new[]
        {
            """{"disabledSuites":["git_hygiene_and_scope"]}""",
            """{"extensions":[{"id":"outside","fileName":"python","arguments":["../out.py"]}]}""",
            """{"extensions":[{"id":"shell","fileName":"cmd","arguments":["run"]}]}""",
            """{"timeoutSeconds":0}""", """{"maxOutputBytes":-1}"""
        })
        {
            Configure(config);
            Assert.AreEqual("load config/static-gates.json", Failed(await Runner.RunAsync(request)).Command);
        }
    }
}
