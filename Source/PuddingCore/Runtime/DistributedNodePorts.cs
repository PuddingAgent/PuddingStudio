using PuddingCode.Tools;

namespace PuddingCode.Runtime;

/// <summary>Optional controller-owned projections. Absence preserves the standalone creation and query paths.</summary>
public interface INodeBindings
{
    string? AgentNode(string workspace, string agent);
    string? TaskNode(string workspace, string task);
    void BindNew(string workspace, string agent, string? node, bool isAdmin);
    void Release(string workspace, string agent);
}

/// <summary>Invoked only after the regular tool has passed admission. Null means this tool belongs on the host.</summary>
public interface IRemoteToolRouter
{
    Task<ToolExecutionResult?> TryExecuteAsync(ToolDescriptor tool, ToolExecutionRequest request, CancellationToken ct);
}
