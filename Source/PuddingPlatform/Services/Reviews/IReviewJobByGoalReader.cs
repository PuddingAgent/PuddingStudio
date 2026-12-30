using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Reviews;

/// <summary>Latest review job for a Goal run; used by the read-only panel endpoint and PA-04 linkage.</summary>
public interface IReviewJobByGoalReader
{
    Task<ReviewJobView?> GetLatestByGoalAsync(string goalRunId, CancellationToken ct = default);
}
