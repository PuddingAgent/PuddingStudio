using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatformTests;

/// <summary>One file-backed database per test, including tests that reopen the store.</summary>
internal sealed class PlatformTestDatabase : IDisposable
{
    private readonly string _root;
    private readonly string _connectionString;

    public PlatformDbContextFactory Factory { get; }

    public PlatformTestDatabase(string suite)
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", suite, Guid.NewGuid().ToString("N"));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "platform.db"),
            DefaultTimeout = 10,
        }.ToString();
        Factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(_connectionString).Options);
    }

    public async Task InitializeAsync(Func<PlatformDbContext, Task> createSchema)
    {
        Directory.CreateDirectory(_root);
        await using var db = await Factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await createSchema(db);
    }

    public void Dispose()
    {
        // Other tests may still have a live store in a different pool.
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
