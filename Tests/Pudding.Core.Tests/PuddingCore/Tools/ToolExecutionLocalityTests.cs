namespace PuddingCoreTests.Tools;

[TestClass]
public sealed class ToolExecutionLocalityTests
{
    [TestMethod]
    [DataRow("file_read", ToolExecutionLocality.WorkspaceNode)]
    [DataRow("read_file", ToolExecutionLocality.WorkspaceNode)]
    [DataRow("write_file", ToolExecutionLocality.WorkspaceNode)]
    [DataRow("edit_file", ToolExecutionLocality.WorkspaceNode)]
    [DataRow("run_command", ToolExecutionLocality.WorkspaceNode)]
    [DataRow("agent_skill", ToolExecutionLocality.ControlPlaneOnly)]
    [DataRow("run_code", ToolExecutionLocality.ControlPlaneOnly)]
    [DataRow("screen_capture", ToolExecutionLocality.CapabilitySideRoute)]
    public void HostExportsRetainBuiltInLocationRegardlessOfCategory(string id, ToolExecutionLocality expected)
    {
        var tool = new ToolDescriptor { ToolId = id, Name = id, Description = id };
        Assert.AreEqual(expected, ToolExecutionLocalityMap.Resolve(tool));
        Assert.AreEqual(expected, ToolExecutionLocalityMap.Resolve(tool with
        {
            SourceKind = "Plugin", IsHostExport = true, Category = ToolCategory.FileSystem,
            Safety = ToolSafetyFlags.RequiresShell
        }));
    }

    [TestMethod]
    public void DynamicProvidersCannotSelectWorkspaceByImitatingHostIds()
    {
        var tool = new ToolDescriptor { ToolId = "shell", Name = "shell", Description = "", SourceId = "pudding.shell" };
        foreach (var kind in new[] { "Plugin", "MCP", "Mcp" })
            Assert.AreEqual(ToolExecutionLocality.ControlPlaneOnly,
                ToolExecutionLocalityMap.Resolve(tool with { SourceKind = kind }));
        Assert.IsNull(ToolExecutionLocalityMap.Resolve(tool with { SourceKind = "unknown" }));
        Assert.IsNull(ToolExecutionLocalityMap.Resolve(tool with { ToolId = "git_future_tool" }));
        Assert.IsNull(ToolExecutionLocalityMap.Resolve(tool with
            { ToolId = "new_tool", SourceKind = "Plugin", IsHostExport = true }));
    }
}
