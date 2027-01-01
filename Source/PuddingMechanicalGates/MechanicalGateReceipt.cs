using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingMechanicalGates;

/// <summary>Branch, worktree and scopes come from the trusted assignment. Both commits are full object IDs.</summary>
public sealed record MechanicalGateRequest(string Worktree, string Branch, string BaseCommit, string HeadCommit,
    string[] WriteScopes);

public sealed record MechanicalCheck(string SuiteId, string Directory, string Command, int ExitCode,
    long ElapsedMilliseconds, string Diagnostic, bool Truncated, bool TimedOut, bool Required);

/// <summary>Only VerifyReceipt can turn a deserialized receipt into trusted evidence.</summary>
public sealed record MechanicalGateReceipt(
    [property: JsonPropertyName("head_commit")] string HeadCommit,
    string BaseCommit, string Branch, MechanicalCheck[] Checks, string Signature);

public sealed record MechanicalGateResult(MechanicalGateReceipt? Receipt, MechanicalCheck? Failure,
    IReadOnlyList<MechanicalCheck> Checks)
{
    public bool Passed => Receipt != null && Failure == null;
}

// The host supplies a stable, private workspace key. Never load it from the checkout or child environment.
internal sealed class ReceiptSigner
{
    private readonly byte[] key;

    public ReceiptSigner(ReadOnlySpan<byte> key)
    {
        if (key.Length < 32) throw new ArgumentException("At least 32 bytes of signing key are required.", nameof(key));
        this.key = key.ToArray();
    }

    public string Sign(MechanicalGateRequest assignment, string repository, GateOptions options,
        MechanicalCheck[] checks)
    {
        var evidence = JsonSerializer.SerializeToUtf8Bytes(new
        {
            purpose = "Pudding.MechanicalGateReceipt.v1", repository, assignment, options, checks
        });
        return Convert.ToHexString(HMACSHA256.HashData(key, evidence));
    }

    public bool Verify(MechanicalGateRequest request, string repository, GateOptions options, MechanicalGateReceipt receipt)
    {
        if (receipt.HeadCommit != request.HeadCommit || receipt.BaseCommit != request.BaseCommit ||
            receipt.Branch != request.Branch || receipt.Checks is not { Length: > 0 } ||
            receipt.Signature is not { Length: 64 } || !receipt.Signature.All(Uri.IsHexDigit))
            return false;

        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(receipt.Signature),
            Convert.FromHexString(Sign(request, repository, options, receipt.Checks)));
    }
}
