using System.Text.Json;

namespace PuddingAuthentication;

public sealed record PasskeyInfo(string CredentialId, string DisplayName, DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastUsedAtUtc);

internal sealed record SavedPasskey(PasskeyInfo Info, byte[] PublicKey, uint SignCount, Guid Aaguid, string RpId);

public sealed partial class UserMfaStore
{
    // 只缓存凭据到账号的索引。验证前重新读文件，验证后比较并更新同一个凭据。
    private readonly Lock _passkeyGate = new();
    private Dictionary<string, MfaAccount>? _owners;

    private Dictionary<string, MfaAccount> Owners()
    {
        if (_owners != null) return _owners;
        var owners = new Dictionary<string, MfaAccount>(StringComparer.Ordinal);
        if (Directory.Exists(_directory))
        {
            foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(path), Json)
                    ?? throw new InvalidDataException();
                foreach (var credential in state.Passkeys)
                    owners.Add(credential.Info.CredentialId, state.Owner);
            }
        }
        return _owners = owners;
    }

    internal (MfaAccount Owner, SavedPasskey Key)? FindPasskey(string id)
    {
        lock (_passkeyGate)
        {
            if (!Owners().TryGetValue(id, out var owner)) return null;
            lock (Gate(owner))
            {
                var item = Read(owner).Passkeys.Find(k => k.Info.CredentialId == id);
                return item == null ? null : (owner, item);
            }
        }
    }

    internal bool AddPasskey(MfaAccount owner, SavedPasskey credential)
    {
        lock (_passkeyGate)
        {
            var id = credential.Info.CredentialId;
            if (Owners().ContainsKey(id)) return false;
            lock (Gate(owner))
            {
                var state = Read(owner);
                if (state.Passkeys.Count >= 20) return false;
                state.Passkeys.Add(credential);
                Write(state);
                Owners().Add(id, owner);
                return true;
            }
        }
    }

    internal bool RecordAssertion(MfaAccount owner, SavedPasskey previous, uint counter)
    {
        lock (Gate(owner))
        {
            var state = Read(owner);
            int index = state.Passkeys.FindIndex(k => k.Info.CredentialId == previous.Info.CredentialId);
            if (index < 0) return false;
            var current = state.Passkeys[index];
            if (!current.PublicKey.AsSpan().SequenceEqual(previous.PublicKey) ||
                current.RpId != previous.RpId || current.Info.CreatedAtUtc != previous.Info.CreatedAtUtc ||
                ((counter != 0 || current.SignCount != 0) && counter <= current.SignCount))
                return false;
            state.Passkeys[index] = current with
            {
                SignCount = counter, Info = current.Info with { LastUsedAtUtc = clock.GetUtcNow() }
            };
            Write(state);
            return true;
        }
    }

    public bool RemovePasskey(MfaAccount owner, string id)
    {
        lock (_passkeyGate)
        {
            lock (Gate(owner))
            {
                var state = Read(owner);
                if (state.Passkeys.RemoveAll(k => k.Info.CredentialId == id) != 1) return false;
                Write(state);
                _owners?.Remove(id);
                return true;
            }
        }
    }
}
