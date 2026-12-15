using Pudding.Contracts;
using Pudding.Contracts.Desktop;
using PuddingBrowser.Abstractions;

using PuddingBrowser.Automation;

using PuddingCode.Models;

using PuddingCode.Tools;



namespace PuddingBrowser.AgentTools;



public sealed record BrowserInteractArgs

{

    [ToolParam("Action: click, fill, type, press, hover, scroll, select, or check.")]

    public required string Action { get; init; }

    [ToolParam("Browser page id to operate.")]

    public required string PageId { get; init; }

    public string? ContextId { get; init; }

    [ToolParam("Page version from the snapshot/locate that produced the ref. Required for ref locators; stale versions are rejected without dispatch. For other locators, optional.")]
    public long? ExpectedPageVersion { get; init; }

    public BrowserLocatorInput? Locator { get; init; }

    /// <summary>拖拽终点（仅 action=drag 使用）。</summary>
    [ToolParam("Target locator for action=drag (required together with locator).")]
    public BrowserLocatorInput? ToLocator { get; init; }

    /// <summary>上传的文件（绝对路径；仅 action=upload 使用）。</summary>
    [ToolParam("Absolute file paths to upload (action=upload only).")]
    public List<string>? Files { get; init; }

    [ToolParam("Text for fill/type, or key for press. Values are never returned in activity logs.")]

    public string? Text { get; init; }

    public IReadOnlyList<string>? Values { get; init; }

    public bool? Checked { get; init; }

    public double? DeltaX { get; init; }

    public double? DeltaY { get; init; }

    /// <summary>
    /// 显式声明「动作完成后该元素的值应当是这个」——回执会据此给出 <c>verified</c>，
    /// 于是**一次调用就能确认写入成功**，不需要再发一次 locate/snapshot（设计方案 §4.1/§4.2、G7）。
    /// 表单值只以 <c>matched</c> + 长度形式回传，绝不回显内容。
    /// </summary>
    [ToolParam("Optional expected element value after the action; when set, the receipt reports verified/failed instead of dispatched. The value itself is never echoed.")]
    public string? ExpectValue { get; init; }

    /// <summary>
    /// 输入路径（设计方案 §7）：<c>dom</c>（默认，已验证适用）或 <c>native</c>（真实浏览器输入）。
    /// <b>native 尚未实现 ⇒ 请求它必须明确失败</b>，绝不静默降级成 dom 再回一个"成功"——
    /// 否则调用方会以为走了真实输入路径（设计明确禁止"静默切换语义"）。
    /// </summary>
    [ToolParam("Input path: dom (default, verified DOM events) or native (real browser input via CDP). Actions native cannot express fail explicitly instead of silently falling back to dom.")]
    public string? InputMode { get; init; }

    /// <summary>
    /// 滚动目标模型（§7，仅对 <c>scroll</c> 有意义）：<c>page</c>（滚文档，默认无 locator 时）/
    /// <c>element</c>（滚指定元素的滚动盒）/ <c>to_ref</c>（把元素滚入视野）/ <c>to_top</c> / <c>to_bottom</c>。
    /// 省略时按参数推导（有 locator 无位移 ⇒ <c>to_ref</c>，有 locator 有位移 ⇒ <c>element</c>，无 locator ⇒ <c>page</c>）。
    /// </summary>
    [ToolParam("Scroll target: page | element | to_ref | to_top | to_bottom. Derived from the locator/delta when omitted. Element targets require a ref locator.")]
    public string? ScrollTarget { get; init; }

    /// <summary>坐标 X（CSS viewport 像素，§8.2；action=pointer_click/pointer_move/pointer_drag）。</summary>
    [ToolParam("X coordinate in CSS viewport pixels for pointer actions.")]
    public double? X { get; init; }

    /// <summary>坐标 Y（CSS viewport 像素，§8.2）。</summary>
    [ToolParam("Y coordinate in CSS viewport pixels for pointer actions.")]
    public double? Y { get; init; }

