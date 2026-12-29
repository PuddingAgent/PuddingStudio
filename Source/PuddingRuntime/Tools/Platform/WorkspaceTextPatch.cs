namespace PuddingRuntime.Services.Tools;

/// <summary>Use the same diff parser for a single remote file without resolving a local path.</summary>
public static class WorkspaceTextPatch
{
    public static (string Path, Func<string, string> Apply) Prepare(string patch)
    {
        var parsed = UnifiedDiffParser.Parse(patch);
        if (!parsed.Success || parsed.Files.Count != 1)
            throw new ArgumentException(parsed.Error ?? "远程补丁一次只能修改一个文件。");
        var file = parsed.Files.Single();
        return (file.Path, text =>
        {
            var result = UnifiedDiffApplier.Apply(text, file);
            return result.Success ? result.Content! : throw new ArgumentException(result.Error);
        });
    }
}
