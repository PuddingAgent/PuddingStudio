using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Data;

/// <summary>
/// Creates independent PlatformDbContext instances from immutable singleton
/// options. Singleton services depend on the factory; HTTP/application scopes
/// receive a scoped context created by the same factory.
/// </summary>
public sealed class PlatformDbContextFactory(
    DbContextOptions<PlatformDbContext> options, IOutboxCommitSignal? signal = null)
    : IDbContextFactory<PlatformDbContext>
{
    private readonly DbContextOptions<PlatformDbContext> _options = signal == null ? options :
        new DbContextOptionsBuilder<PlatformDbContext>(options).AddInterceptors(new OutboxCommitInterceptor(signal)).Options;

    public PlatformDbContext CreateDbContext() => new(_options);

    public Task<PlatformDbContext> CreateDbContextAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult(CreateDbContext());
}
