using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingHost.Secrets;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingSecretReferences;

namespace PuddingConfigTransfer;

// Use the product's protection and encryption implementations. No key initialization or schema creation.
internal sealed class InstanceVault : IDbContextFactory<PlatformDbContext>
{
    private readonly DbContextOptions<PlatformDbContext> _options;
    private readonly KeyVaultService _vault;

    internal InstanceVault(string root, bool writable)
    {
        var master = Path.Combine(root, "secrets", "keyvault.master");
        if (!File.Exists(master) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PUDDING_KEYVAULT_MASTER_KEY")))
            throw new InvalidDataException("Expected an initialized instance with file-backed KeyVault.");
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "databases", "pudding_platform.db"),
            Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        _options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection.ConnectionString).Options;
        var provider = new ProtectedFileMasterKeyProvider(master, SecretProtection.Create(SecretProtection.VaultPurpose));
        _vault = new KeyVaultService(this, new ConfigurationBuilder().Build(),
            NullLogger<KeyVaultService>.Instance, provider);
    }

    public PlatformDbContext CreateDbContext() => new(_options);

    internal async Task<string> ReadAsync(string name)
    {
        await using var db = CreateDbContext();
        var row = await db.KeyVaults.AsNoTracking().SingleAsync(k => k.Name == name);
        var value = await _vault.DecryptAsync(row.EncryptedValue);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Empty provider key.");
        return value;
    }

    // Keep creation and the file write callback in one transaction. Never overwrite an unrelated key.
    internal async Task SaveAsync(Dictionary<string, string> secrets, Action writeFiles)
    {
        await using var db = CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var (name, value) in secrets)
        {
            var row = await db.KeyVaults.SingleOrDefaultAsync(k => k.Name == name);
            if (row != null)
            {
                if (await _vault.DecryptAsync(row.EncryptedValue) != value)
                    throw new InvalidDataException("Destination key conflict. Existing key preserved.");
                continue;
            }
            db.KeyVaults.Add(new KeyVaultEntity
            {
                KeyVaultId = Guid.NewGuid().ToString("N"), Name = name, Category = "configuration",
                EncryptedValue = await _vault.EncryptAsync(value), CreatedAt = DateTime.UtcNow,
                Description = "PuddingStudio provider transfer"
            });
        }
        await db.SaveChangesAsync();
        writeFiles();
        await transaction.CommitAsync();
    }
}
