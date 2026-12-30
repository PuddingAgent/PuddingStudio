using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingTools.Routing;

namespace PuddingAgent.Services;

public static class DistributedNodeServices
{
    public static IServiceCollection AddDistributedNodes(this IServiceCollection services,
        IConfiguration configuration, PuddingDataPaths paths)
    {
        var section = configuration.GetSection("Execution:DistributedNodes");
        if (!section.GetValue<bool>("Enabled")) return services;

        services.AddSingleton(_ => new NodeEndpoint(section["ListenAddress"] ?? "127.0.0.1",
            section.GetValue("Port", 8211), section["Transport"] ?? "tls",
            section.GetValue<bool>("AllowPlain"), section["TrustedNetwork"],
            section["ServerPfx"], section["ServerPasswordFile"],
            section["ClientCaPfx"], section["ClientCaPasswordFile"]));
        services.AddSingleton(sp => new NodeControl(Path.Combine(paths.DatabasesRoot, "execution_nodes.sqlite"),
            TimeProvider.System, sp.GetRequiredService<ILogger<NodeControl>>(), sp.GetRequiredService<NodeEndpoint>(),
            useReadWritePatch: true));
        services.AddSingleton<IRemoteCliResolver>(sp => sp.GetRequiredService<NodeControl>());
        services.AddSingleton<INodeBindings, NodeBindings>();
        services.AddSingleton<IRemoteToolRouter>(sp => new RemoteToolRouter(sp.GetRequiredService<NodeControl>()));
        services.AddHostedService<NodeListener>();
        return services;
    }
}

internal sealed class NodeBindings(NodeControl control) : INodeBindings
{
    public string AgentNode(string workspace, string agent) => control.Binding(workspace, agent) ?? "local";
    public string? TaskNode(string workspace, string task) => control.TaskOverride(workspace, task);
    public void Release(string workspace, string agent) => control.Release(workspace, agent);

    public void BindNew(string workspace, string agent, string? node, bool isAdmin)
    {
        if (node == "local") return;
        if (!Guid.TryParse(node, out var id) || id == Guid.Empty)
            throw new ArgumentException("请选择本机或在线工作节点。");
        if (!isAdmin) throw new UnauthorizedAccessException("只有管理员可以绑定远程节点。");
        try { control.BindNew(workspace, agent, new NodeId(id)); }
        catch (NodeUnavailableException ex) { throw new ArgumentException(ex.Message, ex); }
    }
}
