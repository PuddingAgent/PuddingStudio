using System.Security.Cryptography;
using PuddingAgentRuntimeBridge;

namespace PuddingCliRuntime;

/// <summary>Only verified, read-only copies leave the host. The workspace originals never change.</summary>
internal sealed class CliImageStaging : IDisposable
{
    private readonly string directory;
    private readonly List<CliImageInput> files = [];
    public IReadOnlyList<CliImageInput> Images => files;

    private CliImageStaging(string stateDirectory, string operation)
    {
        var root = Directory.CreateDirectory(Path.Combine(stateDirectory, ".attachments"));
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        directory = Directory.CreateDirectory(Path.Combine(root.FullName,
            ExternalToolRuntimeBridge.Key(operation)[..16] + "-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    public static async Task<CliImageStaging> CreateAsync(string stateDirectory, string operation,
        IReadOnlyList<CliImageInput> images, CancellationToken ct)
    {
        if (images.Count > CliImagePolicy.MaxImages) throw new InvalidDataException();
        var staged = new CliImageStaging(stateDirectory, operation);
        try
        {
            long total = 0;
            foreach (var image in images)
            {
                if (!Path.IsPathFullyQualified(image.Path) || !CliImagePolicy.Allows(image.MimeType))
                    throw new InvalidDataException();
                await using var source = File.OpenRead(image.Path);
                if (source.Length is <= 0 or > CliImagePolicy.MaxImageBytes ||
                    (total += source.Length) > CliImagePolicy.MaxTurnBytes) throw new InvalidDataException();
                var bytes = new byte[(int)source.Length];
                await source.ReadExactlyAsync(bytes, ct);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                var path = Path.Combine(staged.directory, $"{staged.files.Count}.{image.MimeType[6..]}");
                staged.files.Add(image with { Path = path });
                await File.WriteAllBytesAsync(path, bytes, ct);
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var image in files)
        {
            if (!File.Exists(image.Path)) continue;
            File.SetAttributes(image.Path, FileAttributes.Normal);
            File.Delete(image.Path);
        }
        Directory.Delete(directory);
    }
}