    /// <summary>截图来源坐标必须携带的 observationId；滚动/缩放/布局或页面世代变化后失效（§8.2）。</summary>
    [ToolParam("Screenshot observation id when the coordinates came from a screenshot.")]
    public string? ObservationId { get; init; }
    /// <summary>坐标拖拽的终点 X（CSS viewport 像素，§8.2；仅 action=pointer_drag）。</summary>
    [ToolParam("Target X for action=pointer_drag (CSS viewport pixels).")]
    public double? ToX { get; init; }

    /// <summary>坐标拖拽的终点 Y（CSS viewport 像素）。</summary>
    [ToolParam("Target Y for action=pointer_drag (CSS viewport pixels).")]
    public double? ToY { get; init; }
}



[Tool(

    id: BrowserAgentToolIds.Interact,

    name: "Browser interact",

    description: "Click, fill, type, press, hover, scroll, select, or check an element — or act on raw viewport coordinates with pointer_click/pointer_move/pointer_drag. pointer_click and pointer_move also accept a locator; with a locator they are judged and dispatched as click/hover (visibility, viewport, obstruction, disabled), which is the safer form — in a visible Desktop browser tab.",

    category: ToolCategory.Network,

    permission: ToolPermissionLevel.Low,

    safety: ToolSafetyFlags.RequiresNetwork,
    CatalogPath = "浏览器/页面交互", ShortDescription = "操作网页")]

public sealed class BrowserInteractTool(

    IDesktopBrowserCapabilitySurface surface,

    IDesktopCapabilityCallContextFactory callContexts,

    IBrowserOperationOriginAccessor originAccessor) : BrowserAgentToolBase<BrowserInteractArgs>(originAccessor)

