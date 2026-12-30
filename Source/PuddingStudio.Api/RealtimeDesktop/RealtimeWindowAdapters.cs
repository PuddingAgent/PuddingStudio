using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingAgent.Tools;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>基于 <see cref="TimeProvider"/> 的宿主时钟适配器（S5）。</summary>
public sealed class SystemRealtimeClock : IRealtimeClock
{
    private readonly TimeProvider _timeProvider;
    private readonly long _originTimestamp;

    public SystemRealtimeClock(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _originTimestamp = _timeProvider.GetTimestamp();
    }

    public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();

    public TimeSpan Elapsed => _timeProvider.GetElapsedTime(_originTimestamp);
}

/// <summary>
/// 进程内单窗口写互斥锁（设计方案 §3：普通 Agent Loop 与实时会话不得同时向同一窗口写入）。
/// </summary>
public sealed class WindowWriteLockRegistry : IWindowWriteLock
{
    private readonly ConcurrentDictionary<long, string> _owners = new();

    public Task<IWindowWriteLease?> TryAcquireAsync(long windowHandle, string runId, CancellationToken ct)
    {
        if (windowHandle <= 0 || string.IsNullOrWhiteSpace(runId))
            return Task.FromResult<IWindowWriteLease?>(null);

        if (!_owners.TryAdd(windowHandle, runId))
            return Task.FromResult<IWindowWriteLease?>(null);

        IWindowWriteLease lease = new Lease(_owners, windowHandle, runId);
        return Task.FromResult<IWindowWriteLease?>(lease);
    }

    private sealed class Lease(
        ConcurrentDictionary<long, string> owners,
        long windowHandle,
        string ownerRunId) : IWindowWriteLease
    {
        private int _disposed;

        public long WindowHandle => windowHandle;
        public string OwnerRunId => ownerRunId;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            owners.TryRemove(new KeyValuePair<long, string>(windowHandle, ownerRunId));
        }
    }
}

/// <summary>单次观察产出的视觉制品与原始工具输出元数据，供 Responses 规划适配器精确附带图像引用。</summary>
public sealed record CapturedSnapshotArtifacts(
    string SnapshotId,
    string RawSnapshotJson,
    string? ImageArtifactId,
    string? GuideArtifactId,
    bool ImageAttached,
    bool CanPoint,
    int Width,
    int Height);

/// <summary>会话级有界快照元数据表，隔离在 Host 侧，不污染纯 BCL 组件契约。</summary>
public sealed class RealtimeSnapshotArtifactStore
{
    private const int MaxEntries = 32;
    private readonly object _gate = new();
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, CapturedSnapshotArtifacts> _bySnapshotId = new(StringComparer.Ordinal);

    public CapturedSnapshotArtifacts? LastVisual { get; private set; }

    public void Record(CapturedSnapshotArtifacts entry)
    {
        lock (_gate)
        {
            if (!_bySnapshotId.ContainsKey(entry.SnapshotId))
                _order.Enqueue(entry.SnapshotId);
            _bySnapshotId[entry.SnapshotId] = entry;
            if (entry.ImageArtifactId is not null)
                LastVisual = entry;

            while (_order.Count > MaxEntries)
            {
                var oldest = _order.Dequeue();
                _bySnapshotId.Remove(oldest);
            }
        }
    }

    public bool TryGet(string snapshotId, out CapturedSnapshotArtifacts artifacts)
    {
        lock (_gate)
        {
            return _bySnapshotId.TryGetValue(snapshotId, out artifacts!);
        }
    }
}

