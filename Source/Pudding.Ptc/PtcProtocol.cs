using System.Buffers.Binary;
using System.Text.Json;

namespace Pudding.Ptc;

internal interface IPtcWire : IDisposable
{
    Task<JsonElement> ReadAsync(CancellationToken ct);
    Task WriteAsync(object message, CancellationToken ct);
    void Stop();
}

internal static class PtcProtocol
{
    internal const int MaxFrame = 512 * 1024;
    internal const int Version = 2;

    internal static PtcProgramFault? ReadFinish(JsonElement frame)
    {
        if (!frame.TryGetProperty("ok", out var ok)) throw new InvalidDataException();
        if (ok.ValueKind == JsonValueKind.True)
        {
            Require(frame, "type", "ok");
            return null;
        }
        Require(frame, "type", "ok", "fault");
        var fault = Text(frame, "fault");
        if (ok.ValueKind != JsonValueKind.False || !Enum.IsDefined(typeof(PtcProgramFault), fault))
            throw new InvalidDataException();
        return Enum.Parse<PtcProgramFault>(fault);
    }

    internal static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 2 or > MaxFrame) throw new InvalidDataException();
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        return doc.RootElement.Clone();
    }

    internal static async Task WriteAsync(Stream stream, object message, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length > MaxFrame) throw new InvalidDataException();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static void Require(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Count() != names.Length ||
            !names.All(name => obj.TryGetProperty(name, out _))) throw new InvalidDataException();
    }

    internal static string Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidDataException();
}
