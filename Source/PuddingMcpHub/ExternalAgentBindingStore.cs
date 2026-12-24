using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingMcpServer.Contracts;

namespace PuddingMcpHub;

/// <summary>One writer under the Core DataRoot lease. Never publish a change before atomic replacement.</summary>
public sealed class ExternalAgentBindingStore(string path) : IMcpTokenAuthenticator
{
    private sealed record Row(ExternalAgentBinding Binding, byte[]? Salt = null, byte[]? Hash = null);
    private readonly object sync = new();
    private Dictionary<string, Row>? rows;
    private Dictionary<string, Row> Rows => rows ??= File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, Row>>(File.ReadAllBytes(path)) ?? throw new InvalidDataException()
        : [];

    public ExternalAgentBinding[] List(string workspace, string actor)
    {
        lock (sync) return Rows.Values.Select(x => x.Binding)
            .Where(b => b.WorkspaceId == workspace && b.ActorId == actor).ToArray();
    }

    public ExternalAgentBinding? Find(string workspace, string agentId)
    {
        lock (sync) return Rows.TryGetValue(agentId, out var row) && row.Binding.WorkspaceId == workspace
            ? row.Binding : null;
    }

    public BindingIssue Create(string workspace, string actor, BindingSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        lock (sync)
        {
            var binding = new ExternalAgentBinding("mcp." + Guid.NewGuid().ToString("N"), workspace, actor,
                "外部智能体", true, ExternalAgentBinding.Defaults, [], new(), false, DateTimeOffset.UtcNow, null, null);
            return Issue(Apply(binding, settings));
        }
    }

    private Row Owned(string workspace, string actor, string id) =>
        Rows.TryGetValue(id, out var row) && row.Binding.WorkspaceId == workspace && row.Binding.ActorId == actor
            ? row : throw new KeyNotFoundException();

    public ExternalAgentBinding Update(string workspace, string actor, string id, BindingSettings settings)
    {
        lock (sync)
        {
            var row = Owned(workspace, actor, id);
            return Save(row with { Binding = Apply(row.Binding, settings) });
        }
    }

    private static ExternalAgentBinding Apply(ExternalAgentBinding current, BindingSettings settings)
    {
        var permissions = settings.AllowedHubPermissions?.ToImmutableHashSet().Add(McpPermissionGroups.Identity)
            ?? current.AllowedHubPermissions;
        var policy = settings.BudgetPolicy ?? current.BudgetPolicy;
        var name = settings.DisplayName?.Trim() ?? current.DisplayName;
        if (name.Length is 0 or > 100 || name.Any(char.IsControl) ||
            !permissions.IsSubsetOf(McpPermissionGroups.All) ||
            policy.MessageBudget is < 0 or > 32 || policy.HopBudget is < 0 or > 16)
            throw new ArgumentException("请检查名称、权限组和消息额度。");
        return current with { DisplayName = name, Enabled = settings.Enabled ?? current.Enabled,
            AllowedHubPermissions = permissions, BudgetPolicy = policy };
    }

    public BindingIssue Reset(string workspace, string actor, string id)
    {
        lock (sync) return Issue(Owned(workspace, actor, id).Binding);
    }

    public ExternalAgentBinding Revoke(string workspace, string actor, string id)
    {
        lock (sync) return Save(new(Owned(workspace, actor, id).Binding with
            { TokenActive = false, TokenRevokedAt = DateTimeOffset.UtcNow }));
    }

    private BindingIssue Issue(ExternalAgentBinding binding)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var token = "pdm_" + binding.AgentId[4..] + "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return new(Save(new(binding with { TokenActive = true, TokenIssuedAt = DateTimeOffset.UtcNow,
            TokenRevokedAt = null }, salt, Digest(salt, token))), token);
    }

    private static byte[] Digest(byte[] salt, string token) =>
        SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(token)]);

    private ExternalAgentBinding Save(Row row)
    {
        Persist(new Dictionary<string, Row>(Rows) { [row.Binding.AgentId] = row });
        return row.Binding;
    }

    /// <summary>Permanently forgets a binding and its credential; a foreign or unknown id throws KeyNotFoundException.</summary>
    public void Remove(string workspace, string actor, string id)
    {
        lock (sync)
        {
            Owned(workspace, actor, id);
            var next = new Dictionary<string, Row>(Rows);
            next.Remove(id);
            Persist(next);
        }
    }

    private void Persist(Dictionary<string, Row> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(next));
        File.Move(temp, path, overwrite: true);
        rows = next;
    }

    public ValueTask<McpAuthResult> AuthenticateAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (accessToken is not { Length: 101 } || !accessToken.StartsWith("pdm_", StringComparison.Ordinal)
                || accessToken[36] != '_' || !Rows.TryGetValue("mcp." + accessToken[4..36], out var row)
                || row is not { Salt: not null, Hash: not null, Binding: { Enabled: true, TokenActive: true } b }
                || !CryptographicOperations.FixedTimeEquals(row.Hash, Digest(row.Salt, accessToken)))
                return ValueTask.FromResult(McpAuthResult.Failure("invalid_token"));

            return ValueTask.FromResult(McpAuthResult.Success(new ExternalAgentPrincipal
            {
                AgentId = b.AgentId, ActorId = b.ActorId, WorkspaceId = b.WorkspaceId,
                TokenSubject = Convert.ToHexString(row.Salt), AllowedPermissions = b.AllowedHubPermissions,
                AllowedToolPacks = b.AllowedToolPacks
            }));
        }
    }
}
