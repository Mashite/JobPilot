using System.Text.RegularExpressions;
using JobPilot.Api.Models;

namespace JobPilot.Api.Services;

internal sealed record ResumeSource(string Id, int? RoleIndex, string Kind, string Text, string? Project)
{
    internal bool IsStandaloneProject => RoleIndex is null && Kind is ("project" or "project achievement");
}
internal sealed record ResumeSourceSet(IReadOnlyList<ResumeSource> Evidence, IReadOnlyList<string> Skills,
    int[] RoleCaps, int PrimaryRole, bool HasProjectEvidence);

internal static class ResumeEvidenceSelector
{
    private static readonly Regex Terms = new(@"[\p{L}\p{N}#+./-]{2,}");
    private static readonly string[] StopWords =
        ["the", "and", "for", "with", "are", "will", "our", "you", "your", "of", "in", "to", "or", "work", "experience"];
    private static readonly (string Trigger, string[] Related)[] Context =
    [
        ("manufactur|plant|industrial|shop.floor|factory", ["mes", "andon", "oee", "plc", "modbus", "factory", "production", "erp", "lifecycle", "deployment"]),
        ("database|schema|data integration", ["sql", "relational", "oracle", "constraints", "modeling", "transactions"]),
        ("deploy|production support|operations", ["troubleshoot", "diagnos", "release", "iis", "support", "monitoring"]),
        ("architect|lead|integration", ["framework", "ownership", "enterprise", "api", "interfaces", "requirements"])
    ];

    public static ResumeSourceSet Select(string listing, CandidateProfile profile, ResumeBudget budget, SkillNormalizer normalizer,
        IEnumerable<string>? confirmedSkills, IEnumerable<string>? confirmedEvidence, JobMatchResult? analysis,
        IEnumerable<string>? evidenceIds = null)
    {
        var phrases = (confirmedEvidence ?? []).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(ResumeQualityValidator.Normalize).ToHashSet();
        var semanticIds = (analysis?.RequirementMatches ?? []).Where(row => row.Status is "semantic" or "exact" or "equivalent")
            .SelectMany(row => row.Citations ?? []).Select(citation => citation.Id)
            .Concat((evidenceIds ?? []).Take(100)).ToHashSet();
        var context = (listing + " " + (analysis?.JobTitle ?? "")).ToLowerInvariant();
        var keywords = Terms.Matches(context).Select(item => item.Value).Except(StopWords).ToHashSet();
        var related = Context.Where(item => Regex.IsMatch(context, item.Trigger)).SelectMany(item => item.Related).Distinct().ToArray();
        int Relevance(string text)
        {
            var lower = text.ToLowerInvariant();
            return Terms.Matches(lower).Select(item => item.Value).Distinct().Count(keywords.Contains) * 2 +
                related.Count(lower.Contains);
        }

        var roles = profile.Experiences;
        var facts = SemanticEvidence.Collect(profile)
            .Select(item => (Item: item, Role: FindRole(item, roles), Score: Relevance(item.Citation.Excerpt) +
                (semanticIds.Contains(item.Citation.Id) ? 8 : 0) +
                (phrases.Contains(ResumeQualityValidator.Normalize(item.Citation.Excerpt)) ? 10 : 0)))
            .OrderByDescending(item => item.Score).ToArray();
        var roleRanking = Enumerable.Range(0, roles.Count)
            .OrderByDescending(index => facts.Where(item => item.Role == index).Take(4).Sum(item => item.Score))
            .ThenByDescending(index => Relevance(roles[index].Position)).ThenBy(index => index).ToArray();
        var caps = Enumerable.Repeat(budget.OlderBullets, roles.Count).ToArray();
        if (roleRanking.Length > 0)
            caps[roleRanking[0]] = budget.PrimaryBullets;
        if (roleRanking.Length > 1)
            caps[roleRanking[1]] = budget.SecondaryBullets;

        var selected = new List<ResumeSource>();
        var seen = new HashSet<(int?, string)>();
        void SelectFacts(IEnumerable<(SemanticEvidence Item, int? Role, int Score)> candidates, int limit)
        {
            foreach (var fact in candidates.DistinctBy(item => ResumeQualityValidator.Normalize(item.Item.Citation.Excerpt)).Take(limit))
            {
                var citation = fact.Item.Citation;
                if (seen.Add((fact.Role, ResumeQualityValidator.Normalize(citation.Excerpt))))
                    selected.Add(new(citation.Id, fact.Role, citation.Kind, citation.Excerpt, citation.Project));
            }
        }
        foreach (var index in roleRanking)
        {
            SelectFacts(facts.Where(item => item.Role == index && ResumeQualityValidator.IsUsableSource(item.Item.Citation.Excerpt) &&
                item.Item.Citation.Kind is not ("employment" or "used technology")),
                caps[index] + (index == roleRanking[0] ? 8 : 3));
            SelectFacts(facts.Where(item => item.Role == index && item.Item.Citation.Kind == "used technology"), 6);
        }
        SelectFacts(facts.Where(item => item.Role is null && item.Item.Citation.Kind is not ("project" or "project achievement")), 12);
        if (budget.ProjectLimit > 0)
            SelectFacts(facts.Where(item => item.Role is null && item.Item.Citation.Kind is ("project" or "project achievement") &&
                item.Score > 0 && ResumeQualityValidator.IsStatement(item.Item.Citation.Excerpt)), budget.ProjectLimit * 2);

        var hinted = (confirmedSkills ?? []).Select(normalizer.Normalize).ToHashSet();
        var skills = (profile.TechnicalSkills ?? [])
            .Concat((profile.CareerEvidence ?? []).Where(item => item.Verification != EvidenceVerification.Unverified &&
                item.Category is not ("education" or "experience")).Select(item => item.OriginalName))
            .Concat(roles.SelectMany(role => role.Technologies ?? []))
            .Concat((profile.ProjectDetails ?? []).SelectMany(project => project.Technologies ?? []))
            .Where(CandidateProfileService.IsValidSkill)
            .DistinctBy(normalizer.Normalize)
            .OrderByDescending(name => hinted.Contains(normalizer.Normalize(name)))
            .ThenByDescending(name => context.Contains(name.ToLowerInvariant()))
            .ThenByDescending(Relevance)
            .Take(budget.Skills + 12)
            .ToArray();
        var bounded = selected.Where(fact => fact.RoleIndex is null).Concat(selected.Where(fact => fact.RoleIndex is not null))
            .DistinctBy(fact => fact.Id).Take(90).ToArray();
        return new(bounded, skills, caps, roleRanking.FirstOrDefault(-1), bounded.Any(fact => fact.IsStandaloneProject));
    }

    private static int? FindRole(SemanticEvidence item, List<WorkExperience> roles)
    {
        var candidates = Enumerable.Range(0, roles.Count).Where(index =>
            string.Equals(roles[index].Company, item.Citation.Employer, StringComparison.OrdinalIgnoreCase) &&
            (item.Citation.Role is null || roles[index].Position == item.Citation.Role) &&
            (item.Start is null || roles[index].StartDate == item.Start) &&
            (item.End is null || roles[index].EndDate == item.End)).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }
}
