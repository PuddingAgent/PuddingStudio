using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingPlatform.Data.Dtos;
using Pudding.Ptc;

namespace PuddingPlatform.Services;

public sealed partial class WorkspaceAgentFileService
{
    private AgentToolCalling DescribeToolCalling(AgentInstanceManifest manifest)
    {
        bool managed = _executionConfig?.GetOptions().Ptc is not null;
        var mode = manifest.Runtime?.ToolMode ?? "native";
        return new(mode, !managed && mode == "ptc" ? manifest.Runtime?.PtcWorkspace : null, managed);
    }

    private RuntimeProfile? ResolveToolCalling(AgentInstanceManifest manifest, string workspaceId, string template,
        UpdateWorkspaceAgentRequest request)
    {
        if (request.ToolCalling is not { } selection) return manifest.Runtime;
        if (manifest.WorkspaceId != workspaceId || selection.Mode is not ("native" or "ptc" or "hybrid"))
            throw new ArgumentException("工具调用模式无效，请重新选择。");
        var runtime = manifest.Runtime ?? new RuntimeProfile();
        if (selection.Mode == "native")
            return runtime with { ToolMode = "native", PtcWorkspace = null };
        if (manifest.CliBinding is not null || request.CliModelId is not null)
            throw new ArgumentException("请先选择接口模型，或关闭编程式工具调用。");
        if (selection.Mode == "ptc" && (request.PreferredProviderId ?? manifest.PreferredProviderId) != "deepseek")
            throw new ArgumentException("仅 PTC 模式需要 DeepSeek 接口模型。请选择混合模式或切换模型。");

        // An operator policy, including a global disable, always wins over instance settings.
        if (_executionConfig?.GetOptions().Ptc is { } policy)
        {
            string templateId = template.StartsWith("global:", StringComparison.Ordinal) ? template[7..] : template;
            if (!policy.Enabled || policy.AllowedAgentIds?.Contains(manifest.AgentInstanceId) != true ||
                policy.AllowedTemplateIds?.Contains(templateId) != true)
                throw new ArgumentException("管理员尚未为此智能体开启编程式调用，请关闭开关或联系管理员。");
            return runtime with { ToolMode = selection.Mode, PtcWorkspace = null };
        }

        if (selection.Mode == "hybrid")
            return runtime with { ToolMode = "hybrid", PtcWorkspace = null };

        var grant = selection.Workspace;
        if (grant?.Directories is not { Length: >= 1 and <= 16 } directories ||
            grant.MaxParallelSubCalls is < 1 or > 4)
            throw new ArgumentException("请选取 1 到 16 个工作区内的相对目录（. 表示整个工作区），并将同时读取的文件数设为 1 到 4。");
        var seen = new List<string>();
        var root = _projectRoots?.ResolveProjectRoot(workspaceId) ?? _paths.WorkspaceRoot(workspaceId);
        foreach (var dir in directories)
        {
            if (!PtcSourceSnapshot.IsAllowedSourceDirectory(dir))
                throw new ArgumentException("请填写工作区内的相对目录（. 表示整个工作区），例如 src/lib。配置、敏感或构建目录不能共享。");
            if (seen.Any(x => x.Equals(dir, StringComparison.OrdinalIgnoreCase) || dir == "." || x == "." ||
                    x.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase) ||
                    dir.StartsWith(x + "/", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("请移除重复或彼此包含的源码目录。");
            seen.Add(dir);
            string current = root;
            foreach (string part in dir.Split('/'))
            {
                current = Path.Combine(current, part);
                if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("目录不存在或是链接，请选择当前工作区内的真实源码目录。");
            }
        }
        return runtime with { ToolMode = selection.Mode, PtcWorkspace = grant };
    }
}
