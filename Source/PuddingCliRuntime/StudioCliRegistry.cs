using System.Text.Json;

namespace PuddingCliRuntime;

/// <summary>Administrator-owned launch settings. Existing single-agent entries use their original agent ID as installation ID.</summary>
public sealed record StudioCliInstallation(string WorkspaceId, string? AgentId, string ActorId, string Driver,
    string? Executable = null, string? Node = null, bool DesktopAccount = false, string[]? Tools = null,
    string? InstallationId = null, string? DisplayName = null)
{
    public string Id => InstallationId ?? AgentId ?? throw new InvalidDataException("Missing CLI installation ID.");

    // Keep accepted turns executable across upgrades. Display labels and vendor account secrets are not execution policy.
    public string Revision => ExternalToolRuntimeBridge.Key(InstallationId is null
        ? JsonSerializer.Serialize(new { WorkspaceId, AgentId, ActorId, Driver, Executable, Node, DesktopAccount, Tools })
        : JsonSerializer.Serialize(new { WorkspaceId, InstallationId, ActorId, Driver, Executable, Node, DesktopAccount, Tools }));
}

public sealed class StudioCliRegistry(string file)
{
    public IReadOnlyList<StudioCliInstallation> List(string workspace, string actor) =>
        Read(workspace).Where(i => i.ActorId == actor && !string.IsNullOrWhiteSpace(actor)).Select(Validate).ToArray();

    public StudioCliInstallation Require(string workspace, string? actor, string id) =>
        Authorize(Read(workspace).SingleOrDefault(i => i.Id == id), actor);

    public StudioCliInstallation? FindDirect(string workspace, string? actor, string agent)
    {
        var install = Read(workspace).SingleOrDefault(i => i.AgentId == agent);
        return install is null ? null : Authorize(install, actor);
    }

    private IEnumerable<StudioCliInstallation> Read(string workspace)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entries = JsonSerializer.Deserialize<StudioCliInstallation[]>(stream, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid CLI installation list.");
            return entries.Where(i => i.WorkspaceId == workspace);
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static StudioCliInstallation Authorize(StudioCliInstallation? install, string? actor) =>
        install is null || string.IsNullOrWhiteSpace(actor) || install.ActorId != actor
            ? throw new UnauthorizedAccessException("当前账号无权绑定此 CLI 安装。")
            : Validate(install);

    private static StudioCliInstallation Validate(StudioCliInstallation install)
    {
        if (string.IsNullOrWhiteSpace(install.Id) || install.Driver is not ("codex" or "dsh" or "antigravity") ||
            install.Driver == "codex" && install.Executable == null ||
            (install.Tools ?? []).Any(t => install.Driver != "codex" || t is not ("studio_turn_context" or "studio_save_note")) ||
            new[] { install.Node, install.Executable }.Any(p => p != null && !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("Invalid CLI installation configuration.");
        return install;
    }
}