{

    protected override async Task<ToolExecutionResult> ExecuteBrowserCoreAsync(

        BrowserInteractArgs args, ToolExecutionContext context, CancellationToken ct)

    {

        var action = args.Action?.Trim().ToLowerInvariant();

        if (action is not ("click" or "fill" or "type" or "press" or "hover" or "scroll" or "select" or "check" or "pointer_click" or "pointer_move" or "pointer_drag"))

            return BrowserToolResponse.Failure("browser_invalid_arguments", "unsupported interaction action");

        // 输入路径必须显式且被尊重（§7）。未登记的线名 fail closed。
        //
        // press 的默认值**必须**是 native：DOM 路径对 press 只能
        // `el.dispatchEvent(new KeyboardEvent('keydown', ...))`，那是不可信事件，
        // 页面里任何基于真实键盘的监听（抖音的上下键切视频、播放器空格暂停等）
        // 一律不触发——回执报 dispatched，页面却毫无反应，而这正是最难排查的那种“假成功”。
        // 只有 CDP 的 Input.dispatchKeyEvent 能产生可信按键。
        var inputMode = action == "press" ? DesktopInputMode.Native : DesktopInputMode.Dom;
        if (!string.IsNullOrWhiteSpace(args.InputMode))
        {
            if (!DesktopInputModeWire.TryParse(args.InputMode.Trim(), out inputMode))
            {
                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments", "input_mode must be one of dom or native");
            }

            if (inputMode == DesktopInputMode.Native && !DesktopInteractionActionWire.SupportsNativeInput(MapAction(action, args.Checked)))
            {
                // **绝不静默降级成 dom**：那会让调用方以为走了真实输入路径。
                // 原生输入目前覆盖键鼠能表达的动作；其余动作在这里明确 unsupported。
                const string hint =
                    "native input covers click/fill/type/press/check/hover/scroll/drag/pointer_click/pointer_move; use input_mode=dom for this action";
                return BrowserToolResponse.Failure(
                    "browser_input_mode_not_supported",
                    $"native input is not implemented for action '{action}'",
                    value: BrowserOperationFailure.Receipt(
                        new DesktopCapabilityError(
                            DesktopCapabilityErrorCode.UnsupportedCapability,
                            $"native input is not implemented for action '{action}'",
                            retryable: false),
                        hint,
                        MapAction(action, args.Checked),
                        args.ExpectValue),
                    warnings: [hint]);
            }
        }

        // 滚动目标：显式优先；未登记线名 fail closed（不猜测、不回退）。
        DesktopScrollTarget? scrollTarget = null;
        if (!string.IsNullOrWhiteSpace(args.ScrollTarget))
        {
            if (!DesktopScrollTargetWire.TryParse(args.ScrollTarget.Trim(), out var parsedScrollTarget))
            {
                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments",
                    "scroll_target must be one of page, element, to_ref, to_top or to_bottom");
            }

            if (action != "scroll")
            {
                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments", "scroll_target is only valid for the scroll action");
            }

            scrollTarget = parsedScrollTarget;
        }

        // 异常路径也要带原 operationId：call 在 try 作用域内创建，这里先留住它的 id。
        OperationId? callOperationId = null;

        try

        {

            // 形状校验：错误码与文案沿用迁移前（保持 Agent 可见行为）。

            var locator = args.Locator is null ? null : BrowserLocatorInputMapper.ToDesktopLocator(args.Locator);

            if (args.ExpectedPageVersion is <= 0
                || ((locator?.IsReference == true || args.ToLocator?.Kind == "ref") && args.ExpectedPageVersion is null))
                return BrowserToolResponse.Failure("browser_invalid_arguments",
                    "expected_page_version must be the positive pageVersion from the snapshot/locate that produced this ref; re-observe before retrying");

            // 指针动作默认按**坐标**表达（契约层 §8.2 禁止 locator 与坐标混用）。
            // 但坐标动作本身没有元素身份：判定层看不到它在点谁，滚出视口、被遮挡、已被
            // 禁用都拦不住，只能靠调用方保证坐标有效。因此允许用 locator 表达同一意图——
            // 此时**转成元素动作**（click/hover），复用已有的可见性/视口/遮挡/禁用判定与
            // 派发前坐标重采样。两者只能给一个，混用直接拒绝（不静默取其一）。
            if (action is "pointer_click" or "pointer_move" or "pointer_drag")
            {
                var (resolved, pointerError) = BrowserInteractArgumentPolicy.ResolvePointer(
                    action,
                    hasLocator: locator is not null,
                    hasPoint: args.X is not null && args.Y is not null,
                    hasDragTarget: args.ToX is not null && args.ToY is not null);

                if (pointerError is not null)
                    return BrowserToolResponse.Failure("browser_invalid_arguments", pointerError);

                action = resolved;
            }
            else if (action != "scroll" && locator is null)
                return BrowserToolResponse.Failure("browser_invalid_arguments", "locator is required for this action");

            // 拖拽必须**两个端点都给**：只有一个端点无法表达「拖到哪儿」（契约层也会拦，这里给更早的提示）。
            var toLocator = args.ToLocator is null ? null : BrowserLocatorInputMapper.ToDesktopLocator(args.ToLocator);

            if (action == "drag" && toLocator is null)

                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments", "action=drag requires both locator (source) and to_locator (target)");

            if (action == "upload")
        {
            var files = args.Files?.Where(file => !string.IsNullOrWhiteSpace(file)).Select(file => file.Trim()).ToArray();
            if (files is not { Length: > 0 })
            {
                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments", "action=upload requires files (absolute paths)");
            }

            var relative = files.FirstOrDefault(file => !Path.IsPathFullyQualified(file));
            if (relative is not null)
            {
                // 相对路径的含义取决于浏览器进程的工作目录——那是别人的目录，猜一个基准是不诚实的。
                return BrowserToolResponse.Failure(
                    "browser_invalid_arguments", $"upload requires absolute file paths; '{relative}' is relative");
            }
        }

        if (action == "press" && string.IsNullOrWhiteSpace(args.Text))

                return BrowserToolResponse.Failure("browser_invalid_arguments", "text key is required for press");

            if (action == "select" && args.Values is not { Count: > 0 })
                return BrowserToolResponse.Failure("browser_invalid_arguments", "values are required for select");

            if (action == "check" && args.Checked is null)

                return BrowserToolResponse.Failure("browser_invalid_arguments", "checked is required for check");





            if (callContexts.TryCreate(CurrentPermissionEvidenceSummary()) is not { } call)

            {

                return BrowserToolResponse.Failure(

                    "browser_not_connected", "No Desktop is connected for browser capabilities");

            }

            callOperationId = call.OperationId;



            // 调用方给了上下文就直接用，不要先去列清单（宿主集成测试按调用序列断言会抓到）。

            var contextId = string.IsNullOrWhiteSpace(args.ContextId) ? null : args.ContextId!.Trim();

            if (contextId is null)

            {

                if (callContexts.TryCreate(CurrentPermissionEvidenceSummary()) is not { } listCall)
                {
                    return BrowserToolResponse.Failure(
                        "browser_not_connected", "No Desktop is connected for browser capabilities");
                }

                var contexts = await surface.GetContextsAsync(listCall, ct);

                if (contexts.IsFailure)

                {

                    return Failure(contexts.Error!);

                }



                contextId = contexts.Value.Contexts.Count > 0 ? contexts.Value.Contexts[0].ContextId : null;

                if (string.IsNullOrWhiteSpace(contextId))

                {

                    return BrowserToolResponse.Failure("browser_context_not_found", "No browser context is available");

                }

            }



            var target = new DesktopPageTarget(contextId, args.PageId.Trim());



            // 交互是变更类：契约要求**固定版本** ⇒ 先读一次当前状态作为基准

            // （与迁移前"直接作用于当前页"语义等价，且让"等待期间的页面变化"可被检出）。

            if (callContexts.TryCreate(CurrentPermissionEvidenceSummary()) is not { } stateCall)
            {
                return BrowserToolResponse.Failure(
                    "browser_not_connected", "No Desktop is connected for browser capabilities");
            }

            var state = await surface.GetPageStateAsync(target, stateCall, ct);

            if (state.IsFailure)

            {

                return Failure(state.Error!);

            }



            if (!state.Value.Version.IsKnown)

            {

                return BrowserToolResponse.Failure("browser_page_not_found", "Page has no live version to act on");

            }

            if (args.ExpectedPageVersion is { } expected && state.Value.Version.Value != expected)
                return Failure(new DesktopCapabilityError(DesktopCapabilityErrorCode.PageVersionMismatch,
                    "the page changed since this observation; obtain a fresh snapshot/locate and use its pageVersion"),
                    action, args, contextId, call.OperationId);



            // 交互命令本身也必须独立签发 operation id（与列上下文、读页状态分开）。
            // 回执里的 operationId 必须对得上真正驱动动作的那条命令。
            if (callContexts.TryCreate(CurrentPermissionEvidenceSummary()) is not { } interactCall)
            {
                return BrowserToolResponse.Failure(
                    "browser_not_connected", "No Desktop is connected for browser capabilities");
            }

            var interaction = await surface.InteractAsync(

                new BrowserInteractRequest(

                    target,

                    MapAction(action, args.Checked),

                    state.Value.Version,

                    locator,

                    // fill/type 省略 text 时按**空文本**处理（= 清空输入框），与迁移前一致（缺口 #13）。
                    action is "fill" or "type" ? args.Text ?? string.Empty : args.Text,

                    args.Values,

                    args.Checked,

                    args.DeltaX,

                    args.DeltaY,

                    // 输入路径随请求下传：驱动将来据它决定走 DOM 还是 CDP；
                    // 实际用了哪条路径由回执的 inputBackend 如实报告。
                    inputMode,

                    // 滚动目标：显式优先，否则由契约按 locator/位移推导。
                    scrollTarget,

                    // 拖拽终点（仅 action=drag；契约层强制两个端点都给）。
                    toLocator,

                    // 上传文件（仅 action=upload；契约层强制至少一个）。
                    args.Files, x: args.X, y: args.Y, observationId: args.ObservationId, toX: args.ToX, toY: args.ToY),

                interactCall,

                ct);

            if (interaction.IsFailure)
            {
                // 失败也必须给出回执：调用方需要知道「执行到哪一步、是否可能已产生副作用、能否重试」。
                // 只给 code/message 会把"可能已经执行"误读成"没执行"（设计 §4.1）。
                return Failure(interaction.Error!, action, args, contextId, interactCall.OperationId);
            }



            var page = interaction.Value.Page;

            // 证据化回执：把「调用方声明的期望」与「驱动回读的观测值」交给共享判定器，
            // 于是两条传输天然同形（判定只在这里发生一次，映射层不各自再验）。
            // F5：动作前元素快照**不得**当作动作后证据——带该标记时按"未观察到"处理，
            // 判定器会给 unverified（而不是用旧值假失败/假成功）。
            var element = interaction.Value.Element is { IsPreActionObservation: false } observedElement
                ? observedElement
                : null;
            var receipt = BrowserInteractionReceipt.Build(new BrowserInteractionEvidence(
                // 回执使用**本次调用的原 operationId**（而非新 Guid），使 Core/Desktop 两侧能按同一 id 关联。
                interactCall.OperationId,
                MapAction(action, args.Checked),
                RequestedText: args.Text,
                RequestedValues: args.Values,
                RequestedChecked: args.Checked,
                ExpectedValue: args.ExpectValue,
                ElementObserved: element is not null,
                ObservedValue: element?.Value,
                // 值为 null 表示「没读到」（交互回执默认不回显表单值），而不是「读到了空值」。
                // 前者只能判 unverified；把它当成不符会报出假失败，调用方一重试就把内容再追加一遍。
                // 将来驱动在交互后回读表单值，这里会自动转为可断言。
                ValueObservable: element?.Value is not null,
                ObservedSelectedValues: element?.SelectedValues,
                ObservedChecked: element?.IsChecked,
                Execution: BrowserActionExecution.Completed,
                Target: new DesktopPageTarget(contextId, args.PageId.Trim())));
            var retry = BrowserRetryPolicy.Decide(receipt);

            return BrowserToolResponse.Success(

                new BrowserInteractionToolValue

                {

                    Action = action,

                    Page = new BrowserTabToolValue

                    {

                        ContextId = contextId,

                        PageId = args.PageId.Trim(),

                        Title = page.Title ?? string.Empty,

                        Url = page.Url?.AbsoluteUri ?? string.Empty,

                        PageVersion = page.Version.IsKnown ? page.Version.Value : 0,

                    },

                    // 受影响元素由端口在**动作之前**解析（不违反"交互后不得重查旧 Locator"）⇒ 如实回带；

                    // 迁移前这里恒为 null，现在与能力通道的结果一致。

                    Element = element is { } observed ? ToValue(observed) : null,

                    // 关联 id：与本次工具调用同一个 operationId；ToolCallId 供 UI/Desktop 活动记录 join。
                    OperationId = interactCall.OperationId.Value,
                    ToolCallId = OriginAccessor.Current?.ToolCallId,
                    Ok = receipt.Ok,
                    Completion = BrowserActionCompletionWire.NameOf(receipt.Completion),
                    Execution = BrowserActionExecutionWire.NameOf(receipt.Execution),
                    Verification = BrowserActionVerificationWire.NameOf(receipt.Verification),
                    Assertions = receipt.Assertions
                        .Select(assertion => new BrowserAssertionToolValue
                        {
                            Kind = BrowserAssertionKindWire.NameOf(assertion.Kind),
                            Matched = assertion.Matched,
                            Length = assertion.RawLength,
                            Actual = assertion.Actual,
                        })
                        .ToArray(),
                    MayHaveSideEffects = receipt.MayHaveSideEffects,
                    SafeToRetry = receipt.SafeToRetry,
                    RequiresFollowUp = receipt.RequiresFollowUp,
                    RetryDisposition = BrowserRetryDispositionWire.NameOf(retry.Disposition),
                    RetryDetail = retry.Detail,
                    // 实际 backend：本切片只有 DOM 路径（请求 native 已在入口明确失败）。
                    // 实际 backend：**没有静默回落**（native 不支持的动作在上游/驱动明确失败），
                    // 因此请求成功就意味着用的就是这条路径。native 路径不做动作后回读（避免重查旧定位符），
                    // 所以它的回执通常是 dispatched —— 要确认写入请用 dom 或后续 snapshot/locate。
                    InputBackend = DesktopInputModeWire.NameOf(inputMode),

                    // 滚动结果事实（§7）：容器/位移/边界/内容变化。**内容没变不是失败**，
                    // 因此这里只如实报告，不据此改判 completion。
                    Scroll = interaction.Value.Scroll is { } scroll ? BrowserScrollToolValue.From(scroll) : null,

                },

                new BrowserContextId(contextId),

                new PageId(args.PageId.Trim()),

                page.Version.IsKnown ? page.Version.Value : null);

        }

        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }

        catch (BrowserOperationException ex)
        {
            // 异常路径也要带回执：驱动抛出的失败同样是"一次交互的结果"，
            // 只给 code/message 会让调用方看不出到底派发没有（设计 §4.1）。
            var (error, hint) = BrowserOperationFailure.Map(ex.Code, ex.Message);
            return BrowserToolResponse.Failure(
                ex.Code,
                ex.Message,
                value: BrowserOperationFailure.Receipt(
                    error, hint, MapAction(action, args.Checked), args.ExpectValue, callOperationId),
                warnings: hint is null ? null : [hint]);
        }

    }



    /// <summary>工具动作名 → 契约动作。`check` 由 `checked` 的真假决定 Check/Uncheck（与迁移前一致）。</summary>

    private static DesktopInteractionAction MapAction(string action, bool? isChecked) => action switch

    {

        "click" => DesktopInteractionAction.Click,

        "fill" => DesktopInteractionAction.Fill,

        "type" => DesktopInteractionAction.Type,

        "press" => DesktopInteractionAction.Press,

        "hover" => DesktopInteractionAction.Hover,

        "scroll" => DesktopInteractionAction.Scroll,

        "drag" => DesktopInteractionAction.Drag,

        "upload" => DesktopInteractionAction.Upload,

        "select" => DesktopInteractionAction.Select,
                // §8.2 坐标动作（CSS viewport 像素）：必须显式映射，**绝不能落到 _ 兜底**（那会变成 check/uncheck）。
                "pointer_click" => DesktopInteractionAction.PointerClick,
                "pointer_move" => DesktopInteractionAction.PointerMove,
                "pointer_drag" => DesktopInteractionAction.PointerDrag,

        _ => isChecked == false ? DesktopInteractionAction.Uncheck : DesktopInteractionAction.Check,

    };



    /// <summary>
    /// 受影响元素的投影：与定位共用同一套展示规则（text 与 name 相同则省略、bbox 最多一位小数）。
    /// <c>checked</c> 在这里保留 —— 交互后"到底勾上没有"正是这一条的直接证据，
    /// 而表单值仍不回显（回执走脱敏断言）。
    /// </summary>
    private static BrowserElementToolValue ToValue(DesktopElementRef element) =>
        BrowserToolResponse.Element(element, includeValue: false, includeChecked: true);



    /// <summary>
    /// 交互失败：把错误判成**回执**（执行阶段由错误目录推导）并随失败一起返回。
    /// 关键事实是「是否已经派发」——超时/断连可能已经产生副作用，绝不能只给一个 code 就完事。
    /// </summary>
    private static ToolExecutionResult Failure(
        DesktopCapabilityError error,
        string? action = null,
        BrowserInteractArgs? args = null,
        string? contextId = null,
        OperationId? operationId = null)
    {
        var resolvedOperationId = operationId ?? OperationId.NewId();
        var receipt = BrowserInteractionReceipt.Build(new BrowserInteractionEvidence(
            resolvedOperationId,
            MapAction(action ?? "click", args?.Checked),
            ExpectedValue: args?.ExpectValue,
            Execution: BrowserInteractionReceipt.ExecutionFor(error),
            Target: contextId is null ? null : new DesktopPageTarget(contextId, args!.PageId.Trim()),
            Error: error));
        var retry = BrowserRetryPolicy.Decide(receipt);

        return BrowserCapabilityFailure.From(
            error,
            "browser_interact_failed",
            "stale_element_reference",
            value: new BrowserReceiptToolValue
            {
                Operation = receipt.Operation.ToString(),
                OperationId = resolvedOperationId.Value,
                Completion = BrowserActionCompletionWire.NameOf(receipt.Completion),
                Execution = BrowserActionExecutionWire.NameOf(receipt.Execution),
                Verification = BrowserActionVerificationWire.NameOf(receipt.Verification),
                MayHaveSideEffects = receipt.MayHaveSideEffects,
                SafeToRetry = receipt.SafeToRetry,
                RequiresFollowUp = receipt.RequiresFollowUp,
                RetryDisposition = BrowserRetryDispositionWire.NameOf(retry.Disposition),
                RetryDetail = retry.Detail,
            });
    }

}

