using Pudding.Contracts;
using Pudding.Contracts.Desktop;
using Pudding.DesktopSurface.Browser;
using PuddingBrowser.Abstractions;
using PuddingBrowser.Automation;

namespace DesktopSurfaceBrowserTests;

/// <summary>
/// interact 映射：动作走运行时显式 API（不拼脚本）；**交互后回带新版本**；
/// 版本不符/元素不存在都拒绝且不执行；运行时没有的 `focus` 明确 unsupported。
/// </summary>
[Trait("Component", "Pudding.DesktopSurface.Browser")]
public sealed class InteractMappingTests
{
    [Fact]
    public async Task AmbiguousLocatorReturnsActionableFailureWithoutLeakingPageText()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];
        page.ClickError = new BrowserOperationException("browser_locator_ambiguous", "sensitive page content");
        var result = await Surface(runtime).InteractAsync(Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Click, DesktopPageVersion.Require(7), locator: Button),
            CancellationToken.None);
        Assert.True(result.IsFailure);
        Assert.Equal(DesktopCapabilityErrorCode.InvalidRequest, result.Error.Code);
        Assert.Contains("browser_locator_ambiguous", result.Error.Message);
        Assert.Contains("locator.nth", result.Error.Message);
        Assert.DoesNotContain("sensitive", result.Error.Message);
        Assert.Null(page.LastAction);
    }
    private static readonly DesktopCallContext Call = new(
        new DesktopInstanceId("desktop-1"),
        new OperationId("op-1"),
        DateTimeOffset.UtcNow.AddSeconds(30));

    private static readonly DesktopPageTarget Target = new("ctx-1", "p-1");

    private static readonly DesktopLocator Button = new(DesktopLocatorKind.Css, "button");

    [Fact]
    public async Task Interact_ReResolvesTheElementAfterTheAction()
    {
        // 动作会改变元素状态（fill/type 改值）：只有**动作后**解析出的句柄才能用于值断言。
        // 用动作前的观察会让上层拿旧值比较，假失败会诱发重复输入。
        var before = Handle("e1", version: 7);
        var after = Handle("e2", version: 7);
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: before);
        runtime.Pages["ctx-1/p-1"].HandleAfterAction = after;

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Fill, DesktopPageVersion.Require(7), Button, text: "x"),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        Assert.Contains("e2", result.Value.Element!.Reference);          // 动作后的观测
        Assert.False(result.Value.Element.IsPreActionObservation);
        Assert.Equal(2, runtime.Pages["ctx-1/p-1"].QueryCount);        // 动作前 + 动作后各一次
    }

    [Fact]
    public async Task Interact_MarksTheObservationAsPreAction_WhenTheElementDisappearsAfterTheAction()
    {
        // 元素被替换/移除：有值断言却拿不到观测 ⇒ 如实标记，
        // 让判定器判 unverified，而不是用动作前的旧值冒充新观测。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        runtime.Pages["ctx-1/p-1"].DisappearsAfterAction = true;

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Fill, DesktopPageVersion.Require(7), Button, text: "x"),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        Assert.True(result.Value.Element!.IsPreActionObservation);
    }

    [Fact]
    public async Task Interact_SucceedsAndMarksPreAction_WhenReResolveThrows()
    {
        // 点击关闭按钮/菜单项会让目标隐藏，动作后的重新解析因此报
        // browser_locator_matches_filtered。那**不是交互失败**：动作已经派发了。
        // 绝不能因为「事后看不到」就把一次成功的点击报成失败。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        runtime.Pages["ctx-1/p-1"].ThrowsAfterAction =
            new BrowserOperationException("browser_locator_matches_filtered", "all filtered");

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Click, DesktopPageVersion.Require(7), Button),
            CancellationToken.None);

        Assert.False(result.IsFailure);                                  // 交互本身成功
        Assert.Equal("click", runtime.Pages["ctx-1/p-1"].LastAction);   // 动作确实派发了
        Assert.True(result.Value.Element!.IsPreActionObservation);      // 降级为动作前观测
    }

    [Fact]
    public async Task Interact_FallsBackToPreActionObservation_WhenTheAfterHandleCannotBeMapped()
    {
        // 动作后拿到的观察可能无法映射（例如页面刚导航、版本未定）。
        // 那也不得让一次已派发的交互报失败——回退到动作前观测并如实标记。
        var before = Handle("e1", version: 7);
        var unmappable = Handle("e2", version: 0);
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: before);
        runtime.Pages["ctx-1/p-1"].HandleAfterAction = unmappable;

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Fill, DesktopPageVersion.Require(7), Button, text: "x"),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        Assert.True(result.Value.Element!.IsPreActionObservation);
        Assert.Contains("e1", result.Value.Element!.Reference);
    }

    [Fact]
    public async Task ClickAdvancesTheVersionAndReportsTheElementItActedOn()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));

        var result = await Surface(runtime).InteractAsync(
            Call, new BrowserInteractRequest(Target, DesktopInteractionAction.Click, DesktopPageVersion.Require(7), Button),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        Assert.Equal("click", runtime.Pages["ctx-1/p-1"].LastAction);
        // 交互后必须回带**新**版本（旧 Ref 由此作废）。
        Assert.Equal(8, result.Value.Page.Version.Value);
        // 元素引用带的是**元素自身**的版本（交互前那一版），不是新版本。
        Assert.Equal(7, result.Value.Element!.PageVersion.Value);
    }

    [Fact]
    public async Task FillAndScrollCarryTheirParameters()
    {
        var runtime = Runtime(pageVersion: 3, advanceTo: 4, handle: Handle("e2", version: 3));
        await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Fill, DesktopPageVersion.Require(3), Button, text: "hello"),
            CancellationToken.None);
        Assert.Equal("fill:hello", runtime.Pages["ctx-1/p-1"].LastAction);

        // scroll 不需要定位：作用于页面本身，不得去查元素。
        var scrollRuntime = Runtime(pageVersion: 5, advanceTo: 6, handle: null);
        var scroll = await Surface(scrollRuntime).InteractAsync(
            Call,
            new BrowserInteractRequest(Target, DesktopInteractionAction.Scroll, DesktopPageVersion.Require(5), deltaY: -240),
            CancellationToken.None);

        Assert.False(scroll.IsFailure);
        Assert.Equal("scroll:-240", scrollRuntime.Pages["ctx-1/p-1"].LastAction);
        Assert.False(scrollRuntime.Pages["ctx-1/p-1"].Queried);
        Assert.Null(scroll.Value.Element);
    }

    [Fact]
    public async Task NativeInputMode_ReachesTheDriver_AndUnsupportedActionsAreRefused()
    {
        // §7：input_mode 必须原样下传到驱动（不静默改语义）；不支持的动作**明确拒绝**。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var surface = Surface(runtime);

        var native = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Click,
                DesktopPageVersion.Require(7),
                locator: Button,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Native),
            CancellationToken.None);

        Assert.False(native.IsFailure);
        Assert.Equal("click:native", runtime.Pages["ctx-1/p-1"].LastAction);

        // select 不在原生输入覆盖范围内 ⇒ 明确 unsupported（不回落成 DOM）。
        var refused = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Select,
                DesktopPageVersion.Require(8),   // native 点击已把页面推进到 v8
                locator: Button,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Native,
                values: ["CN"]),
            CancellationToken.None);

        Assert.True(refused.IsFailure);
        Assert.Contains("native input is not implemented", refused.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("click:native", runtime.Pages["ctx-1/p-1"].LastAction);   // 拒绝发生在触达驱动之前
    }

    [Fact]
    public async Task NativeScroll_CarriesTheMode_ForEveryTargetModel()
    {
        // §7：原生滚动是"发真实滚轮事件"，因此只覆盖**按位移滚动**；
        // 到达类目标（to_top/to_bottom/to_ref）在原生路径下明确拒绝，不悄悄退回 DOM。
        var runtime = Runtime(pageVersion: 5, advanceTo: 6, handle: null);
        var surface = Surface(runtime);

        var native = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Scroll,
                DesktopPageVersion.Require(5),
                locator: null,
                deltaX: null,
                deltaY: 240,
                inputMode: DesktopInputMode.Native),
            CancellationToken.None);

        Assert.False(native.IsFailure);
        Assert.Equal(InputMode.Native, runtime.Pages["ctx-1/p-1"].LastScroll!.InputMode);

        // 到达类目标：to_bottom 现在**走原生**（驱动按步送轮 + 收敛策略决定何时停）；
        // to_ref 仍需先解析参考点位置 ⇒ 仍明确拒绝（fail closed，不悄悄退回 DOM）。
        var arrival = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Scroll,
                DesktopPageVersion.Require(6),
                locator: null,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Native,
                scrollTarget: DesktopScrollTarget.ToBottom),
            CancellationToken.None);

        Assert.False(arrival.IsFailure);
        Assert.Equal(ScrollTarget.ToBottom, runtime.Pages["ctx-1/p-1"].LastScroll!.Target);
        Assert.Equal(InputMode.Native, runtime.Pages["ctx-1/p-1"].LastScroll!.InputMode);

        // 到达滚动"为什么停"必须回给调用方：驱动报了就如实带上（否则"停在边界"与"滚不动"没法区分）。
        Assert.Equal("already at the bottom", arrival.Value.Scroll!.StopReason);

        // to_ref（把参考元素滚进视口）现在也走原生：目标模型（设计 §7）在原生路径上已完整。
        var toRef = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Scroll,
                DesktopPageVersion.Require(6),
                locator: Button,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Native,
                scrollTarget: DesktopScrollTarget.ToRef),
            CancellationToken.None);

        Assert.False(toRef.IsFailure);
        Assert.Equal(ScrollTarget.ToRef, runtime.Pages["ctx-1/p-1"].LastScroll!.Target);
        Assert.Equal(InputMode.Native, runtime.Pages["ctx-1/p-1"].LastScroll!.InputMode);
    }

    [Fact]
    public async Task NativeDrag_CarriesBothEndpointsAndTheMode()
    {
        // 拖拽（§7）：两端 locator 都必须下传；DOM 模式在驱动侧明确 unsupported（此处只验证映射）。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Drag,
                DesktopPageVersion.Require(7),
                locator: Button,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Native,
                scrollTarget: null,
                toLocator: new DesktopLocator(DesktopLocatorKind.Css, "#drop")),
            CancellationToken.None);

        // 映射层把两个端点都送进驱动（驱动的原生实现会真的执行；这里断言调用确实发生）。
        Assert.False(result.IsFailure);
        Assert.Equal("drag:native", runtime.Pages["ctx-1/p-1"].LastAction);
    }
    [Fact]
    public async Task ScrollCarriesTheTargetModelAndReportsTheOutcome()
    {
        // 设计 §7：滚动目标（page/element/to_ref/to_top/to_bottom）必须显式下传，
        // 结果事实（容器/前后位置/消耗位移/边界/内容变化）必须如实带回——而不是只回一个"成功"。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: null);
        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target,
                DesktopInteractionAction.Scroll,
                DesktopPageVersion.Require(7),
                locator: null,
                deltaX: null,
                deltaY: null,
                inputMode: DesktopInputMode.Dom,
                scrollTarget: DesktopScrollTarget.ToBottom),
            CancellationToken.None);

        Assert.False(result.IsFailure);

        // 目标模型到达驱动（to_bottom 覆盖"无位移"的推导）。
        Assert.Equal(ScrollTarget.ToBottom, runtime.Pages["ctx-1/p-1"].LastScroll!.Target);

        // 结果事实原样带回。
        var report = result.Value.Scroll;
        Assert.NotNull(report);
        Assert.Equal("document", report!.Container);
        Assert.Equal(0, report.ConsumedDeltaY);
        Assert.True(report.AtBoundary);
        Assert.False(report.ContentChanged);
    }

    [Fact]
    public async Task FocusIsUnsupportedInsteadOfBeingFakedWithScripts()
    {
        var runtime = Runtime(pageVersion: 4, advanceTo: 5, handle: Handle("e3", version: 4));

        var result = await Surface(runtime).InteractAsync(
            Call, new BrowserInteractRequest(Target, DesktopInteractionAction.Focus, DesktopPageVersion.Require(4), Button),
            CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal(DesktopCapabilityErrorCode.UnsupportedCapability, result.Error!.Code);
        Assert.Null(runtime.Pages["ctx-1/p-1"].LastAction);
    }

    [Fact]
    public async Task MissingElementAndVersionMismatchAreRejectedWithoutActing()
    {
        var missing = Runtime(pageVersion: 4, advanceTo: 5, handle: null);
        var notFound = await Surface(missing).InteractAsync(
            Call, new BrowserInteractRequest(Target, DesktopInteractionAction.Click, DesktopPageVersion.Require(4), Button),
            CancellationToken.None);
        Assert.Equal(DesktopCapabilityErrorCode.InvalidTarget, notFound.Error!.Code);
        Assert.Null(missing.Pages["ctx-1/p-1"].LastAction);

        var stale = Runtime(pageVersion: 4, advanceTo: 5, handle: Handle("e4", version: 4));
        var mismatch = await Surface(stale).InteractAsync(
            Call, new BrowserInteractRequest(Target, DesktopInteractionAction.Click, DesktopPageVersion.Require(2), Button),
            CancellationToken.None);
        Assert.Equal(DesktopCapabilityErrorCode.PageVersionMismatch, mismatch.Error!.Code);
        Assert.False(stale.Pages["ctx-1/p-1"].Queried);
    }

    private static BrowserRuntimeDesktopSurface Surface(InteractFakeRuntime runtime) =>
        new(runtime, new InteractFakeTargets());

    private static InteractFakeHandle Handle(string reference, long version) => new(reference, version);

    private static InteractFakeRuntime Runtime(long pageVersion, long advanceTo, InteractFakeHandle? handle)
    {
        var runtime = new InteractFakeRuntime();
        runtime.Contexts.Add(new InteractFakeContext("ctx-1", "p-1", pageVersion, advanceTo, handle, runtime));
        return runtime;
    }

    private sealed class InteractFakeTargets : IDesktopBrowserTargetRegistry
    {
        public DesktopContextTrust TrustFor(string contextId) => DesktopContextTrust.AgentAuthorized;

        public bool IsAgentTarget(string contextId, string pageId) => true;

        public (string ContextId, string PageId)? ActivePage => null;
    }

    private sealed class InteractFakeHandle(string reference, long version) : IElementHandle
    {
        public ElementHandleId Id { get; } = new(reference);

        public PageId PageId { get; } = new("p-1");

        public long PageVersion { get; } = version;

        public int? BackendNodeId => 1;

        public string LocatorFingerprint => reference;

        public BrowserElementInfo Info { get; } = new() { Ref = reference, Tag = "button", Visible = true, Enabled = true };

        public Task<BoundingBox?> GetBoundingBoxAsync(CancellationToken ct) => Task.FromResult<BoundingBox?>(null);

        public Task<BrowserScriptValue> EvaluateAsync(BrowserScript script, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InteractFakeRuntime : IBrowserRuntime
    {
        public BrowserRuntimeState State { get; set; } = BrowserRuntimeState.Ready;

        public List<InteractFakeContext> Contexts { get; } = [];

        public Dictionary<string, InteractFakePage> Pages { get; } = [];

        public Task<IReadOnlyList<BrowserContextInfo>> ListContextsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BrowserContextInfo>>(Contexts.Select(c => c.Info).ToArray());

        public Task<IBrowserContext?> GetContextAsync(BrowserContextId id, CancellationToken ct) =>
            Task.FromResult<IBrowserContext?>(Contexts.FirstOrDefault(c => c.Id.Value == id.Value));

        public Task<IBrowserContext> CreateContextAsync(BrowserContextOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task CloseContextAsync(BrowserContextId id, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<BrowserEvent> WatchEventsAsync(BrowserEventFilter filter, CancellationToken ct) =>
            AsyncEnumerable.Empty<BrowserEvent>();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InteractFakeContext : IBrowserContext
    {
        private readonly InteractFakePage _page;

        public InteractFakeContext(
            string id, string pageId, long pageVersion, long advanceTo, InteractFakeHandle? handle, InteractFakeRuntime owner)
        {
            Id = new BrowserContextId(id);
            Info = new BrowserContextInfo { Id = Id, UserDataDirectory = "C:\\profile\\a", PageCount = 1 };
            _page = new InteractFakePage(pageId, id, pageVersion, advanceTo, handle);
            owner.Pages[$"{id}/{pageId}"] = _page;
        }

        public BrowserContextId Id { get; }

        public BrowserContextInfo Info { get; }

        public Task<IReadOnlyList<PageInfo>> ListPagesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PageInfo>>([_page.Info]);

        public Task<IBrowserPage?> GetPageAsync(PageId id, CancellationToken ct) =>
            Task.FromResult<IBrowserPage?>(_page.Id.Value == id.Value ? _page : null);

        public Task<IBrowserPage> NewPageAsync(PageCreateOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task ClosePageAsync(PageId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<BrowserCookie>> GetCookiesAsync(IReadOnlyList<Uri>? urls, CancellationToken ct) => throw new NotSupportedException();

        public Task SetCookiesAsync(IReadOnlyList<BrowserCookie> cookies, CancellationToken ct) => throw new NotSupportedException();

        public Task ClearCookiesAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task GrantPermissionsAsync(Uri origin, IReadOnlyList<BrowserPermission> permissions, CancellationToken ct) => throw new NotSupportedException();

        public Task ResetPermissionsAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InteractFakePage : IBrowserPage, IPointerInputPage
    {
        private readonly InteractFakeHandle? _handle;

        /// <summary>动作后重新解析应返回的句柄；null 表示与动作前相同（保持既有用例语义）。</summary>
        public InteractFakeHandle? HandleAfterAction { get; set; }

        /// <summary>动作后重新解析返回 null，用于验证「元素被替换/移除」的路径。</summary>
        public bool DisappearsAfterAction { get; set; }

        /// <summary>动作后重新解析抛异常（如 browser_locator_matches_filtered），
        /// 用于验证「点击会让目标隐藏/消失」时交互不得变成失败。</summary>
        public BrowserOperationException? ThrowsAfterAction { get; set; }

        /// <summary>QueryAsync 调用次数（动作前一次 + 动作后一次）。</summary>
        public int QueryCount { get; private set; }

        public InteractFakePage(string id, string contextId, long pageVersion, long advanceTo, InteractFakeHandle? handle)
        {
            Id = new PageId(id);
            ContextId = new BrowserContextId(contextId);
            PageVersion = pageVersion;
            AdvanceTo = advanceTo;
            _handle = handle;
            Info = new PageInfo { Id = Id, ContextId = ContextId, Title = id, Url = "https://example.test/x", PageVersion = pageVersion };
        }

        public long AdvanceTo { get; }

        public bool Queried { get; private set; }

        public string? LastAction { get; private set; }
        public BrowserOperationException? ClickError { get; set; }

        /// <summary>最近一次坐标输入（§8.2）：kind/x/y/toX/toY 如实记录。</summary>
        public PointerInput? LastPointer { get; private set; }

        /// <summary>可编程 CDP 应答（用于观察解析路径的用例）；未设置时保持"抛 NotSupported"的旧语义。</summary>
        public Func<string, System.Text.Json.JsonDocument>? OnCdp { get; set; }
        public Action<string, System.Text.Json.JsonElement?>? InspectCdp { get; set; }

        public Task PointerAsync(PointerInput input, CancellationToken ct)
        {
            LastPointer = input;
            return Task.CompletedTask;
        }


        public PageId Id { get; }

        public BrowserContextId ContextId { get; }

        public long PageVersion { get; private set; }

        public PageInfo Info { get; private set; }

        public bool CanGoBack => false;

        public bool CanGoForward => false;

        public bool IsLoading => false;

        public Task<IElementHandle?> QueryAsync(Locator locator, CancellationToken ct)
        {
            Queried = true;
            QueryCount++;
            if (QueryCount == 1)
            {
                return Task.FromResult<IElementHandle?>(_handle);
            }

            if (DisappearsAfterAction)
            {
                return Task.FromResult<IElementHandle?>(null);
            }

            if (ThrowsAfterAction is not null)
            {
                throw ThrowsAfterAction;
            }

            return Task.FromResult<IElementHandle?>(HandleAfterAction ?? _handle);
        }

        private void Advance(string action)
        {
            LastAction = action;
            PageVersion = AdvanceTo;
            Info = Info with { PageVersion = AdvanceTo };
        }

        public Task ClickAsync(Locator locator, ClickOptions options, CancellationToken ct) { if (ClickError is { } error) throw error; Advance(options.InputMode == InputMode.Native ? "click:native" : "click"); return Task.CompletedTask; }

        public Task FillAsync(Locator locator, string value, FillOptions options, CancellationToken ct) { Advance($"fill:{value}"); return Task.CompletedTask; }

        public Task PressAsync(Locator locator, string key, KeyOptions options, CancellationToken ct) { Advance($"press:{key}"); return Task.CompletedTask; }

        public Task CheckAsync(Locator locator, bool isChecked, CancellationToken ct) { Advance($"check:{isChecked}"); return Task.CompletedTask; }

        public Task SelectAsync(Locator locator, IReadOnlyList<string> values, CancellationToken ct) { Advance($"select:{string.Join(",", values)}"); return Task.CompletedTask; }

        public Task HoverAsync(Locator locator, PointerOptions options, CancellationToken ct) { Advance("hover"); return Task.CompletedTask; }

        public Task<ScrollOutcome> ScrollAsync(ScrollOptions options, CancellationToken ct)
        {
            Advance($"scroll:{options.DeltaY}");
            LastScroll = options;

            // 与真实驱动同形：报告**实际**容器与消耗位移（这里是记录用的替身）。
            // to_bottom 场景刻意模拟"到底了、也没加载出新内容"——它不是失败。
            if (options.Target == ScrollTarget.ToBottom)
            {
                return Task.FromResult(new ScrollOutcome
                {
                    Container = "document",
                    BeforeY = 4000,
                    AfterY = 4000,
                    AtBoundary = true,
                    ContentChanged = false,
                    StopReason = "already at the bottom",
                });
            }

            return Task.FromResult(new ScrollOutcome
            {
                Container = options.Target == ScrollTarget.Page ? "document" : "element",
                ConsumedDeltaX = options.DeltaX ?? 0,
                ConsumedDeltaY = options.DeltaY ?? 0,
                AfterY = options.DeltaY ?? 0,
            });
        }

        /// <summary>最近一次滚动选项（断言目标模型确实到达驱动）。</summary>
        public ScrollOptions? LastScroll { get; private set; }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<NavigationResult> GotoAsync(Uri url, NavigationOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task GoBackAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task GoForwardAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task ReloadAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task StopAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task BringToFrontAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<PageSnapshot> SnapshotAsync(SnapshotOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<IElementHandle>> QueryAllAsync(Locator locator, CancellationToken ct) => throw new NotSupportedException();

        public Task<BrowserScriptValue> EvaluateAsync(BrowserScript script, CancellationToken ct) => throw new NotSupportedException();

        public Task<IJsHandle> EvaluateHandleAsync(BrowserScript script, CancellationToken ct) => throw new NotSupportedException();

        public Task<System.Text.Json.JsonDocument> SendCdpAsync(string method, System.Text.Json.JsonElement? parameters, CancellationToken ct)
        {
            InspectCdp?.Invoke(method, parameters);
            if (method == "Runtime.evaluate" && parameters?.GetProperty("expression").GetString() == "window.devicePixelRatio")
                return Task.FromResult(System.Text.Json.JsonDocument.Parse("""{"result":{"type":"number","value":1}}"""));
            return OnCdp is { } factory ? Task.FromResult(factory(method)) : throw new NotSupportedException();
        }

        public Task<BrowserSubscriptionId> SubscribeCdpAsync(string eventName, CancellationToken ct) => throw new NotSupportedException();

        public Task UnsubscribeAsync(BrowserSubscriptionId subscriptionId, CancellationToken ct) => throw new NotSupportedException();

        public Task TypeAsync(Locator locator, string text, TypeOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task DragAsync(Locator source, Locator target, DragOptions options, CancellationToken ct) { Advance(options.InputMode == InputMode.Native ? "drag:native" : "drag"); return Task.CompletedTask; }

        public Task SetInputFilesAsync(Locator locator, IReadOnlyList<string> paths, CancellationToken ct) => throw new NotSupportedException();

        public Task<WaitResult> WaitForAsync(WaitCondition condition, CancellationToken ct) => throw new NotSupportedException();

        public Task<ScreenshotResult> ScreenshotAsync(ScreenshotOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task<PdfResult> PrintToPdfAsync(PdfOptions options, CancellationToken ct) => throw new NotSupportedException();

        public Task OpenDevToolsAsync(CancellationToken ct) => throw new NotSupportedException();
    }
    [Fact]
    public async Task PointerClickReachesThePageWithItsCoordinates()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7), x: 12.5, y: 44.25),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        var pointer = runtime.Pages["ctx-1/p-1"].LastPointer;
        Assert.NotNull(pointer);
        Assert.Equal(PointerInputKind.Click, pointer!.Value.Kind);
        Assert.Equal(12.5, pointer.Value.X);
        Assert.Equal(44.25, pointer.Value.Y);
        // 坐标动作**不**走 locator 路径。
        Assert.Null(runtime.Pages["ctx-1/p-1"].LastAction);
    }

    [Fact]
    public async Task PointerMoveReachesThePageWithoutPressing()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerMove, DesktopPageVersion.Require(7), x: 3, y: 4),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        Assert.Equal(PointerInputKind.Move, runtime.Pages["ctx-1/p-1"].LastPointer!.Value.Kind);
    }

    [Fact]
    public async Task PointerDragReachesThePageWithAllFourCoordinates()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerDrag, DesktopPageVersion.Require(7),
                x: 1, y: 2, toX: 30, toY: 40),
            CancellationToken.None);

        Assert.False(result.IsFailure);
        var pointer = runtime.Pages["ctx-1/p-1"].LastPointer;
        Assert.NotNull(pointer);
        Assert.Equal(PointerInputKind.Drag, pointer!.Value.Kind);
        Assert.Equal(1, pointer.Value.X);
        Assert.Equal(2, pointer.Value.Y);
        Assert.Equal(30, pointer.Value.ToX);
        Assert.Equal(40, pointer.Value.ToY);
    }
    private static BrowserRuntimeDesktopSurface Surface(
        InteractFakeRuntime runtime, IScreenshotObservationRegistry observations) =>
        new(runtime, new InteractFakeTargets(), readings: null, screenshotObservations: observations);

    private const string LayoutMetricsJson = """
        {
          "cssVisualViewport": { "clientWidth": 1280, "clientHeight": 720, "scale": 1, "pageX": 0, "pageY": 0 },
          "cssContentSize": { "x": 0, "y": 0, "width": 1280, "height": 720 }
        }
        """;

    private static string Describe<T>(CapabilityResult<T> result) =>
        result.IsFailure ? $"{result.Error!.Code}: {result.Error.Message}" : "success";

    [Fact]
    public async Task ScreenshotCoordinatesResolveThroughTheObservationRegistryIntoThePage()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];

        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson,
            "Runtime.evaluate" => "{\"result\":{\"type\":\"number\",\"value\":3}}",
            _ => throw new NotSupportedException(method),
        });

        Assert.True(ScreenshotLayoutFactsReader.TryRead(
            System.Text.Json.JsonDocument.Parse(LayoutMetricsJson).RootElement, 1, out var facts, out var factsReason), factsReason);

        var registry = new InMemoryScreenshotObservationRegistry();
        registry.Register(new BrowserScreenshotMetadata(
            "obs-1", "image/png", 1024, 1280, 720, 512, 288,
            DeviceScaleFactor: 1, ViewportWidth: 1280, ViewportHeight: 720,
            ScrollX: 0, ScrollY: 0, CropX: 0, CropY: 0, CropWidth: 1280, CropHeight: 720,
            PageVersion: 7, DomRevision: 3, ViewportRevision: facts!.ViewportRevision,
            BrowserScreenshotDetail.Low));

        var result = await Surface(runtime, registry).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7),
                observationId: "obs-1", x: 300, y: 200),
            CancellationToken.None);

        Assert.False(result.IsFailure, Describe(result));
    }
    [Fact]
    public async Task AnExpiredObservationIsRefusedWithoutTouchingTheDriver()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];

        // 页面**已经变化**：页内计数是 4，而登记的是 3 ⇒ 观察过期。
        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson,
            "Runtime.evaluate" => "{\"result\":{\"type\":\"number\",\"value\":4}}",
            _ => throw new NotSupportedException(method),
        });

        Assert.True(ScreenshotLayoutFactsReader.TryRead(
            System.Text.Json.JsonDocument.Parse(LayoutMetricsJson).RootElement, 1, out var facts, out var factsReason), factsReason);

        var registry = new InMemoryScreenshotObservationRegistry();
        registry.Register(new BrowserScreenshotMetadata(
            "obs-1", "image/png", 1024, 1280, 720, 512, 288,
            DeviceScaleFactor: 1, ViewportWidth: 1280, ViewportHeight: 720,
            ScrollX: 0, ScrollY: 0, CropX: 0, CropY: 0, CropWidth: 1280, CropHeight: 720,
            PageVersion: 7, DomRevision: 3, ViewportRevision: facts!.ViewportRevision,
            BrowserScreenshotDetail.Low));

        var result = await Surface(runtime, registry).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7),
                observationId: "obs-1", x: 300, y: 200),
            CancellationToken.None);

        Assert.True(result.IsFailure, Describe(result));
        // **绝不触达驱动**：过期坐标不得被点下去。
        Assert.Null(page.LastPointer);
    }

    [Fact]
    public async Task BareCoordinatesDoNotConsultTheObservationRegistry()
    {
        // 不设 OnCdp ⇒ 假页的 SendCdpAsync 保持"抛 NotSupported"：裸坐标路径**不应调用 CDP**。
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];

        var result = await Surface(runtime).InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7), x: 10, y: 20),
            CancellationToken.None);

        Assert.False(result.IsFailure, Describe(result));
        var pointer = page.LastPointer;
        Assert.NotNull(pointer);
        Assert.Equal(10, pointer!.Value.X);
        Assert.Equal(20, pointer.Value.Y);
    }
    // Real 512x288 PNG: observation metadata must describe the encoded image.
    private const string CaptureScreenshotJson = """{"data":"iVBORw0KGgoAAAANSUhEUgAAAgAAAAEgAQAAAADqR/b8AAAAoUlEQVR4nO3QoQEDQBDDMDf779yCH+EKZZ4Afb7d2nGfgxjEgMFrHZuDGMQgBgxe69gcxCAGMWDwWsfmIAYxiAGD1zo2BzGIQQwYvNaxOYhBDGLA4LWOzUEMYhADBq91bA5iEIMYMHitY3MQgxjEgMFrHZuDGMQgBgxe69gcxCAGMWDwWsfmIAYxiAGD1zo2BzGIQQwYvNaxOYhBDGLwF4MfbBYDP4P3UdIAAAAASUVORK5CYII="}""";

    [Theory]
    [InlineData(DesktopInteractionAction.PointerClick)]
    [InlineData(DesktopInteractionAction.PointerMove)]
    [InlineData(DesktopInteractionAction.PointerDrag)]
    public async Task ScrolledScreenshotUsesRealCaptureScaleAndResolvesImageCoordinates(DesktopInteractionAction action)
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];
        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson.Replace("\"pageY\": 0", "\"pageY\": 2000"),
            "Runtime.evaluate" => """{"result":{"type":"number","value":1}}""",
            "Page.captureScreenshot" => CaptureScreenshotJson,
            _ => throw new NotSupportedException(method),
        });
        var captured = false;
        page.InspectCdp = (method, parameters) =>
        {
            if (method != "Page.captureScreenshot") return;
            captured = true;
            var capture = parameters!.Value;
            Assert.Equal("png", capture.GetProperty("format").GetString());
            Assert.False(capture.TryGetProperty("quality", out _));
            Assert.Equal(2000, capture.GetProperty("clip").GetProperty("y").GetDouble());
            Assert.Equal(0.4, capture.GetProperty("clip").GetProperty("scale").GetDouble());
        };
        var surface = Surface(runtime, new InMemoryScreenshotObservationRegistry());
        var screenshot = await surface.ScreenshotAsync(Call,
            new BrowserScreenshotRequest(Target, DesktopPageVersion.Require(7)), CancellationToken.None);
        Assert.False(screenshot.IsFailure, Describe(screenshot));
        Assert.True(captured);
        Assert.Equal(512, screenshot.Value.Metadata.OutputWidth);
        Assert.Equal(288, screenshot.Value.Metadata.OutputHeight);
        Assert.Equal(2000, screenshot.Value.Metadata.CropY);
        var interaction = await surface.InteractAsync(Call,
            new BrowserInteractRequest(Target, action, DesktopPageVersion.Require(7),
                observationId: screenshot.Value.Metadata.ObservationId, x: 10, y: 10,
                toX: action == DesktopInteractionAction.PointerDrag ? 20 : null,
                toY: action == DesktopInteractionAction.PointerDrag ? 40 : null), CancellationToken.None);
        Assert.False(interaction.IsFailure, Describe(interaction));
        Assert.Equal(25, page.LastPointer!.Value.X);
        Assert.Equal(25, page.LastPointer.Value.Y);
        if (action == DesktopInteractionAction.PointerDrag)
        {
            Assert.Equal(50, page.LastPointer.Value.ToX);
            Assert.Equal(100, page.LastPointer.Value.ToY);
        }
    }

    [Fact]
    public async Task HiddenScreenshotPreservesTheActionableDriverError()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        runtime.Pages["ctx-1/p-1"].OnCdp = method => method switch
        {
            "Page.getLayoutMetrics" => System.Text.Json.JsonDocument.Parse(LayoutMetricsJson),
            "Runtime.evaluate" => System.Text.Json.JsonDocument.Parse("""{"result":{"type":"number","value":1}}"""),
            _ => throw new BrowserOperationException("browser_not_available", "Open the tool panel and select this browser tab."),
        };
        var result = await Surface(runtime).ScreenshotAsync(Call,
            new BrowserScreenshotRequest(Target, DesktopPageVersion.Require(7)), CancellationToken.None);
        Assert.True(result.IsFailure);
        Assert.Equal(DesktopCapabilityErrorCode.UiUnavailable, result.Error!.Code);
        Assert.Contains("Open the tool panel", result.Error.Message);
    }

    [Theory]
    [InlineData("jpeg", false, false)] // A PNG cannot be labelled JPEG.
    [InlineData("png", true, false)] // Four bytes are not a valid image header.
    [InlineData("png", false, true)] // Navigation during capture invalidates the result.
    public async Task ScreenshotRejectsMismatchedImagesAndChangedPages(string format, bool malformed, bool navigation)
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];
        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson,
            "Runtime.evaluate" => """{"result":{"type":"number","value":1}}""",
            "Page.captureScreenshot" => malformed ? """{"data":"AQIDBA=="}""" : CaptureScreenshotJson,
            _ => throw new NotSupportedException(method),
        });
        page.InspectCdp = (method, parameters) =>
        {
            if (method != "Page.captureScreenshot") return;
            Assert.Equal(format, parameters!.Value.GetProperty("format").GetString());
            if (format == "jpeg") Assert.Equal(80, parameters.Value.GetProperty("quality").GetInt32());
            if (navigation) page.ClickAsync(null!, new ClickOptions(), CancellationToken.None).GetAwaiter().GetResult();
        };
        var screenshot = await Surface(runtime, new InMemoryScreenshotObservationRegistry()).ScreenshotAsync(Call,
            new BrowserScreenshotRequest(Target, DesktopPageVersion.Require(7), format: format), CancellationToken.None);
        Assert.True(screenshot.IsFailure);
        Assert.Equal(navigation ? DesktopCapabilityErrorCode.PageVersionMismatch : DesktopCapabilityErrorCode.InvalidRequest,
            screenshot.Error!.Code);
    }

    [Fact]
    public async Task AScreenshotRegistersAnObservationThatCoordinatesCanThenUse()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];
        var domRevision = 1L;
        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson,
            "Runtime.evaluate" => $"{{\"result\":{{\"type\":\"number\",\"value\":{domRevision}}}}}",
            "Page.captureScreenshot" => CaptureScreenshotJson,
            _ => throw new NotSupportedException(method),
        });

        var registry = new InMemoryScreenshotObservationRegistry();
        var surface = Surface(runtime, registry);

        var screenshot = await surface.ScreenshotAsync(
            Call,
            new BrowserScreenshotRequest(Target, DesktopPageVersion.Require(7)),
            CancellationToken.None);

        Assert.False(screenshot.IsFailure, Describe(screenshot));
        var observationId = screenshot.Value.Metadata.ObservationId;
        Assert.False(string.IsNullOrWhiteSpace(observationId));
        Assert.NotEmpty(screenshot.Value.Chunks);

        // 用**刚刚签发的** id 发坐标请求 ⇒ 必须成功（这是 B5 闭环的直接证据）。
        var interact = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7),
                observationId: observationId, x: 10, y: 10),
            CancellationToken.None);

        Assert.False(interact.IsFailure, Describe(interact));
        Assert.NotNull(page.LastPointer);
    }

    [Fact]
    public async Task AScreenshotObservationExpiresWhenThePageChanges()
    {
        var runtime = Runtime(pageVersion: 7, advanceTo: 8, handle: Handle("e1", version: 7));
        var page = runtime.Pages["ctx-1/p-1"];
        var domRevision = 1L;
        page.OnCdp = method => System.Text.Json.JsonDocument.Parse(method switch
        {
            "Page.getLayoutMetrics" => LayoutMetricsJson,
            "Runtime.evaluate" => $"{{\"result\":{{\"type\":\"number\",\"value\":{domRevision}}}}}",
            "Page.captureScreenshot" => CaptureScreenshotJson,
            _ => throw new NotSupportedException(method),
        });

        var registry = new InMemoryScreenshotObservationRegistry();
        var surface = Surface(runtime, registry);
        var screenshot = await surface.ScreenshotAsync(
            Call, new BrowserScreenshotRequest(Target, DesktopPageVersion.Require(7)), CancellationToken.None);
        Assert.False(screenshot.IsFailure, Describe(screenshot));

        // 页面变了（页内计数 0 ⇒ 1）⇒ 该观察过期。
        domRevision = 2;

        var interact = await surface.InteractAsync(
            Call,
            new BrowserInteractRequest(
                Target, DesktopInteractionAction.PointerClick, DesktopPageVersion.Require(7),
                observationId: screenshot.Value.Metadata.ObservationId, x: 10, y: 10),
            CancellationToken.None);

        Assert.True(interact.IsFailure, Describe(interact));
        Assert.Null(page.LastPointer);
    }
}
