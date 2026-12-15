using System.Security.Cryptography;
using PuddingCode.Abstractions;
using PuddingSecretReferences;

namespace PuddingHost.Secrets;

/// <summary>
/// 只管理 KeyVault 主密钥文件，密文格式由注入的保护器决定。
///
/// <para>只有文件不存在才返回 null。已有文件损坏必须拒绝启动，避免生成新密钥覆盖恢复证据。</para>
/// </summary>
public sealed class ProtectedFileMasterKeyProvider : IMasterKeyProvider
{
    /// <summary>主密钥固定长度，与 KeyVaultService 的 AES-256 一致。</summary>
    public const int MasterKeySizeBytes = 32;

    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly Action<string>? _warn;

    /// <param name="path">封装后的主密钥文件路径。</param>
    /// <param name="protector">当前平台的主密钥保护器。</param>
    /// <param name="warn">告警回调；测试里可以收集它。</param>
    public ProtectedFileMasterKeyProvider(
        string path,
        ISecretProtector protector,
        Action<string>? warn = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(protector);
        _path = Path.GetFullPath(path);
        _protector = protector;
        _warn = warn;
    }

    /// <summary>主密钥文件路径（绝对）。</summary>
    public string FilePath => _path;

    /// <inheritdoc />
    public byte[]? TryResolve()
    {
        if (!File.Exists(_path))
            return null;

        try
        {
            var envelope = File.ReadAllBytes(_path);
            var key = _protector.Unprotect(envelope);
            if (key.Length == MasterKeySizeBytes)
                return key;

            _warn?.Invoke(
                $"[KeyVault] master key file has {key.Length} bytes, expected {MasterKeySizeBytes}.");
            throw new InvalidOperationException("Persisted KeyVault master key has an invalid length. Restore the original protected key file.");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke(
                $"[KeyVault] master key file could not be read ({ex.GetType().Name}); existing secrets will be unreadable.");
            throw new InvalidOperationException("Persisted KeyVault master key cannot be decrypted. Restore the original service identity and key.");
        }
    }

    /// <inheritdoc />
    public void Persist(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != MasterKeySizeBytes)
        {
            throw new ArgumentException(
                $"master key must be {MasterKeySizeBytes} bytes, got {masterKey.Length}",
                nameof(masterKey));
        }

        var envelope = _protector.Protect(masterKey);
        if (envelope.Length == 0)
            throw new InvalidOperationException("master key protector returned an empty payload");

        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            System.IO.Directory.CreateDirectory(directory);

        // 原子写：先临时文件再替换，避免崩溃留下半个主密钥（那等于全部密钥失联）。
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, envelope);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
