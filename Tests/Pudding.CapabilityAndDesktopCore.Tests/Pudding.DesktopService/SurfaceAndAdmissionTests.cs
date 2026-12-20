using Pudding.Contracts;
using Pudding.Contracts.Desktop;
using PuddingBrowser.Abstractions;

namespace DesktopServiceTests;

/// <summary>表面返回值的透传与异常折叠，以及只读直连 API 的调度路径。</summary>
[Trait("Component", "Pudding.DesktopService")]
public sealed class SurfaceAndAdmissionTests
{
    [Fact]
    public async Task SurfaceDomainFailure_PassesThroughUnchanged()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);
        var expected = DesktopCapabilityError.Unauthorized("page requires re-authorization");
        harness.Surface.NavigateHandler = (_, _, _) => Task.FromResult(CapabilityResult<NavigateResult>.Failure(expected));

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewNavigate, harness.NavigateRequest(ServiceHarness.AgentPage));

        Assert.Equal(DesktopCapabilityErrorCode.Unauthorized, response.Error!.Code);
        Assert.Equal(expected.Message, response.Error.Message);
    }

    [Fact]
    public async Task SurfaceException_MapsToInternalErrorWithoutLeakingItsMessage()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);
        harness.Surface.NavigateHandler = (_, _, _) =>
            throw new InvalidOperationException("boom: page title was 机密标题");

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewNavigate, harness.NavigateRequest(ServiceHarness.AgentPage));

        Assert.Equal(DesktopCapabilityErrorCode.InternalError, response.Error!.Code);
        Assert.DoesNotContain("boom", response.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("机密", response.Error.Message, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", response.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SurfaceBrowserOperationException_KeepsItsStableCodeAndMessage()
    {
        // 领域异常（BrowserOperationException）自带稳定 code，契约就是「让上层按码处理」。
        // 若被压成 internal，调用方只能看到 "ui surface failed (...)"，"多匹配"这类可自救语义全部丢失。
        var harness = ServiceHarness.Create(hasThreadAccess: true);
        harness.Surface.NavigateHandler = (_, _, _) =>
            throw new BrowserOperationException(
                "browser_locator_ambiguous",
                "the locator matched 5 elements: disambiguate with a more specific locator");

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewNavigate, harness.NavigateRequest(ServiceHarness.AgentPage));

        Assert.Equal(DesktopCapabilityErrorCode.InvalidRequest, response.Error!.Code);
        Assert.Equal("invalid_request", response.Error.WireCode);
        // 原码原文必须可读：工具侧那张按 browser_* 码写的修复提示表靠它命中。
        Assert.Contains("browser_locator_ambiguous", response.Error.Message, StringComparison.Ordinal);
        Assert.Contains("matched 5 elements", response.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SurfaceUnknownBrowserOperationCode_ReportsCodeButNotPageText()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);
        harness.Surface.NavigateHandler = (_, _, _) =>
            throw new BrowserOperationException("browser_weird_code", "boom: page title was 机密标题");

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewNavigate, harness.NavigateRequest(ServiceHarness.AgentPage));

        Assert.Equal(DesktopCapabilityErrorCode.InternalError, response.Error!.Code);
        Assert.Contains("browser_weird_code", response.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("机密", response.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPageState_RoutesThroughTheUiDispatcher()
    {
        var harness = ServiceHarness.Create();

        var pending = harness.Service.GetPageStateAsync(harness.Context(), ServiceHarness.AgentPage);
        Assert.Equal(1, harness.Dispatcher.QueuedCount);

        harness.Dispatcher.Pump();

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsSuccess);
        Assert.Equal(DesktopPageReadiness.Complete, result.Value.Readiness);
        Assert.Equal(1, harness.Surface.PageStateCount);
    }

    [Fact]
    public async Task GetPageState_OnUnknownTarget_IsRejected()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var result = await harness.Service.GetPageStateAsync(
            harness.Context(), new DesktopPageTarget("ctx-agent", "missing-page"));

        Assert.True(result.IsFailure);
        Assert.Equal(DesktopCapabilityErrorCode.InvalidTarget, result.Error.Code);
        Assert.Equal(0, harness.Surface.PageStateCount);
    }

    [Fact]
    public async Task GetPageState_IsAllowedOnUntrustedPages()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var result = await harness.Service.GetPageStateAsync(harness.Context(), ServiceHarness.WebPage);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task GetPageState_RespectsTheOperationDeadline()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var result = await harness.Service.GetPageStateAsync(
            harness.Context(deadline: TimeSpan.FromSeconds(-1)), ServiceHarness.AgentPage);

        Assert.True(result.IsFailure);
        Assert.Equal(DesktopCapabilityErrorCode.DeadlineExceeded, result.Error.Code);
        Assert.Equal(0, harness.Surface.PageStateCount);
    }

    [Fact]
    public async Task Notification_IsAllowedForUntrustedCallerAndKeepsItsResult()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var response = await harness.ExecuteAsync(
            DesktopCapability.ShellNotification, harness.NotificationRequest());

        Assert.True(response.Notification!.Shown);
        Assert.Equal("n-1", response.Notification.NotificationId);
        Assert.Equal(1, harness.Surface.NotificationCount);
    }

    [Fact]
    public async Task PanelRender_ForwardsContentToTheSurfaceAndReturnsPanelIdentity()
    {
        var harness = ServiceHarness.Create(
            allowed: DesktopCapability.ShellPanelRender,
            shellCallerTrust: DesktopContextTrust.Workbench,
            hasThreadAccess: true);

        var request = DesktopCapabilityRequest.ForPanelRender(
            new DesktopPanelRenderRequest("main", "<p>hello</p>", title: "示例"));

        var response = await harness.ExecuteAsync(DesktopCapability.ShellPanelRender, request);

        Assert.Null(response.Error);
        Assert.NotNull(response.PanelRender);
        Assert.Equal("main", response.PanelRender!.PanelId);
        Assert.Equal(DesktopPanelRenderStatus.Rendered, response.PanelRender.Status);
        Assert.Equal(1, harness.Surface.PanelRenderCount);
    }

    [Fact]
    public async Task PanelRender_IsRejectedWhenPresentationTrustIsUntrusted()
    {
        // 面板会把内容直接呈现给用户。信任来源是**展示类**那一份，不是 ShellCallerTrust：
        // 它只可能来自 Agent 工具层（render_panel），不是用户在本机点的按钮。
        // 此处把展示信任收成 Untrusted，验证「收回后仍然 fail closed 且不触及面」。
        var harness = ServiceHarness.Create(
            allowed: DesktopCapability.ShellPanelRender,
            presentationCallerTrust: DesktopContextTrust.Untrusted,
            hasThreadAccess: true);

        var request = DesktopCapabilityRequest.ForPanelRender(
            new DesktopPanelRenderRequest("main", "<p>x</p>"));

        var response = await harness.ExecuteAsync(DesktopCapability.ShellPanelRender, request);

        Assert.Equal(DesktopCapabilityErrorCode.Unauthorized, response.Error!.Code);
        Assert.Equal(0, harness.Surface.PanelRenderCount);
    }

    [Fact]
    public async Task UnregisteredCapability_IsRejectedForInteractiveKinds()
    {
        // 默认 ShellCallerTrust = Untrusted ⇒ 对话框/Picker/剪贴板不可用（切片 E 逐能力开放）。
        var harness = ServiceHarness.Create(
            allowed: ServiceHarness.UnregisteredCapability | DesktopCapability.ShellNotification,
            hasThreadAccess: true);

        var response = await harness.Service.ExecuteAsync(ServiceHarness.UnregisteredCapabilityDescriptor(), harness.NotificationRequest(), harness.Context(), CancellationToken.None);

        Assert.Equal(DesktopCapabilityErrorCode.UnsupportedCapability, response.Error!.Code);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsNullArguments()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);
        var descriptor = ServiceHarness.Descriptor(DesktopCapability.WebViewNavigate);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => harness.Service.ExecuteAsync(null!, harness.NavigateRequest(ServiceHarness.AgentPage), harness.Context()));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => harness.Service.ExecuteAsync(descriptor, null!, harness.Context()));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => harness.Service.ExecuteAsync(descriptor, harness.NavigateRequest(ServiceHarness.AgentPage), null!));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsRequestThatDoesNotCarryItsPayload()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewNavigate, harness.NotificationRequest());

        Assert.Equal(DesktopCapabilityErrorCode.InvalidRequest, response.Error!.Code);
        Assert.Equal(0, harness.Surface.NavigateCount);
    }

    [Fact]
    public async Task DisposeAsync_ClosesTheService()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        await harness.Service.DisposeAsync();

        Assert.True(harness.Service.IsClosed);
    }

    [Fact]
    public async Task PageStateCommand_ReturnsPageStateThroughTheDispatcher()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewPageState,
            DesktopCapabilityRequest.ForPageState(ServiceHarness.AgentPage));

        Assert.NotNull(response.PageState);
        Assert.Equal(DesktopPageReadiness.Complete, response.PageState.Readiness);
        Assert.Equal(1, harness.Surface.PageStateCount);
    }

    [Fact]
    public async Task PageStateCommand_WithoutItsPayload_IsRejectedAsInvalidRequest()
    {
        var harness = ServiceHarness.Create(hasThreadAccess: true);

        var response = await harness.ExecuteAsync(
            DesktopCapability.WebViewPageState, harness.NotificationRequest());

        Assert.Equal(DesktopCapabilityErrorCode.InvalidRequest, response.Error!.Code);
        Assert.Equal(0, harness.Surface.PageStateCount);
    }
}
