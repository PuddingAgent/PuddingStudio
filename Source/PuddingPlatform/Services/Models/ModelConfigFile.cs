using System.Text.Json;
using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Models;

/// <summary>Owned by a singleton. Serialize initialization and read-modify-write across requests.</summary>
internal sealed class ModelConfigFile<T>(string path, Func<T> seed, Action<T> validate) where T : class
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public Task<T> ReadAsync(CancellationToken ct) => AccessAsync(null, ct);

    public async Task<T> AccessAsync(Action<T>? edit, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var missing = !File.Exists(path);
            var config = missing ? seed() :
                await AtomicFileWriter.ReadJsonAsync<T>(path, Json, ct) ?? throw new InvalidDataException();
            validate(config);
            if (edit != null)
            {
                edit(config);
                validate(config);
            }
            if (missing || edit != null)
                await AtomicFileWriter.WriteJsonAsync(path, config, Json, ct);
            return config;
        }
        finally { gate.Release(); }
    }
}

public sealed class ModelConfigConflictException : Exception;
