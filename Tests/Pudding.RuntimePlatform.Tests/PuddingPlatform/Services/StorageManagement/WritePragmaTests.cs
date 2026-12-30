using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Data;
using PuddingPlatform.Data;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
public sealed class WritePragmaTests
{
    [TestMethod]
    public async Task BothFactories_ReapplyPragmasOnSyncAndAsyncOpen()
    {
        var services = new ServiceCollection();
        services.AddMemoryDatabases("Data Source=:memory:;Pooling=False");
        await using var provider = services.BuildServiceProvider();
        await CheckFactoryAsync<MemoryDbContext>(provider);
        await CheckFactoryAsync<MemoryLibraryDbContext>(provider);
    }

    private static async Task CheckFactoryAsync<T>(IServiceProvider provider) where T : DbContext
    {
        await using var db = provider.GetRequiredService<IDbContextFactory<T>>().CreateDbContext();
        db.Database.OpenConnection();
        Check(db.Database.GetDbConnection(), 30000);
        db.Database.CloseConnection();
        await db.Database.OpenConnectionAsync();
        Check(db.Database.GetDbConnection(), 30000);
    }

    [TestMethod]
    public async Task CleanupWriter_UsesShortWaitAndNormalSync()
    {
        var path = Path.GetTempFileName();
        try
        {
            await using var connection = await StorageCleanupExecutor.OpenReadWriteConnectionAsync(path, default);
            Check(connection, 2000);
        }
        finally { File.Delete(path); }
    }

    private static void Check(DbConnection connection, int timeout)
    {
        using var command = connection.CreateCommand();
        long Read(string name)
        {
            command.CommandText = $"PRAGMA {name}";
            return Convert.ToInt64(command.ExecuteScalar());
        }
        Assert.AreEqual(1L, Read("synchronous"));
        Assert.AreEqual(2L, Read("temp_store"));
        Assert.AreEqual((long)timeout, Read("busy_timeout"));
        if (timeout == 30000)
        {
            Assert.AreEqual(4000L, Read("wal_autocheckpoint"));
            Assert.AreEqual(-16384L, Read("cache_size"));
        }
    }
}
