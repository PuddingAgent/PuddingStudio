namespace PuddingGit;

/// <summary>Same create-exclusive file protocol as Tools/Dev/worktree.py. Never break a stale lock.</summary>
public sealed class GitLifecycleLock : IDisposable
{
    private static readonly Dictionary<string, Gate> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private sealed class Gate
    {
        public readonly SemaphoreSlim Mutex = new(1, 1);
        public int Users;
    }

    private readonly string _path;
    private readonly Gate _gate;
    private FileStream? _stream;

    private GitLifecycleLock(string path, Gate gate, FileStream stream) => (_path, _gate, _stream) = (path, gate, stream);

    public static async Task<GitLifecycleLock> AcquireAsync(GitRepository repository, CancellationToken ct = default)
    {
        string common = Path.Combine(repository.Project, ".git");
        string path = Path.Combine(common, "pudding-lifecycle.lock");
        Gate gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(path, out gate!)) Gates[path] = gate = new();
            gate.Users++;
        }
        bool entered = false;
        try
        {
            entered = await gate.Mutex.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (!entered || GitRepository.Linked(common)) throw new GitWriteException("repo_busy_locked");
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return new(path, gate, file);
        }
        catch (Exception ex)
        {
            Release(path, gate, entered);
            if (ex is GitWriteException or OperationCanceledException) throw;
            throw new GitWriteException("repo_busy_locked");
        }
    }

    private static void Release(string path, Gate gate, bool entered)
    {
        if (entered) gate.Mutex.Release();
        lock (Gates)
        {
            if (--gate.Users == 0)
            {
                Gates.Remove(path);
                gate.Mutex.Dispose();
            }
        }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream == null) return;
        try
        {
            stream.Dispose();
            File.Delete(_path);
        }
        finally { Release(_path, _gate, true); }
    }
}
