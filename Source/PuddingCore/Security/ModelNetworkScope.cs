namespace PuddingCode.Security;

/// <summary>将服务商声明的网络范围映射到固定的连接池及其地址策略。缺省为公网，未知值拒绝。</summary>
public sealed class ModelNetworkScope
{
    public static readonly ModelNetworkScope Public = new("public", "DirectLlm", OutboundUrlSafetyPolicy.ModelApiPublic);
    public static readonly ModelNetworkScope Private = new("private", "DirectLlmPrivate", OutboundUrlSafetyPolicy.ModelApiPrivate);
    public static readonly ModelNetworkScope Local = new("local", "DirectLlmLocal", OutboundUrlSafetyPolicy.ModelApiLocal);

    public string Name { get; }
    public string ClientName { get; }
    private readonly OutboundUrlSafetyPolicy _policy;

    private ModelNetworkScope(string name, string clientName, OutboundUrlSafetyPolicy policy)
        => (Name, ClientName, _policy) = (name, clientName, policy);

    public static ModelNetworkScope? Find(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "public" => Public,
        "private" => Private,
        "local" => Local,
        _ => null
    };

    public static ModelNetworkScope Parse(string? value) => Find(value)
        ?? throw new InvalidOperationException("请选择公网云服务、内网自建服务或本机模型。");

    public OutboundUrlSafetyPolicy Policy(OutboundPolicyRuntime? runtime) =>
        runtime is null ? _policy : _policy.WithRuntime(runtime);
}
