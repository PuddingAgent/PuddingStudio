using System.Security.Cryptography;
using System.Text.Json;

namespace PuddingMcpHub;

/// <summary>The message and task adapters share one operation identity per external peer.</summary>
public static class ExternalHubOperation
{
    public static string StableId(ExternalAgentBinding b, string operation) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { b.WorkspaceId, b.AgentId, operation })))[..32];
}
