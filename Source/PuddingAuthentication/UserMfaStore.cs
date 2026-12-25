using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PuddingAuthentication;

public sealed record MfaAccount(string UserId, int Id, long CreatedUtcTicks);
public sealed record TotpSetup(string OtpAuthUri, string ManualKey);
public sealed record SecuritySummary(bool TotpEnabled, int RecoveryCodesRemaining, PasskeyInfo[] Passkeys);

/// <summary>每个 DataRoot 一个实例，宿主独占目录租约。单用户读、验证与原子替换在同一把锁内。</summary>
public sealed partial class UserMfaStore(
    string dataRoot, string jwtKey, Func<string, string> hash,
    Func<string, string, bool> verifyHash, TimeProvider clock)
{
    private readonly string _directory = Path.Combine(dataRoot, "auth", "mfa");
    private readonly Lock[] _locks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();
    private readonly byte[] _key = HKDF.DeriveKey(HashAlgorithmName.SHA256,
        Encoding.UTF8.GetBytes(jwtKey), 32, info: "PuddingStudio/auth/mfa/totp/v1"u8.ToArray());
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class State
    {
        public required int Version { get; init; }
        public required MfaAccount Owner { get; init; }
        public required string? EncryptedSecret { get; set; }
        public string? PendingEncryptedSecret { get; set; }
        public DateTimeOffset? PendingUntilUtc { get; set; }
        public DateTimeOffset? EnrolledAtUtc { get; set; }
        public long? LastAcceptedTimeStep { get; set; }
        public List<SavedPasskey> Passkeys { get; set; } = [];
        public List<string> RecoveryCodeHashes { get; set; } = [];
    }

    private Lock Gate(MfaAccount account) => _locks[account.UserId.GetHashCode(StringComparison.Ordinal) & 63];

    private string StatePath(MfaAccount account)
    {
        // 非标准 slug 包括 Windows 设备名、大小写冲突和路径分隔符，统一映射到独立文件名。
        var id = account.UserId;
        var safe = id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterLower(c) ||
            char.IsAsciiDigit(c) || c is '-' or '_') && !id.StartsWith("com") && !id.StartsWith("lpt")
            && id is not ("con" or "prn" or "aux" or "nul");
        return Path.Combine(_directory, (safe ? id : "~" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(id)))) + ".json");
    }

    private State Read(MfaAccount account)
    {
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(StatePath(account)), Json);
            if (state is not { Version: 1 } || state.Owner.UserId != account.UserId ||
                (state.EncryptedSecret != null) != (state.EnrolledAtUtc != null))
                throw new InvalidDataException("Invalid account security state.");
            // 删除后复用相同用户名时，旧凭据不得转移到新账号。
            if (state.Owner == account) return state;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return new State { Version = 1, Owner = account, EncryptedSecret = null };
    }

    private void Write(State state)
    {
        Directory.CreateDirectory(_directory);
        var path = StatePath(state.Owner);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(state, Json));
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public SecuritySummary Describe(MfaAccount account)
    {
        lock (Gate(account))
        {
            var state = Read(account);
            return new(state.EncryptedSecret != null, state.RecoveryCodeHashes.Count,
                state.Passkeys.Select(k => k.Info).ToArray());
        }
    }

    public TotpSetup? Begin(MfaAccount account)
    {
        lock (Gate(account))
        {
            var state = Read(account);
            if (state.EncryptedSecret != null) return null;
            var secret = TotpAlgorithm.GenerateSecret();
            var manual = TotpAlgorithm.Base32(secret);
            state.PendingEncryptedSecret = Encrypt(account, secret);
            state.PendingUntilUtc = clock.GetUtcNow().AddMinutes(10);
            Write(state);
            return new(TotpAlgorithm.BuildOtpAuthUri("PuddingStudio", account.UserId, manual), manual);
        }
    }

    public string[]? Confirm(MfaAccount account, string code)
    {
        lock (Gate(account))
        {
            var state = Read(account);
            var now = clock.GetUtcNow();
            if (state.EncryptedSecret != null || state.PendingEncryptedSecret == null ||
                !(state.PendingUntilUtc > now) ||
                !TotpAlgorithm.Verify(Decrypt(account, state.PendingEncryptedSecret), code, now, null, out var step))
                return null;

            state.EncryptedSecret = state.PendingEncryptedSecret;
            state.PendingEncryptedSecret = null;
            state.PendingUntilUtc = null;
            state.EnrolledAtUtc = now;
            state.LastAcceptedTimeStep = step;
            var codes = new HashSet<string>(StringComparer.Ordinal);
            while (codes.Count < 8)
                codes.Add(TotpAlgorithm.Base32(RandomNumberGenerator.GetBytes(5)).Insert(4, "-"));
            state.RecoveryCodeHashes = codes.Select(hash).ToList();
            Write(state);
            return codes.ToArray();
        }
    }

    public bool Verify(MfaAccount account, string code, bool recovery, bool disable = false)
    {
        lock (Gate(account))
        {
            var state = Read(account);
            if (state.EncryptedSecret == null) return false;
            if (recovery)
            {
                if (code is not { Length: 9 } || code[4] != '-') return false;
                var normalized = code.ToUpperInvariant();
                int index = state.RecoveryCodeHashes.FindIndex(h => verifyHash(normalized, h));
                if (index < 0) return false;
                state.RecoveryCodeHashes.RemoveAt(index);
            }
            else
            {
                if (!TotpAlgorithm.Verify(Decrypt(account, state.EncryptedSecret), code,
                    clock.GetUtcNow(), state.LastAcceptedTimeStep, out var step)) return false;
                state.LastAcceptedTimeStep = step;
            }
            if (disable)
            {
                state.EncryptedSecret = null;
                state.EnrolledAtUtc = null;
                state.LastAcceptedTimeStep = null;
                state.RecoveryCodeHashes.Clear();
            }
            Write(state);
            return true;
        }
    }

    private string Encrypt(MfaAccount account, byte[] secret)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[secret.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, tag.Length);
        aes.Encrypt(nonce, secret, cipher, tag, JsonSerializer.SerializeToUtf8Bytes(account));
        return $"v1:{Convert.ToBase64String(nonce)}:{Convert.ToBase64String(cipher)}:{Convert.ToBase64String(tag)}";
    }

    private byte[] Decrypt(MfaAccount account, string value)
    {
        var parts = value.Split(':');
        if (parts.Length != 4 || parts[0] != "v1") throw new InvalidDataException();
        var secret = new byte[20];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(Convert.FromBase64String(parts[1]), Convert.FromBase64String(parts[2]),
            Convert.FromBase64String(parts[3]), secret, JsonSerializer.SerializeToUtf8Bytes(account));
        return secret;
    }
}
