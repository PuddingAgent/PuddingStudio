namespace Pudding.TestCommon;

public static class RepoLayout
{
    public static string Root { get; } = FindRoot(AppContext.BaseDirectory);

    public static string FindRoot(string startDirectory)
    {
        for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PuddingAgentNetwork.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"PuddingAgentNetwork.slnx not found above {startDirectory}.");
    }
}
