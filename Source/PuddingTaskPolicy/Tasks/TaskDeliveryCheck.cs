namespace PuddingPlatform.Services.Tasks;

public sealed record TaskDeliveryCheck(string Id, string Requirement, bool Passed,
    string Conclusion, string Source, IReadOnlyList<string> EvidenceRefs);