/// <summary>
/// 复用既有 <see cref="ComputerSnapshotTool"/> 的窗口观察适配器（S5/M2）。
/// 校验 <c>SupportsVision=true</c> + <c>Protocol=responses</c>、<c>image.attached</c> 与 <c>visual.canPoint</c>。
/// </summary>
public sealed class ComputerWindowToolObserverAdapter : IWindowObserver
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ComputerSnapshotTool _snapshotTool;
    private readonly IVisualArtifactLocalFileResolver? _localArtifactResolver;
    private readonly RealtimeSnapshotArtifactStore _artifactStore;
    private readonly LlmRouteSnapshot? _frozenLlmRoute;
    private readonly CapabilityPolicy _capabilityPolicy;
    private readonly IRealtimeClock _clock;
    private readonly TimeSpan _controlSnapshotTtl;
    private int _callSeq;

    public ComputerWindowToolObserverAdapter(
        ComputerSnapshotTool snapshotTool,
        RealtimeSnapshotArtifactStore artifactStore,
        IRealtimeClock clock,
        LlmRouteSnapshot? frozenLlmRoute = null,
        IVisualArtifactLocalFileResolver? localArtifactResolver = null,
        CapabilityPolicy? capabilityPolicy = null,
        TimeSpan? controlSnapshotTtl = null)
    {
        _snapshotTool = snapshotTool ?? throw new ArgumentNullException(nameof(snapshotTool));
        _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _frozenLlmRoute = frozenLlmRoute;
        _localArtifactResolver = localArtifactResolver;
        _capabilityPolicy = capabilityPolicy ?? new CapabilityPolicy
        {
            AllowedToolNames = ["computer_snapshot", "computer_act"],
        };
        _controlSnapshotTtl = controlSnapshotTtl ?? TimeSpan.FromSeconds(45);
    }

    public async Task<WindowObservationResult> ObserveAsync(WindowObservationRequest request, CancellationToken ct)
    {
        if (request.Binding.IsSubAgent)
        {
            return WindowObservationResult.Fail(
                WindowObservationErrorKind.PermissionDenied,
                "Sub-agents cannot observe or inherit window control sessions.");
        }

        if (request.VisualOnly && !CanAttachVisual(_frozenLlmRoute))
        {
            return WindowObservationResult.Fail(
                WindowObservationErrorKind.VisualNotAllowed,
                "Visual mode requires a frozen Responses route with SupportsVision=true.");
        }

        var argsJson = JsonSerializer.Serialize(new
        {
            handle = request.Binding.Window.Handle,
            control = request.Control,
            include_image = request.IncludeImage || request.VisualOnly,
            visual_only = request.VisualOnly,
            show_diff = false,
        }, JsonOptions);

        var toolContext = new ToolExecutionContext
        {
            WorkspaceId = request.Binding.WorkspaceId,
            SessionId = request.Binding.SessionId,
            AgentInstanceId = request.Binding.AgentInstanceId,
            CapabilityPolicy = _capabilityPolicy,
            CallerLlmSnapshot = _frozenLlmRoute,
            ExecutionIdentity = new RuntimeExecutionIdentity
            {
                Kind = RuntimeExecutionKind.ConversationTurn,
                ConversationId = request.Binding.SessionId,
                RunId = request.Binding.RunId,
                TraceId = null,
            },
        };

        var callId = $"rt_snap_{Interlocked.Increment(ref _callSeq)}";
        var result = await _snapshotTool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = callId,
            ArgumentsJson = argsJson,
            Context = toolContext,
        }, ct);

        if (!result.Success)
        {
            return WindowObservationResult.Fail(
                ClassifyObservationError(result.Error),
                result.Error ?? "Window observation failed.");
        }

        if (string.IsNullOrWhiteSpace(result.Output))
        {
            return WindowObservationResult.Fail(
                WindowObservationErrorKind.Unavailable,
                "computer_snapshot returned empty output.");
        }

        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;

        var snapshotId = root.TryGetProperty("snapshotId", out var sidProp) ? sidProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return WindowObservationResult.Fail(
                WindowObservationErrorKind.Unavailable,
                "computer_snapshot output did not include snapshotId.");
        }

        var returnedHandle = root.TryGetProperty("handle", out var handleProp) && handleProp.TryGetInt64(out var parsedHandle)
            ? parsedHandle
            : request.Binding.Window.Handle;

        var observedWindow = returnedHandle == request.Binding.Window.Handle
            ? request.Binding.Window
            : request.Binding.Window with { Handle = returnedHandle };

        var incomplete = root.TryGetProperty("incomplete", out var incProp) && incProp.ValueKind == JsonValueKind.True;
        var controls = ParseControls(root, out var firstVisibleItem);

        VisualFrame? visualFrame = null;
        string? imageArtifactId = null;
        string? guideArtifactId = null;
        var imageAttached = false;
        var canPoint = false;
        var width = 0;
        var height = 0;

        if (root.TryGetProperty("image", out var imageNode) && imageNode.ValueKind == JsonValueKind.Object)
        {
            imageArtifactId = ExtractArtifactId(imageNode, "uri");
            guideArtifactId = ExtractArtifactId(imageNode, "guide");
            imageAttached = imageNode.TryGetProperty("attached", out var attProp) && attProp.ValueKind == JsonValueKind.True;
            width = imageNode.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out var w) ? w : 0;
            height = imageNode.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var h) ? h : 0;
        }

        // Also cross-check tool content parts when tool attached native images.
        var partIds = result.ToolContentParts?
            .OfType<LlmImagePart>()
            .Select(p => p.ArtifactId)
            .ToArray() ?? [];
        if (imageArtifactId is null && partIds.Length > 0)
            imageArtifactId = partIds[0];
        if (guideArtifactId is null && partIds.Length > 1)
            guideArtifactId = partIds[1];

        if (request.VisualOnly)
        {
            if (!imageAttached || string.IsNullOrWhiteSpace(imageArtifactId) || partIds.Length == 0)
            {
                return WindowObservationResult.Fail(
                    WindowObservationErrorKind.VisualNotAllowed,
                    "computer_snapshot did not attach a native window image (image.attached != true).");
            }

            var targets = new List<VisualTarget>();
            if (root.TryGetProperty("visual", out var visualNode) && visualNode.ValueKind == JsonValueKind.Object)
            {
                canPoint = visualNode.TryGetProperty("canPoint", out var cpProp) && cpProp.ValueKind == JsonValueKind.True;
                if (visualNode.TryGetProperty("targets", out var targetsNode) && targetsNode.ValueKind == JsonValueKind.Array)
                {
                    foreach (var targetElem in targetsNode.EnumerateArray())
                    {
                        if (targetElem.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id)
                            && targetElem.TryGetProperty("x", out var xProp) && xProp.TryGetInt32(out var x)
                            && targetElem.TryGetProperty("y", out var yProp) && yProp.TryGetInt32(out var y))
                        {
                            targets.Add(new VisualTarget(id, x, y));
                        }
                    }
                }
            }

            if (request.Control && !canPoint)
            {
                return WindowObservationResult.Fail(
                    WindowObservationErrorKind.Unavailable,
                    "Visual control snapshot does not provide pointable geometry (visual.canPoint != true).");
            }

            var imageBytes = await ResolveArtifactSizeBytesAsync(request.Binding.WorkspaceId, imageArtifactId, ct);
            var guideBytes = string.IsNullOrWhiteSpace(guideArtifactId)
                ? 0
                : await ResolveArtifactSizeBytesAsync(request.Binding.WorkspaceId, guideArtifactId, ct);

            visualFrame = new VisualFrame(
                CanPoint: canPoint,
                Width: Math.Max(1, width),
                Height: Math.Max(1, height),
                ImageByteCount: Math.Max(1, imageBytes),
                GuideImageByteCount: string.IsNullOrWhiteSpace(guideArtifactId) ? 0 : Math.Max(1, guideBytes),
                Targets: targets,
                IsSensitiveBlocked: false);
        }

        _artifactStore.Record(new CapturedSnapshotArtifacts(
            snapshotId,
            result.Output,
            imageArtifactId,
            guideArtifactId,
            imageAttached,
            canPoint,
            width,
            height));

        var now = _clock.UtcNow;
        var snapshot = new WindowSnapshot(
            SnapshotId: snapshotId,
            Window: observedWindow,
            CapturedAtUtc: now,
            ExpiresAtUtc: now.Add(_controlSnapshotTtl),
            IsControl: request.Control,
            IsVisualOnly: request.VisualOnly,
            IsIncomplete: incomplete,
            Controls: controls,
            Visual: visualFrame,
            FirstVisibleItem: firstVisibleItem);

        return WindowObservationResult.Ok(snapshot);
    }

    public static bool CanAttachVisual(LlmRouteSnapshot? route) =>
        route?.SupportsVision == true
        && string.Equals(route.Protocol, "responses", StringComparison.OrdinalIgnoreCase);

    private async Task<int> ResolveArtifactSizeBytesAsync(string workspaceId, string artifactId, CancellationToken ct)
    {
        if (_localArtifactResolver is null)
            return 1;

        try
        {
            var local = await _localArtifactResolver.ResolveLocalFileAsync(workspaceId, artifactId, ct);
            if (local is not null && !string.IsNullOrWhiteSpace(local.Path) && File.Exists(local.Path))
            {
                var length = new FileInfo(local.Path).Length;
                if (length > 0)
                    return (int)Math.Min(int.MaxValue, length);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Fall back to 1 byte so TotalOutboundImages still counts this attached image.
        }

        return 1;
    }

    private static string? ExtractArtifactId(JsonElement imageNode, string propertyName)
    {
        if (!imageNode.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        const string prefix = "artifact://";
        return raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? raw[prefix.Length..]
            : raw;
    }

    private static IReadOnlyList<ObservedControl> ParseControls(JsonElement root, out string? firstVisibleItem)
    {
        firstVisibleItem = null;
        if (!root.TryGetProperty("rows", out var rowsNode) || rowsNode.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ObservedControl>();
        foreach (var row in rowsNode.EnumerateArray())
        {
            var reference = row.TryGetProperty("ref", out var rProp) ? rProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(reference))
                continue;

            var parent = row.TryGetProperty("parent", out var pProp) && pProp.ValueKind == JsonValueKind.String
                ? pProp.GetString()
                : null;
            var role = row.TryGetProperty("role", out var roleProp) ? roleProp.GetString() ?? "Control" : "Control";
            var name = row.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
            var value = row.TryGetProperty("value", out var valProp) && valProp.ValueKind == JsonValueKind.String
                ? valProp.GetString()
                : null;
            var state = row.TryGetProperty("state", out var stateProp) && stateProp.ValueKind == JsonValueKind.String
                ? stateProp.GetString()
                : null;

            var actions = new List<string>();
            if (row.TryGetProperty("actions", out var actsProp) && actsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var act in actsProp.EnumerateArray())
                {
                    if (act.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(act.GetString()))
                        actions.Add(act.GetString()!);
                }
            }

            TryParseScrollState(state, out var scrollOffset, out var scrollMax);

            var isProtected = role.Contains("Password", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "protected", StringComparison.OrdinalIgnoreCase)
                || name.Contains("密码", StringComparison.Ordinal);

            if (firstVisibleItem is null
                && !string.IsNullOrWhiteSpace(name)
                && (role.Contains("ListItem", StringComparison.OrdinalIgnoreCase)
                    || role.Contains("TreeItem", StringComparison.OrdinalIgnoreCase)
                    || role.Contains("DataItem", StringComparison.OrdinalIgnoreCase)
                    || role.Contains("Row", StringComparison.OrdinalIgnoreCase)))
            {
                firstVisibleItem = name;
            }

            list.Add(new ObservedControl(
                Ref: reference,
                Name: name,
                ControlType: role,
                Actions: actions,
                State: state,
                Value: value,
                ParentRef: parent,
                ScrollOffset: scrollOffset,
                ScrollMax: scrollMax,
                IsProtected: isProtected,
                IsSensitive: isProtected));
        }

        return list;
    }

    private static void TryParseScrollState(string? state, out int? scrollOffset, out int? scrollMax)
    {
        scrollOffset = null;
        scrollMax = null;
        if (string.IsNullOrWhiteSpace(state))
            return;

        // Supports optional structured hint such as "scroll:20/100" from synthetic test windows.
        var idx = state.IndexOf("scroll:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return;

        var slice = state[(idx + "scroll:".Length)..].Split([' ', ';', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(slice))
            return;

        var parts = slice.Split('/');
        if (parts.Length == 2
            && int.TryParse(parts[0], out var offset)
            && int.TryParse(parts[1], out var max))
        {
            scrollOffset = offset;
            scrollMax = max;
        }
    }

    internal static WindowObservationErrorKind ClassifyObservationError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return WindowObservationErrorKind.Unavailable;

        var lower = error.ToLowerInvariant();
        if (lower.Contains("permission_expired", StringComparison.Ordinal) || lower.Contains("expired", StringComparison.Ordinal))
            return WindowObservationErrorKind.PermissionExpired;
        if (lower.Contains("permission_denied", StringComparison.Ordinal) || lower.Contains("denied", StringComparison.Ordinal))
            return WindowObservationErrorKind.PermissionDenied;
        if (lower.Contains("window_replaced", StringComparison.Ordinal) || lower.Contains("invalid_window_response", StringComparison.Ordinal))
            return WindowObservationErrorKind.WindowReplaced;
        if (lower.Contains("screen_locked", StringComparison.Ordinal) || lower.Contains("locked", StringComparison.Ordinal))
            return WindowObservationErrorKind.ScreenLocked;
        if (lower.Contains("disconnected", StringComparison.Ordinal))
            return WindowObservationErrorKind.Disconnected;
        if (lower.Contains("timeout", StringComparison.Ordinal))
            return WindowObservationErrorKind.Timeout;
        if (lower.Contains("visual mode needs", StringComparison.Ordinal) || lower.Contains("window_image_unavailable", StringComparison.Ordinal))
            return WindowObservationErrorKind.VisualNotAllowed;
        if (lower.Contains("sensitive", StringComparison.Ordinal))
            return WindowObservationErrorKind.SensitiveRegionBlocked;

        return WindowObservationErrorKind.Unavailable;
    }
}

/// <summary>
/// 复用既有 <see cref="ComputerActTool"/> 的窗口动作执行适配器（S5/M2）。
/// </summary>
public sealed class ComputerWindowToolActionExecutorAdapter : IWindowActionExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ComputerActTool _actTool;
    private readonly CapabilityPolicy _capabilityPolicy;
    private int _callSeq;

    public ComputerWindowToolActionExecutorAdapter(
        ComputerActTool actTool,
        CapabilityPolicy? capabilityPolicy = null)
    {
        _actTool = actTool ?? throw new ArgumentNullException(nameof(actTool));
        _capabilityPolicy = capabilityPolicy ?? new CapabilityPolicy
        {
            AllowedToolNames = ["computer_snapshot", "computer_act"],
        };
    }

    public static string SerializeComputerActArguments(ActionProposal proposal) =>
        JsonSerializer.Serialize(new
        {
            snapshot_id = proposal.SnapshotId,
            element_ref = proposal.IsVisualAction ? null : proposal.ElementRef,
            target_id = proposal.IsVisualAction ? proposal.TargetId : null,
            image_x = proposal.IsVisualAction ? proposal.ImageX : null,
            image_y = proposal.IsVisualAction ? proposal.ImageY : null,
            action = proposal.Action,
            text = proposal.Text,
        }, JsonOptions);

    public async Task<ActionExecutionReceipt> ExecuteAsync(
        SessionBinding binding,
        WindowSnapshot snapshot,
        ActionProposal proposal,
        CancellationToken ct)
    {
        var argsJson = SerializeComputerActArguments(proposal);
        var toolContext = new ToolExecutionContext
        {
            WorkspaceId = binding.WorkspaceId,
            SessionId = binding.SessionId,
            AgentInstanceId = binding.AgentInstanceId,
            CapabilityPolicy = _capabilityPolicy,
            ExecutionIdentity = new RuntimeExecutionIdentity
            {
                Kind = binding.IsSubAgent ? RuntimeExecutionKind.SubAgent : RuntimeExecutionKind.ConversationTurn,
                ConversationId = binding.SessionId,
                RunId = binding.RunId,
                TraceId = null,
            },
        };

        var callId = $"rt_act_{Interlocked.Increment(ref _callSeq)}";
        var result = await _actTool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = callId,
            ArgumentsJson = argsJson,
            Context = toolContext,
        }, ct);

        return MapToolResultToReceipt(proposal.ActionId, result);
    }

    internal static ActionExecutionReceipt MapToolResultToReceipt(string actionId, ToolExecutionResult result)
    {
        string? completionText = result.Status;
        string? errorCode = result.Error;
        bool mayHaveSideEffects = true;

        if (!string.IsNullOrWhiteSpace(result.Output))
        {
            try
            {
                using var doc = JsonDocument.Parse(result.Output);
                var root = doc.RootElement;
                if (root.TryGetProperty("completion", out var compProp) && compProp.ValueKind == JsonValueKind.String)
                    completionText = compProp.GetString();
                if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                    errorCode = errProp.GetString();
                if (root.TryGetProperty("mayHaveSideEffects", out var sideProp)
                    && (sideProp.ValueKind == JsonValueKind.True || sideProp.ValueKind == JsonValueKind.False))
                    mayHaveSideEffects = sideProp.GetBoolean();
            }
            catch (JsonException)
            {
                // Preserve status/error fallback below.
            }
        }

        var normalized = completionText?.Trim().ToLowerInvariant();
        var receiptLost = string.Equals(errorCode, "worker_lost_after_submission", StringComparison.OrdinalIgnoreCase);

        return normalized switch
        {
            "verified" => new ActionExecutionReceipt(
                actionId,
                ActionExecutionCompletion.Verified,
                ErrorCode: errorCode,
                HasSideEffect: true,
                ObservedChange: true,
                Message: "computer_act verified"),

            "dispatched" => new ActionExecutionReceipt(
                actionId,
                ActionExecutionCompletion.Dispatched,
                ErrorCode: errorCode,
                HasSideEffect: true,
                ObservedChange: false,
                Message: "computer_act dispatched; re-observation required"),

            "blocked" => new ActionExecutionReceipt(
                actionId,
                ActionExecutionCompletion.Blocked,
                ErrorCode: errorCode ?? "blocked",
                HasSideEffect: mayHaveSideEffects && !string.Equals(normalized, "blocked", StringComparison.Ordinal),
                ObservedChange: false,
                Message: errorCode ?? "computer_act blocked"),

            "failed" => new ActionExecutionReceipt(
                actionId,
                ActionExecutionCompletion.Failed,
                ErrorCode: errorCode ?? "failed",
                HasSideEffect: mayHaveSideEffects,
                ObservedChange: false,
                Message: errorCode ?? "computer_act failed"),

            _ => new ActionExecutionReceipt(
                actionId,
                ActionExecutionCompletion.Unknown,
                ErrorCode: errorCode ?? "unknown",
                HasSideEffect: true,
                ObservedChange: false,
                Message: errorCode ?? "computer_act outcome unknown",
                ReceiptLost: receiptLost),
        };
    }
}
