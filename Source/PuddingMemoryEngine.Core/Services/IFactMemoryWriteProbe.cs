namespace PuddingMemoryEngine.Services;

public interface IFactMemoryWriteProbe
{
    Task<FactMemoryWriteHealth> CaptureAsync(
        bool writeEnabled, DateTimeOffset now, int staleDays = 7, CancellationToken ct = default);
}
