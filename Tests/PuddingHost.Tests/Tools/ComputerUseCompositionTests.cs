using System.Reflection;
using System.Text.Json;
using Pudding.Contracts.Computer;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingComputer.Connection;
using PuddingPlatform.Services;
using Microsoft.Extensions.DependencyInjection;
using PuddingAgent.Tools;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingComputer.Windows;
using PuddingHost.Hosting;
using PuddingRuntime.Services.Tools;

namespace PuddingHost.Tests.Tools;

[Collection("Pudding application host composition")]
public sealed class ComputerUseCompositionTests
{
    [Fact]
    public async Task DesktopChild_ObserveAndInputShareSession_AndAreRegisteredExactlyOnce()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "PuddingAgent", "computer-composition-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild([
                "--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot, "--urls", "http://0.0.0.0:18084"]);
            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], options));
            var session = app.Services.GetRequiredService<ComputerDesktopSession>();
            var registry = app.Services.GetRequiredService<IPuddingToolRegistry>();
            var policy = new CapabilityPolicy
            {
                AllowedToolNames = ["computer_input", "computer_observe", "computer_step", "computer_snapshot", "computer_act"]
            };
            var context = new ToolExecutionContext
            {
                WorkspaceId = "test", SessionId = "test", AgentInstanceId = "test", CapabilityPolicy = policy,
            };
            foreach (var (id, type) in new[] { ("computer_input", typeof(ComputerInputTool)), ("computer_observe", typeof(ComputerObserveTool)),
                ("computer_step", typeof(ComputerStepTool)) })
            {
                // registry 的 contextual 路径返回 MountedTool 包装；可见性用它判，实例身份与
                // 共享依赖从 DI 的具体类型登记取（RegisterBinding 会补 type→type 单例）。
                var mounted = registry.GetTool(id, context);
                Assert.NotNull(mounted);
                Assert.Equal(id, mounted!.Descriptor.ToolId);
                var tool = (IPuddingTool)app.Services.GetRequiredService(type);
                Assert.IsType(type, tool);
                Assert.Same(tool, app.Services.GetRequiredService(type));
                object sessionOwner = tool;
                if (id == "computer_input")
                {
                    var port = Assert.Single(type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic), f => f.FieldType == typeof(IComputerInput));
                    sessionOwner = Assert.IsType<WindowsComputerInput>(port.GetValue(tool));
                    Assert.Same(app.Services.GetRequiredService<IComputerInput>(), sessionOwner);
                }
                var field = Assert.Single(sessionOwner.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
                    f => f.FieldType == typeof(ComputerDesktopSession));
                Assert.Same(session, field.GetValue(sessionOwner));
                if (id == "computer_input")
                {
                    var appParameter = Assert.Single(tool.Descriptor.Parameters.Properties, p => p.Name == "app");
                    Assert.Contains("character_map", appParameter.Description);
                    var deniedLaunch = await tool.ExecuteAsync(new ToolExecutionRequest
                    {
                        ToolCallId = "unsupported", ArgumentsJson = """{"action":"launch","app":"calc.exe --unknown"}""",
                        Context = context
                    });
                    Assert.False(deniedLaunch.Success);
                    Assert.Equal("blocked", deniedLaunch.Status);
                    var observationParameter = Assert.Single(tool.Descriptor.Parameters.Properties, p => p.Name == "observation_id");
                    Assert.Contains("Single-use", observationParameter.Description);
                    var pointParameter = Assert.Single(tool.Descriptor.Parameters.Properties, p => p.Name == "image_x");
                    Assert.Contains("mutually exclusive", pointParameter.Description);
                    var hold = Assert.Single(tool.Descriptor.Parameters.Properties, p => p.Name == "hold_ms");
                    Assert.Contains("scan-code", hold.Description);
                    Assert.Contains("Shift", hold.Description);
                    Assert.Contains("SDL_app", hold.Description);
                    var noHandle = await tool.ExecuteAsync(new ToolExecutionRequest {
                        ToolCallId = "held-shift", Context = context,
                        ArgumentsJson = """{"action":"key","keys":"Shift","hold_ms":90}""" });
                    Assert.Equal("blocked", noHandle.Status);
                    Assert.Contains("Specify handle", noHandle.Error);
                    foreach (var invalid in new[]
                    {
                        """{"action":"key","keys":"Ctrl+W","hold_ms":180}""",
                        """{"action":"key","keys":"Win","hold_ms":90}""",
                        """{"action":"key","keys":"W","hold_ms":1001}""",
                        """{"action":"double_click","hold_ms":180}"""
                    })
                    {
                        var denied = await tool.ExecuteAsync(new ToolExecutionRequest {
                            ToolCallId = "invalid-hold", ArgumentsJson = invalid, Context = context });
                        Assert.Equal("blocked", denied.Status);
                        Assert.Contains("hold_ms", denied.Error);
                    }
                }
                // Invalid arguments must fail without native input or capture.
                var result = await tool.ExecuteAsync(new ToolExecutionRequest {
                    ToolCallId = id, ArgumentsJson = id == "computer_input" ? "{\"action\":\"key\",\"keys\":\"A\"}" : "{}",
                    Context = new ToolExecutionContext { WorkspaceId = "test", SessionId = "test", AgentInstanceId = "test" } });
                Assert.False(result.Success);
            }

            var step = Assert.IsAssignableFrom<IPuddingTool>(registry.GetTool("computer_step", context));
            Assert.Equal(ToolPermissionLevel.Medium, step.Descriptor.PermissionLevel);
            Assert.Contains(step.Descriptor.Parameters.Properties, p => p.Name == "wait_ms");
            var duration = Assert.Single(step.Descriptor.Parameters.Properties, p => p.Name == "hold_ms");
            Assert.Contains("Shift", duration.Description);
            Assert.Contains("SDL_app", duration.Description);
            var shift = await step.ExecuteAsync(new ToolExecutionRequest {
                ToolCallId = "held-shift-expired", Context = context,
                ArgumentsJson = """{"action":"key","keys":"Shift","hold_ms":90,"observation_id":"expired"}""" });
            Assert.Equal("blocked", shift.Status);
            Assert.Equal("observation_missing_or_wrong_owner", shift.Error);
            var missingId = await step.ExecuteAsync(new ToolExecutionRequest {
                ToolCallId = "missing", ArgumentsJson = """{"action":"type","text":"x"}""", Context = context });
            Assert.Equal("blocked", missingId.Status);
            var noReplay = await step.ExecuteAsync(new ToolExecutionRequest {
                ToolCallId = "expired", ArgumentsJson = """{"action":"key","keys":"Enter","observation_id":"expired"}""",
                Context = context });
            Assert.False(noReplay.Success);
            Assert.Equal("blocked", noReplay.Status);
            using (var report = JsonDocument.Parse(noReplay.Output))
                Assert.False(report.RootElement.GetProperty("safeToRetry").GetBoolean());
            var windowSession = app.Services.GetRequiredService<ComputerWindowSession>();
            Assert.IsType<ComputerWorkerProcess>(app.Services.GetRequiredService<IComputerWorker>());
            foreach (var (id, type) in new[] { ("computer_snapshot", typeof(ComputerSnapshotTool)), ("computer_act", typeof(ComputerActTool)) })
            {
                var mounted = Assert.IsAssignableFrom<IPuddingTool>(registry.GetTool(id, context));
                Assert.Equal(ToolPermissionLevel.High, mounted.Descriptor.PermissionLevel);
                var tool = (IPuddingTool)app.Services.GetRequiredService(type);
                var field = Assert.Single(type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
                    f => f.FieldType == typeof(ComputerWindowSession));
                Assert.Same(windowSession, field.GetValue(tool));
                var missing = await tool.ExecuteAsync(new ToolExecutionRequest
                {
                    ToolCallId = id, ArgumentsJson = "{}", Context = context
                });
                Assert.False(missing.Success);
                Assert.Contains("live agent run", missing.Error);
            }
            await CheckControlRoundTrip(app.Services.GetRequiredService<VisionArtifactStorageService>(), context);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, recursive: true);
        }
    }

    private static async Task CheckControlRoundTrip(VisionArtifactStorageService artifacts, ToolExecutionContext context)
    {
        var worker = new CompositionWindowWorker();
        var session = new ComputerWindowSession(worker, TimeProvider.System);
        var inspect = new ComputerSnapshotTool(session, artifacts);
        var act = new ComputerActTool(session);
        var run = new RuntimeExecutionIdentity
        {
            Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "chat", RunId = "main", TraceId = null
        };
        var request = new ToolExecutionRequest
        {
            ToolCallId = "observe", ArgumentsJson = """{"handle":55,"control":true,"include_image":true}""",
            Context = context with { ExecutionIdentity = run }
        };
        var view = await inspect.ExecuteAsync(request);
        Assert.True(view.Success, view.Error);
        Assert.DoesNotContain("private-driver-id", view.Output);
        using var json = JsonDocument.Parse(view.Output);
        var root = json.RootElement;
        Assert.Equal("window_capture_denied", root.GetProperty("imageError").GetString());
        var action = request with
        {
            ToolCallId = "act",
            ArgumentsJson = JsonSerializer.Serialize(new
            {
                snapshot_id = root.GetProperty("snapshotId").GetString(),
                element_ref = root.GetProperty("rows")[0].GetProperty("ref").GetString(),
                action = "set_value", text = "测试"
            })
        };
        var child = action with
        {
            Context = context with { ExecutionIdentity = run with { Kind = RuntimeExecutionKind.SubAgent } }
        };
        Assert.False((await act.ExecuteAsync(child)).Success);
        var receipt = await act.ExecuteAsync(action);
        Assert.True(receipt.Success, receipt.Error);
        Assert.Equal("verified", receipt.Status);
        Assert.DoesNotContain("测试", receipt.Output);
        Assert.False((await act.ExecuteAsync(action)).Success);
        Assert.Equal(1, worker.Writes);

        var visual = request with { ArgumentsJson = """{"handle":55,"visual_only":true,"control":true}""" };
        Assert.False((await inspect.ExecuteAsync(visual)).Success);
        visual = visual with { Context = request.Context with
            { CallerLlmSnapshot = new("deepseek", "deepseek-flash", "responses", ["vision"]) } };
        var images = await inspect.ExecuteAsync(visual);
        Assert.True(images.Success, images.Error);
        Assert.Equal(2, images.ToolContentParts!.Count);
        Assert.All(images.ToolContentParts!, p => Assert.IsType<LlmImagePart>(p));
        Assert.DoesNotContain("private-driver-id", images.Output);
        Assert.DoesNotContain("Field", images.Output);
        using var parsed = JsonDocument.Parse(images.Output);
        Assert.True(parsed.RootElement.GetProperty("visual").GetProperty("canPoint").GetBoolean());
        var click = visual with { ArgumentsJson = JsonSerializer.Serialize(new {
            snapshot_id = parsed.RootElement.GetProperty("snapshotId").GetString(),
            action = "image_click", image_x = 0, image_y = 0 }) };
        var sent = await act.ExecuteAsync(click);
        Assert.True(sent.Success, sent.Error);
        Assert.Equal("dispatched", sent.Status);
        Assert.False((await act.ExecuteAsync(click)).Success);
        Assert.Equal(2, worker.Writes);
    }

    private sealed class CompositionWindowWorker : IComputerWorker
    {
        public int Writes;
        public Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
        {
            if (request.Visual && request.Action is null)
            {
                var box = new PhysicalRect(0, 0, 1, 1);
                byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
                return Task.FromResult(new WorkerReply(ComputerCompletion.Verified,
                    Window: new(55, 12, 111, 4, box, 96),
                    Controls: [new(new("a", null, "Edit", "Field", "", null, true, ["set_value"]), "private-driver-id", "hash")],
                    Png: png, Width: 1, Height: 1, Map: new(box, box, new byte[32], []), Marked: png));
            }
            if (request is { Action: "image_click", Point.X: 0, Point.Y: 0 })
            {
                Writes++;
                return Task.FromResult(new WorkerReply(ComputerCompletion.Dispatched));
            }
            if (request.Action is null)
                return Task.FromResult(new WorkerReply(ComputerCompletion.Verified,
                    Window: new WindowStamp(55, 12, 111, 4, new(0, 0, 400, 240), 96),
                    Controls: [new(new("a", null, "Edit", "Field", "", null, true, ["set_value"]), "private-driver-id", "hash")],
                    ImageError: request.Scope.HasFlag(ComputerScope.CaptureWindow) ? "window_capture_denied" : null));
            Writes++;
            return Task.FromResult(request is { Action: "set_value", Text: "测试", Target.RuntimeId: "private-driver-id" }
                ? new WorkerReply(ComputerCompletion.Verified) : WorkerReply.Block("invalid_request"));
        }
    }
}
