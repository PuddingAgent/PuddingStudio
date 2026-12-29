using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingExecution.Contracts;

namespace PuddingNode.Agent;

internal sealed class NodeConfig
{
    public required Uri Endpoint { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter<TransportMode>))]
    public TransportMode TransportMode { get; init; } = TransportMode.Tls;
    public byte[]? RootCertificate { get; init; }
    public byte[]? NodeToken { get; set; }
    public byte[]? Certificate { get; set; }
    public byte[]? PrivateKey { get; set; }

    public void Validate()
    {
        var plain = TransportMode == TransportMode.Plain;
        if (!Enum.IsDefined(TransportMode) || !Endpoint.IsAbsoluteUri ||
            Endpoint.Scheme != (plain ? "http" : "https") ||
            Endpoint.UserInfo != "" || Endpoint.Query != "" || Endpoint.Fragment != "" ||
            Endpoint.AbsolutePath != "/" || (plain && RootCertificate != null))
            throw new ArgumentException("Invalid endpoint for transport");
    }
}

internal sealed class NodeHome : IDisposable
{
    private readonly FileStream _lock;
    private readonly Lock _logLock = new();
    private readonly string _config;
    public string Root { get; }
    public string ServiceName { get; }
    public bool Enrolled => File.Exists(_config);

    public NodeHome(string? path)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path ?? SelectDirectory()));
        if (Root == Path.GetPathRoot(Root)) throw new ArgumentException("Choose an instance directory");
        var identity = OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root;
        ServiceName = "pudding-noded-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        var dir = Directory.CreateDirectory(Root);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
        _config = Path.Combine(Root, "node.json");
        _lock = new FileStream(Path.Combine(Root, "node.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static string SelectDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<(long Free, string Dir)>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                var dir = Path.Combine(drive.RootDirectory.FullName, ".pudding-noded-" + Environment.UserName);
                if (Directory.Exists(dir) && new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                candidates.Add((drive.AvailableFreeSpace, dir));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (var candidate in candidates.OrderByDescending(c => c.Free))
        {
            try
            {
                Directory.CreateDirectory(candidate.Dir);
                using var probe = new FileStream(Path.Combine(candidate.Dir, Path.GetRandomFileName()),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return candidate.Dir;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return Path.Combine(home, ".pudding-noded");
    }

    public NodeConfig Load() => JsonSerializer.Deserialize<NodeConfig>(File.ReadAllBytes(_config))
        ?? throw new InvalidDataException();

    public void Save(NodeConfig config)
    {
        var temp = _config + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = CreatePrivate(temp))
            {
                JsonSerializer.Serialize(stream, config);
                stream.Flush(true);
            }
            File.Move(temp, _config, true);
        }
        finally { File.Delete(temp); }
    }

    private static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions
            {
                Access = FileAccess.Write, Mode = FileMode.CreateNew,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        using var current = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(current.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl);
    }

    public void Log(string message)
    {
        lock (_logLock)
        {
            string path = Path.Combine(Root, ServiceName + ".log");
            if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024) File.Move(path, path + ".1", true);
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {message}\n");
        }
    }

    public void Dispose() => _lock.Dispose();
}
