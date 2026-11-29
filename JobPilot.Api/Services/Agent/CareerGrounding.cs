namespace JobPilot.Api.Services.Agent;

internal sealed record CareerGroundedClaim(string Claim, string[] Sources, string Path, string[] EvidenceIds);
internal sealed record CareerClaimIssue(string ClaimId, string Path, string[] EvidenceIds, string ReasonCode,
    string Reason, string[] CorrectionOptions, string? Statement);
internal sealed record CareerGroundingResult(CareerGroundingRejection[]? Issues);
internal sealed record CareerGroundingRejection(int Index, string Reason);

internal static class CareerGrounding
{
    private static readonly Dictionary<string, string> Reasons = new(StringComparer.Ordinal)
    {
        ["citation_mismatch"] = "The cited excerpts address a different subject or context.",
        ["insufficient_evidence"] = "The cited excerpts do not establish this assertion.",
        ["overstated_scope"] = "The wording overstates the documented responsibility, scope, or authority.",
        ["unsupported_credential"] = "The cited excerpts do not establish the named credential.",
        ["unsupported_metric"] = "The cited excerpts do not establish the metric and what it measures.",
        ["unsupported_technology"] = "The cited excerpts do not establish experience with the specific named technology.",
        ["unsupported_employment_fact"] = "The cited excerpts do not establish the employment fact.",
        ["unsupported_detail"] = "The statement includes a factual detail not established by the cited excerpts."
    };

    public static string[] ReasonCodes => [.. Reasons.Keys];
    public static bool IsReason(string? reason) => reason is not null && Reasons.ContainsKey(reason);

    public static CareerClaimIssue Issue(CareerGroundedClaim claim, string reason) =>
        Issue(claim.Path, claim.EvidenceIds, reason, Reasons[reason], claim.Claim);

    public static CareerClaimIssue Issue(string path, IEnumerable<string>? ids, string reasonCode, string reason, string? statement) =>
        new(path.EndsWith(".evidenceIds", StringComparison.Ordinal) ? path[..^12] :
                path.EndsWith(".text", StringComparison.Ordinal) ? path[..^5] : path,
            path, (ids ?? []).Where(id => id is { Length: > 0 and <= 96 }).Take(8).ToArray(), reasonCode, reason,
            path.StartsWith("headline.", StringComparison.Ordinal) || path.StartsWith("summary.", StringComparison.Ordinal)
                ? ["retrieve_evidence", "replace_citation", "rephrase"]
                : ["retrieve_evidence", "replace_citation", "rephrase", "remove"],
            statement);
}
