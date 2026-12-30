using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Models;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

public interface IRuntimeDispatch
{
    Task<RuntimeDispatchResult> ExecuteAsync(RuntimeDispatchRequest request, CancellationToken external);
    IAsyncEnumerable<ServerSentEventFrame> ExecuteStreamAsync(RuntimeDispatchRequest request, CancellationToken external);
    Task<RuntimeDispatchResult> ExecuteWakeupAsync(DispatchWakeupRequest request, CancellationToken external);
}

public interface IRuntimeSessionControl
{
    IReadOnlyList<AgentInstanceRecord> ListActive();
    void Terminate(string sessionId);
}

public interface IRuntimeSessionStore
{
    SessionRuntimeRecord? Get(string sessionId);
    IReadOnlyList<SessionRuntimeRecord> GetAll();
    IReadOnlyList<SessionRuntimeRecord> GetExpired(TimeSpan timeout);
    void Terminate(string sessionId, string reason);
}

public interface IExecutionControl
{
    void Cancel(string sessionId);
    void Freeze(string sessionId);
    void Resume(string sessionId);
}

public interface IResumeAnchorReader
{
    ResumeAnchor? GetAnchor(string sessionId);
}

public interface INativeCapabilityExecutor
{
    Task<NativeCapabilityInvokeResult> ExecuteAsync(NativeCapabilityInvokeRequest request, CancellationToken ct);
    IReadOnlyList<NativeCapabilityDescriptor> GetAllCapabilities();
}
