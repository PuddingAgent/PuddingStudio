using System.Buffers.Binary;
using System.Text.Json;
using Pudding.Contracts.Computer;

namespace PuddingComputer.Connection;

// The transport is private redirected stdin/stdout. No identity, grant or driver parameters in argv.
public sealed record WindowStamp(long Handle, int Pid, long Started, uint Thread, PhysicalRect Bounds, uint Dpi);
public sealed record ControlRow(string Ref, string? Parent, string Role, string Name, string? Value,
    string? State, bool Focused, string[] Actions);
public sealed record ObservedControl(ControlRow Row, string? RuntimeId, string Fingerprint);
public sealed record WindowImageTarget(int Id, int X, int Y);
public sealed record WindowImagePoint(PhysicalRect Frame, PhysicalRect Client, int X, int Y, byte[] Anchor);
public sealed record WindowImageMap(PhysicalRect Frame, PhysicalRect Client, byte[] Anchors, WindowImageTarget[] Targets)
{
    public const int Tile = 48;
    public const int Digest = 32;

    public WindowImagePoint? Resolve(int? targetId, int? x, int? y)
    {
        if (targetId.HasValue)
        {
            if (x.HasValue || y.HasValue || targetId <= 0 || targetId > Targets.Length) return null;
            var target = Targets[targetId.Value - 1];
            if (target.Id != targetId) return null;
            x = target.X;
            y = target.Y;
        }
        if (x is not int px || y is not int py || px < 0 || py < 0 || px >= Frame.Width || py >= Frame.Height ||
            (long)Frame.Width * Frame.Height > 16_000_000 || !Inside(Client, (long)px + Frame.X, (long)py + Frame.Y))
            return null;
        var columns = (Frame.Width + Tile - 1) / Tile;
        if (Anchors.Length != columns * ((Frame.Height + Tile - 1) / Tile) * Digest) return null;
        var offset = (py / Tile * columns + px / Tile) * Digest;
        return new(Frame, Client, px, py, Anchors.AsSpan(offset, Digest).ToArray());
    }

    public static bool Inside(PhysicalRect rect, long x, long y) => x >= rect.X && y >= rect.Y &&
        x < (long)rect.X + rect.Width && y < (long)rect.Y + rect.Height;
}

public sealed record WorkerRequest(long Handle, ComputerScope Scope, WindowStamp? Approved,
    string? Action = null, string? Text = null, ObservedControl? Target = null, DateTimeOffset? Expires = null,
    bool Visual = false, WindowImagePoint? Point = null);
public sealed record WorkerReply(ComputerCompletion Completion, string? Error = null, WindowStamp? Window = null,
    ObservedControl[]? Controls = null, bool Incomplete = false, string? Availability = null,
    byte[]? Png = null, int Width = 0, int Height = 0, string? ImageError = null,
    WindowImageMap? Map = null, byte[]? Marked = null)
{
    public static WorkerReply Block(string error) => new(ComputerCompletion.Blocked, error);
}

public interface IComputerWorker
{
    Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation);
}

public static class WindowProtocol
{
    // Leave time for UIA/WGC after the user responds. The external watchdog
    // must not hide a consent timeout behind a broken-pipe error.
    public const int ConsentSeconds = 90;
    public const int OperationSeconds = 16;
    public const int FirstRequestSeconds = ConsentSeconds + OperationSeconds + 4;
    public const int WatchdogSeconds = FirstRequestSeconds + 5;
    public const int RequestLimit = 64 * 1024;
    public const int ReplyLimit = 16 * 1024 * 1024;

    public static async Task WriteAsync<T>(Stream stream, T message, int limit, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length > limit) throw new InvalidDataException("Frame too large");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int limit, CancellationToken ct)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size <= 0 || size > limit) throw new InvalidDataException("Invalid frame size");
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Empty worker result");
    }
}
