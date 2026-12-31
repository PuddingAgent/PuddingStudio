using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Tasks;

// Desktop owns a single Core per data root. Rename publishes either the whole new file or the old one.
internal static class ProjectProfileStore
{
    internal sealed record Saved(ProjectProfile Profile, string? RootId);
    private static readonly object Sync = new();
    private static string Location(PuddingDataPaths paths, string workspace) =>
        Path.Combine(paths.ConfigRoot, "project-context", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace))) + ".json");

    internal static Saved Read(PuddingDataPaths? paths, string workspace)
    {
        if (paths is null) return new(new(), null);
        var file = Location(paths, workspace);
        lock (Sync)
        {
            if (!File.Exists(file)) return new(new(), null);
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(file));
            if (saved?.Profile is null || !ProjectContextPolicy.Valid(saved.Profile)) throw new InvalidDataException();
            return saved;
        }
    }

    internal static string Resident(PuddingDataPaths? paths, string workspace)
    {
        try { return ProjectContextPolicy.Resident(Read(paths, workspace).Profile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return ""; }
    }

    internal static Saved? Save(PuddingDataPaths paths, string workspace, ProjectProfile input, string? rootId)
    {
        if (!ProjectContextPolicy.Valid(input)) throw new ArgumentException(nameof(input));
        lock (Sync)
        {
            if (Read(paths, workspace).Profile.Version != input.Version) return null;
            var file = Location(paths, workspace);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + "." + Guid.NewGuid().ToString("N");
            var saved = new Saved(input with { Version = checked(input.Version + 1) }, rootId);
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(saved));
                File.Move(temporary, file, true);
                return saved;
            }
            finally { File.Delete(temporary); }
        }
    }
}
