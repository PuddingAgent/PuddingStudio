using System.Text.Json;
using PuddingDesktop.Foundation;

namespace PuddingDesktop.FoundationTests;

/// <summary>
/// 原生文件夹选择器桥接协议（<see cref="ShellFolderPickerProtocol"/>）。
/// 重点是三条安全/兼容边界：谁能发起（来源）、请求长什么样（解析 fail-closed）、
/// 回给网页的 JSON 形状与前端 shellBridge.ts 逐字一致。
/// </summary>
[Trait("Component", "PuddingDesktop.Foundation")]
public sealed class ShellFolderPickerProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pudding-folderpicker-" + Guid.NewGuid().ToString("N"));

    public ShellFolderPickerProtocolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ── 请求解析 ───────────────────────────────────────────────

    [Fact]
    public void ParseRequest_AcceptsWellFormedRequest_IgnoringExtraFields()
    {
        var json = """{"type":"pudding.folderPicker.request","requestId":"fp-1.a:b_c","extra":42}""";

        Assert.True(ShellFolderPickerProtocol.TryParseRequest(json, out var request));
        Assert.Equal("fp-1.a:b_c", request!.RequestId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"pudding.folderPicker.request\"")]
    [InlineData("""{"requestId":"r1"}""")]
    [InlineData("""{"type":123,"requestId":"r1"}""")]
    [InlineData("""{"type":"pudding.docPanel.opened"}""")] // 其他桥消息：静默忽略
    [InlineData("""{"type":"pudding.folderPicker.request"}""")]
    [InlineData("""{"type":"pudding.folderPicker.request","requestId":""}""")]
    [InlineData("""{"type":"pudding.folderPicker.request","requestId":7}""")]
    [InlineData("""{"type":"pudding.folderPicker.request","requestId":"has space"}""")]
    [InlineData("""{"type":"pudding.folderPicker.request","requestId":"\ud800"}""")]
    [InlineData("""{"type":"\ud800","requestId":"r1"}""")]
    [InlineData("""{"type":"pudding.folderPicker.request","requestId":"<script>"}""")]
    [InlineData("""{"type":"Pudding.FolderPicker.Request","requestId":"r1"}""")] // 类型名区分大小写
    public void ParseRequest_RejectsAnythingThatIsNotAValidRequest(string? json)
    {
        Assert.False(ShellFolderPickerProtocol.TryParseRequest(json, out var request));
        Assert.Null(request);
    }

    [Fact]
    public void RequestId_LengthIsBounded()
    {
        Assert.True(ShellFolderPickerProtocol.IsValidRequestId(new string('a', ShellFolderPickerProtocol.MaxRequestIdLength)));
        Assert.False(ShellFolderPickerProtocol.IsValidRequestId(new string('a', ShellFolderPickerProtocol.MaxRequestIdLength + 1)));
    }

    // ── 来源可信 ───────────────────────────────────────────────

    [Theory]
    [InlineData("http://127.0.0.1:8081/admin/chat", true)]
    [InlineData("HTTP://127.0.0.1:8081/other", true)]
    [InlineData("http://127.0.0.1:8082/admin/", false)]   // 端口不同：同机另一个服务
    [InlineData("https://127.0.0.1:8081/admin/", false)]  // scheme 不同
    [InlineData("http://evil.example:8081/admin/", false)] // 外站
    [InlineData("http://127.0.0.1.evil.example:8081/", false)]
    [InlineData("http://evil.example@127.0.0.1:8081/", false)]
    [InlineData("about:blank", false)]
    [InlineData("data:text/html,<b>x</b>", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("/admin/relative", false)]
    public void IsTrustedSource_RequiresSameSchemeHostAndPort(string? source, bool expected)
    {
        var origin = new Uri("http://127.0.0.1:8081/");

        Assert.Equal(expected, ShellFolderPickerProtocol.IsTrustedSource(source, origin));
    }

    [Fact]
    public void IsTrustedSource_FailsClosedWhenNoWorkbenchIsLoaded()
    {
        Assert.False(ShellFolderPickerProtocol.IsTrustedSource("http://127.0.0.1:8081/admin/", null));
        Assert.False(ShellFolderPickerProtocol.IsTrustedSource("file:///index.html", new Uri("file:///")));
    }

    // ── 路径校验 ───────────────────────────────────────────────

    [Fact]
    public void ValidatePickedPath_AcceptsExistingAbsoluteDirectory_AndNormalizes()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        var dotted = Path.Combine(_root, "proj", "..", "proj");

        Assert.Equal(sub, ShellFolderPickerProtocol.ValidatePickedPath(dotted));
        Assert.Equal(sub, ShellFolderPickerProtocol.ValidatePickedPath("  " + sub + "  "));
    }

    [Fact]
    public void ValidatePickedPath_RejectsMissingRelativeFileAndGarbage()
    {
        var file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "x");

        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(Path.Combine(_root, "nope")));
        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(file));      // 是文件不是目录
        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(@"relative\dir"));
        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(null));
        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath("   "));
        Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(_root + "\0x"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(@"\"));
            Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(@"C:"));
            Assert.Null(ShellFolderPickerProtocol.ValidatePickedPath(@"\\?\" + _root));
        }
    }

    private static readonly Uri Origin = new("http://127.0.0.1:8081/");
    private const string Source = "http://127.0.0.1:8081/admin/";
    private const string Request = """{"type":"pudding.folderPicker.request","requestId":"r1"}""";

    [Fact]
    public async Task Bridge_RejectsUntrustedOrMalformedMessages_AndRequiresAckDelivery()
    {
        var calls = 0;
        var bridge = new ShellFolderPickerBridge(() => { calls++; return Task.FromResult<string?>(_root); }, ex => Assert.Fail(ex.Message));
        var replies = new List<string>();
        bool Post(string json) { replies.Add(json); return false; }
        await bridge.HandleAsync("http://127.0.0.1:9090/", Origin, Request, Post);
        await bridge.HandleAsync(Source, Origin, "{}", Post);
        Assert.Empty(replies);
        await bridge.HandleAsync(Source, Origin, Request, Post);
        Assert.Equal([ShellFolderPickerProtocol.BuildAck("r1")], replies);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Bridge_AcksBeforePick_RejectsSecondDialog_AndCorrelatesReplies()
    {
        var selection = new TaskCompletionSource<string?>();
        var calls = 0;
        var replies = new List<string>();
        var bridge = new ShellFolderPickerBridge(() => { calls++; return selection.Task; }, ex => Assert.Fail(ex.Message));
        bool Post(string json) { replies.Add(json); return true; }
        var first = bridge.HandleAsync(Source, Origin, Request, Post);
        Assert.Equal([ShellFolderPickerProtocol.BuildAck("r1")], replies);
        await bridge.HandleAsync(Source, Origin, Request.Replace("r1", "r2"), Post);
        Assert.Equal(1, calls);
        Assert.Equal(ShellFolderPickerProtocol.BuildAck("r2"), replies[1]);
        using var error = JsonDocument.Parse(replies[2]);
        Assert.Equal("r2", error.RootElement.GetProperty("requestId").GetString());
        Assert.Equal("error", error.RootElement.GetProperty("status").GetString());
        selection.SetResult(_root);
        await first;
        Assert.Equal(ShellFolderPickerProtocol.BuildPicked("r1", _root), replies[3]);
    }

    [Fact]
    public async Task Bridge_DropsResultsAfterNavigation_ThenAllowsNewRequest()
    {
        var selection = new TaskCompletionSource<string?>();
        var bridge = new ShellFolderPickerBridge(() => selection.Task, ex => Assert.Fail(ex.Message));
        var replies = new List<string>();
        bool Post(string json) { replies.Add(json); return true; }
        var first = bridge.HandleAsync(Source, Origin, Request, Post);
        bridge.OnDocumentChanged();
        selection.SetResult(_root);
        await first;
        Assert.Single(replies);
        selection = new TaskCompletionSource<string?>();
        selection.SetResult(null);
        await bridge.HandleAsync(Source, Origin, Request, Post);
        Assert.Equal(ShellFolderPickerProtocol.BuildCancelled("r1"), replies.Last());
    }

    [Fact]
    public async Task Bridge_ErrorsNeverExposeExceptionDetails_AndReleaseBusyFlag()
    {
        var failed = true;
        var errors = new List<Exception>();
        var replies = new List<string>();
        var bridge = new ShellFolderPickerBridge(() => failed
            ? throw new IOException("private-path")
            : Task.FromResult<string?>(Path.Combine(_root, "missing")), errors.Add);
        bool Post(string json) { replies.Add(json); return true; }
        await bridge.HandleAsync(Source, Origin, Request, Post);
        failed = false;
        await bridge.HandleAsync(Source, Origin, Request, Post);
        Assert.Single(errors);
        Assert.Equal(4, replies.Count);
        foreach (var response in new[] { replies[1], replies[3] })
        {
            using var result = JsonDocument.Parse(response);
            Assert.Equal("error", result.RootElement.GetProperty("status").GetString());
            Assert.False(result.RootElement.TryGetProperty("path", out _));
            Assert.DoesNotContain("private-path", response);
        }
        Assert.NotEqual(replies[1], replies[3]);
    }

    // ── 回给网页的消息（与前端 shellBridge.ts 契约逐字一致）────────

    [Fact]
    public void BuildAck_HasTypeAndRequestIdOnly()
    {
        using var doc = JsonDocument.Parse(ShellFolderPickerProtocol.BuildAck("r1"));
        var root = doc.RootElement;

        Assert.Equal("pudding.folderPicker.ack", root.GetProperty("type").GetString());
        Assert.Equal("r1", root.GetProperty("requestId").GetString());
        Assert.Equal(2, root.EnumerateObject().Count());
    }

    [Fact]
    public void BuildPicked_CarriesPath_AndEscapesBackslashesAndQuotes()
    {
        var path = @"D:\Projects\my ""app""";
        using var doc = JsonDocument.Parse(ShellFolderPickerProtocol.BuildPicked("r2", path));
        var root = doc.RootElement;

        Assert.Equal("pudding.folderPicker.result", root.GetProperty("type").GetString());
        Assert.Equal("r2", root.GetProperty("requestId").GetString());
        Assert.Equal("picked", root.GetProperty("status").GetString());
        Assert.Equal(path, root.GetProperty("path").GetString());
        Assert.False(root.TryGetProperty("message", out _));
    }

    [Fact]
    public void BuildCancelled_HasNoPath()
    {
        using var doc = JsonDocument.Parse(ShellFolderPickerProtocol.BuildCancelled("r3"));
        var root = doc.RootElement;

        Assert.Equal("cancelled", root.GetProperty("status").GetString());
        Assert.False(root.TryGetProperty("path", out _));
    }

    [Fact]
    public void BuildError_CarriesMessageButNoPath()
    {
        using var doc = JsonDocument.Parse(ShellFolderPickerProtocol.BuildError("r4", "目录不存在"));
        var root = doc.RootElement;

        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal("目录不存在", root.GetProperty("message").GetString());
        Assert.False(root.TryGetProperty("path", out _));
    }
}
