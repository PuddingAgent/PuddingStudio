using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingCliRuntime;

/// <summary>Administrator-owned launch settings. Existing single-agent entries use their original agent ID as installation ID.</summary>
public sealed record StudioCliInstallation(string WorkspaceId, string? AgentId, string ActorId, string Driver,
    string? Executable = null, string? Node = null, bool DesktopAccount = false, string[]? Tools = null,
    string? InstallationId = null, string? DisplayName = null)
{
    [JsonIgnore] public string Id => InstallationId ?? AgentId ?? throw new InvalidDataException("Missing CLI installation ID.");

    // Keep accepted turns executable across upgrades. Display labels and vendor account secrets are not execution policy.
    [JsonIgnore] public string Revision => ExternalToolRuntimeBridge.Key(InstallationId is null
        ? JsonSerializer.Serialize(new { WorkspaceId, AgentId, ActorId, Driver, Executable, Node, DesktopAccount, Tools })
        : JsonSerializer.Serialize(new { WorkspaceId, InstallationId, ActorId, Driver, Executable, Node, DesktopAccount, Tools }));
}

public sealed class StudioCliRegistry(string file)
{
    public IReadOnlyList<StudioCliInstallation> List(string workspace, string actor) =>
        string.IsNullOrWhiteSpace(actor) ? [] : Read(workspace).Where(i => i.ActorId == actor)
            .Concat(LocalGrants(workspace, actor)).Select(Validate).ToArray();

    public StudioCliInstallation Require(string workspace, string? actor, string id) =>
        Authorize(string.IsNullOrWhiteSpace(actor) ? null : List(workspace, actor).SingleOrDefault(i => i.Id == id), actor);

    private string GrantDirectory(string workspace, string actor) => Path.Combine(Path.GetDirectoryName(file)!,
        "studio-cli-grants", ExternalToolRuntimeBridge.Key(workspace), ExternalToolRuntimeBridge.Key(actor));

    private IEnumerable<StudioCliInstallation> LocalGrants(string workspace, string actor)
    {
        var dir = GrantDirectory(workspace, actor);
        if (!Directory.Exists(dir)) yield break;
        foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var install = JsonSerializer.Deserialize<StudioCliInstallation>(stream, JsonSerializerOptions.Web);
            if (install?.ActorId != actor || install.WorkspaceId != workspace) throw new InvalidDataException("Invalid local CLI grant.");
            yield return install;
        }
    }

    public (StudioCliInstallation Installation, Action? Undo) Enable(string workspace, string actor, LocalCliTool tool)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(actor)) throw new UnauthorizedAccessException();
        var existing = List(workspace, actor).FirstOrDefault(i => i.Driver == tool.Driver);
        if (existing != null) return (existing, null);
        if (!tool.Supported || tool.Executable == null || !File.Exists(tool.Executable))
            throw new InvalidOperationException("工具当前不可用，请重新扫描。");
        var id = "local-" + ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(new[] { workspace, actor, tool.Driver }));
        var install = Validate(new(workspace, null, actor, tool.Driver, tool.Executable,
            DesktopAccount: tool.Driver == "dsh", InstallationId: id, DisplayName: tool.Name));
        var dir = Directory.CreateDirectory(GrantDirectory(workspace, actor)).FullName;
        var path = Path.Combine(dir, id + ".json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(install, JsonSerializerOptions.Web));
            try { File.Move(temp, path); }
            catch (IOException) when (File.Exists(path)) { return (Require(workspace, actor, id), null); }
            return (install, () => File.Delete(path));
        }
        finally { File.Delete(temp); }
    }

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
        return install.Driver == "codex"
            ? install with { Executable = LocalCliDiscovery.ResolveCodexPackage(install.Executable!) }
            : install;
    }
}
