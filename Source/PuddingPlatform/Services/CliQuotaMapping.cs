using PuddingCliQuota;
using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services;

/// <summary>CLI 额度领域快照与平台 DTO 的纯映射。</summary>
public static class CliQuotaMapping
{
    public const string KindCliQuota = "cli_quota";
    public const string KindProviderBalance = "provider_balance";

    public static CliQuotaDto ToDto(CliQuotaSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new CliQuotaDto(
            Tool: snapshot.Tool,
            Driver: snapshot.Driver,
            IsAvailable: snapshot.IsAvailable,
            Groups: ToGroupDtos(snapshot.Groups),
            QueriedAtUtc: snapshot.QueriedAtUtc,
            CacheExpiresAtUtc: snapshot.CacheExpiresAtUtc,
            FromCache: snapshot.FromCache,
            Error: snapshot.Error,
            ErrorCode: snapshot.ErrorCode);
    }

    public static List<CliQuotaGroupDto> ToGroupDtos(IReadOnlyList<CliQuotaModelGroup> groups) =>
        groups.Select(group => new CliQuotaGroupDto(
            GroupName: group.GroupName,
            Limits: group.Limits.Select(limit => new CliQuotaLimitDto(
                Window: limit.Window,
                WindowKind: limit.WindowKind,
                RemainingPercent: limit.RemainingPercent,
                IsDisabled: limit.IsDisabled,
                ResetAtUtc: limit.ResetAtUtc)).ToList())).ToList();

    public static AgentQuotaSummaryDto? ToAgentSummary(CliQuotaSnapshot? snapshot)
    {
        if (snapshot is null || !snapshot.IsAvailable || snapshot.Groups.Count == 0)
            return null;

        return new AgentQuotaSummaryDto(
            Kind: KindCliQuota,
            Source: snapshot.Tool,
            IsAvailable: true,
            QueriedAtUtc: snapshot.QueriedAtUtc,
            Groups: ToGroupDtos(snapshot.Groups));
    }

    public static AgentQuotaSummaryDto? ToProviderBalanceSummary(LlmProviderBalanceDto? balance)
    {
        if (balance is null || !balance.IsAvailable || balance.BalanceInfos.Count == 0)
            return null;

        var first = balance.BalanceInfos[0];
        return new AgentQuotaSummaryDto(
            Kind: KindProviderBalance,
            Source: balance.ProviderId,
            IsAvailable: true,
            QueriedAtUtc: balance.QueriedAt,
            Balance: first.TotalBalance,
            Currency: first.Currency);
    }
}
