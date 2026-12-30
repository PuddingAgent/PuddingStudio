using System.Globalization;
using System.Runtime.InteropServices;

namespace PuddingNode.Agent;

/// <summary>One delegated cgroup v2 leaf per launcher, entered before the start byte.</summary>
internal sealed class LinuxScope : IDisposable
{
    private readonly string _directory;
    private LinuxScope(string directory) => _directory = directory;

    internal static LinuxScope? TryAttach(int pid)
    {
        string? created = null;
        try
        {
            string? group = File.ReadLines("/proc/self/cgroup").FirstOrDefault(s => s.StartsWith("0::/"));
            if (group == null || group.Split('/').Contains("..")) return null;
            var root = Path.Combine("/sys/fs/cgroup", group[4..].TrimStart('/'));
            var leaf = Path.Combine(root, "pudding-" + Guid.NewGuid().ToString("N"));
            if (mkdir(leaf, 0x1c0) != 0) return null;
            created = leaf;
            if (!File.Exists(Path.Combine(leaf, "cgroup.kill"))) throw new IOException();
            File.WriteAllText(Path.Combine(leaf, "cgroup.procs"), pid.ToString(CultureInfo.InvariantCulture));
            return new LinuxScope(leaf);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (created != null) RemoveEmpty(created);
            return null; // No delegation. The per-operation subreaper is still mandatory.
        }
    }

    public void Dispose()
    {
        try { File.WriteAllText(Path.Combine(_directory, "cgroup.kill"), "1"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        RemoveEmpty(_directory);
    }

    private static void RemoveEmpty(string path)
    {
        try { Directory.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Only the isolated launcher calls waitpid(-1), after its target exited.
    // Adopted children include descendants in other process groups and sessions.
    internal static void ReapAdopted()
    {
        // Bound cleanup on hosts lacking /proc task children support. The parent also
        // owns the cgroup kill switch and the process group.
        long deadline = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < deadline)
        {
            var pid = waitpid(-1, out _, 1); // WNOHANG
            if (pid > 0) continue;
            if (pid < 0)
            {
                if (Marshal.GetLastPInvokeError() == 4) continue; // EINTR
                return;
            }
            foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
            {
                try
                {
                    foreach (string child in File.ReadAllText(Path.Combine(task, "children")).Split(' '))
                        if (int.TryParse(child, out int id) && id > 0 && waitpid(id, out _, 1) == 0)
                            kill(id, 9);
                }
                catch (IOException) { } // short-lived runtime thread
            }
            Thread.Sleep(5);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir(string path, int mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);
}
