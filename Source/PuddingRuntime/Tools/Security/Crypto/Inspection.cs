using System.Text;
using System.Text.Json;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

/// <summary>Shared local input boundary and wire-size limits for the two inspection tools.</summary>
internal static class Inspection
{
    internal const int TextLimit = 1024 * 1024;
    internal const int FileLimit = 64 * TextLimit;
    internal const int OutputLimit = 8192;

    internal static string LocalPath(string? path, ToolExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 ||
            IsRemote(path) || IsRemote(context.WorkingDirectory) ||
            !HostFileToolPaths.TryResolveInsideWorkspace(path, out var full, out _,
                executionWorkingDirectory: context.WorkingDirectory, isYoloMode: context.IsYoloMode))
            throw new UnauthorizedAccessException();

        // Check ancestors from the volume down before touching a possible junction target.
        var root = Path.GetPathRoot(full)!;
        if (IsRemote(full) || (OperatingSystem.IsWindows() &&
            (full.AsSpan(root.Length).Contains(':') || new DriveInfo(root).DriveType == DriveType.Network)))
            throw new UnauthorizedAccessException();
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new UnauthorizedAccessException();
        }
        return full;
    }

    internal static bool IsRemote(string? path) =>
        path is { Length: >= 2 } && (path[0] is '/' or '\\' && path[1] is '/' or '\\' ||
                                     path.Contains("://", StringComparison.Ordinal));

    internal static FileStream Open(string path)
    {
        var stream = File.OpenRead(path);
        try
        {
            if (!stream.CanSeek || stream.Length > FileLimit)
                throw new InvalidDataException("file_too_large");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static ToolExecutionResult Ok(object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        return Encoding.UTF8.GetByteCount(json) <= OutputLimit
            ? ToolExecutionResult.Ok(json)
            : Fail("", "result_too_large");
    }

    internal static ToolExecutionResult Fail(string action, string error, bool? available = null)
    {
        var json = JsonSerializer.Serialize(new { ok = false, action, error, available, truncated = false });
        return ToolExecutionResult.Fail(json) with { Output = json };
    }

    // Do not propagate reader exceptions, which can contain input, paths or process arguments.
    internal static ToolExecutionResult Error(string action, Exception ex) => Fail(action, ex switch
    {
        UnauthorizedAccessException => "access_denied",
        FileNotFoundException or DirectoryNotFoundException => "not_found",
        InvalidDataException { Message: "file_too_large" } => "file_too_large",
        BadImageFormatException => "invalid_assembly",
        IOException => "read_failed",
        System.Text.RegularExpressions.RegexMatchTimeoutException => "scan_timeout",
        _ => "invalid_input"
    });
}

/// <summary>Budget JSON after escaping. Leave room for the fixed-size envelope and counters.</summary>
internal sealed class InspectionRows<T>
{
    private int _remaining = Inspection.OutputLimit - 256;
    public List<T> Items { get; } = [];
    public bool Truncated { get; private set; }

    public bool Add(T item)
    {
        _remaining -= JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
        if (_remaining < 0)
        {
            Truncated = true;
            return false;
        }
        Items.Add(item);
        return true;
    }
}
