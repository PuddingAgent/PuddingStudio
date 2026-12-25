using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;

namespace PuddingAuthentication;

public sealed record PasskeyOptions(string ChallengeId, JsonElement PublicKey);

/// <summary>域名来自受信配置。仅本机 localhost 可按监听端口补齐来源。</summary>
public sealed class PasskeyService(UserMfaStore store, TimeProvider clock, string rpId, string[] allowedOrigins)
{
    private sealed record Registration(MfaAccount Owner, string PasswordHash, string Name,
        Fido2 Fido, CredentialCreateOptions Options);
    private sealed record Assertion(Fido2 Fido, AssertionOptions Options);
    private readonly MfaChallengeStore<Registration> _registrations = new(clock);
    private readonly MfaChallengeStore<Assertion> _assertions = new(clock);

    private Fido2? ForOrigin(string origin, string? localOrigin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var url) ||
            url.GetLeftPart(UriPartial.Authority) != origin || url.UserInfo.Length > 0 ||
            (url.Host != rpId && !url.Host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase)))
            return null;
        bool local = rpId == "localhost" && url.Host == "localhost";
        if (url.Scheme != "https" && !(local && url.Scheme == "http")) return null;
        if (allowedOrigins.Length == 0 ? !local || origin != localOrigin :
            !allowedOrigins.Contains(origin, StringComparer.Ordinal)) return null;

        return new Fido2(new Fido2Configuration
        {
            RPID = rpId, RPName = "PuddingStudio", Origins = new HashSet<string> { origin },
            ChallengeSize = 32, AllowCrossOriginRequests = false
        });
    }

    private static byte[] Handle(MfaAccount owner) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(owner));

    public PasskeyOptions? StartRegistration(string ip, string origin, string? localOrigin,
        MfaAccount owner, string passwordHash, string displayName, string name)
    {
        var fido = ForOrigin(origin, localOrigin);
        if (fido == null || string.IsNullOrWhiteSpace(name) || name.Length > 64) return null;
        var known = store.Describe(owner).Passkeys;
        if (known.Length >= 20) return null;
        var options = fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = Handle(owner), Name = owner.UserId, DisplayName = displayName },
            ExcludeCredentials = known.Select(k => new PublicKeyCredentialDescriptor(
                Base64Url.DecodeFromChars(k.CredentialId))).ToArray(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });
        var id = _registrations.Issue(ip, new(owner, passwordHash, name.Trim(), fido, options));
        return new(id, JsonSerializer.Deserialize<JsonElement>(options.ToJson()));
    }

    public async Task<bool> FinishRegistrationAsync(string ip, string challengeId, MfaAccount owner,
        string passwordHash, JsonElement credential, CancellationToken ct)
    {
        var pending = _registrations.Take(challengeId, ip);
        if (pending == null || pending.Owner != owner || pending.PasswordHash != passwordHash) return false;
        RegisteredPublicKeyCredential result;
        try
        {
            var raw = credential.Deserialize<AuthenticatorAttestationRawResponse>(JsonSerializerOptions.Web);
            if (raw?.RawId is not { Length: > 0 and <= 1023 } ||
                raw.Id != Base64Url.EncodeToString(raw.RawId) || raw.Response == null) return false;
            result = await pending.Fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = raw, OriginalOptions = pending.Options,
                IsCredentialIdUniqueToUserCallback = (args, _) =>
                    Task.FromResult(store.FindPasskey(Base64Url.EncodeToString(args.CredentialId)) == null)
            }, ct);
            if (!result.Id.AsSpan().SequenceEqual(raw.RawId)) return false;
        }
        catch (Exception e) when (e is not OperationCanceledException and not IOException and not OutOfMemoryException)
        {
            // 不回显来自客户端的 CBOR、证书或第三方库错误。
            return false;
        }

        var info = new PasskeyInfo(Base64Url.EncodeToString(result.Id), pending.Name, clock.GetUtcNow(), null);
        return store.AddPasskey(owner, new(info, result.PublicKey, result.SignCount, result.AaGuid, rpId));
    }

    public PasskeyOptions? StartLogin(string ip, string origin, string? localOrigin)
    {
        var fido = ForOrigin(origin, localOrigin);
        if (fido == null) return null;
        var options = fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [], UserVerification = UserVerificationRequirement.Required
        });
        var id = _assertions.Issue(ip, new(fido, options));
        return new(id, JsonSerializer.Deserialize<JsonElement>(options.ToJson()));
    }

    public async Task<MfaAccount?> FinishLoginAsync(string ip, string challengeId, JsonElement credential, CancellationToken ct)
    {
        var pending = _assertions.Take(challengeId, ip);
        if (pending == null) return null;
        AuthenticatorAssertionRawResponse? raw;
        try { raw = credential.Deserialize<AuthenticatorAssertionRawResponse>(JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
        catch (FormatException) { return null; }
        if (raw?.RawId is not { Length: > 0 and <= 1023 } ||
            raw.Id != Base64Url.EncodeToString(raw.RawId) || raw.Response?.UserHandle == null ||
            store.FindPasskey(raw.Id) is not { } found || found.Key.RpId != rpId) return null;
        var handle = Handle(found.Owner);
        if (!CryptographicOperations.FixedTimeEquals(raw.Response.UserHandle, handle)) return null;

        VerifyAssertionResult result;
        try
        {
            result = await pending.Fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = raw, OriginalOptions = pending.Options,
                StoredPublicKey = found.Key.PublicKey, StoredSignatureCounter = found.Key.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(
                    args.CredentialId.AsSpan().SequenceEqual(raw.RawId) &&
                    CryptographicOperations.FixedTimeEquals(args.UserHandle, handle))
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException and not IOException and not OutOfMemoryException)
        {
            return null;
        }
        return store.RecordAssertion(found.Owner, found.Key, result.SignCount) ? found.Owner : null;
    }
}
