using System.Text.RegularExpressions;
using JobPilot.Api.Models;

namespace JobPilot.Api.Services;

internal sealed record ResumeSummaryPlan(string? TargetPosition, string? PrimaryPurpose, string? ExpectedSeniority, string[] HiringPriorities,
    ResumeSummaryFact[] Evidence, bool HasEstablishedExperience, bool EducationLedRole);

internal sealed record ResumeSummaryFact(string Id, string Kind, string Text, string? Project, string? Role,
    bool IsRelevant, bool IsConcrete);

internal static partial class ResumeSummaryPlanner
{
    [GeneratedRegex(@"[\p{L}\p{N}#+.-]+")]
    private static partial Regex Words();
    [GeneratedRegex(@"\b(?:senior|sr|staff|principal|lead|manager|director|junior|jr|entry.level|graduate|intern)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Seniority();
    [GeneratedRegex(@"\b(?:19|20)\d{2}\b")]
    private static partial Regex Year();
    [GeneratedRegex(@"\b(?:\d+|one|two|three|four|five|six|seven|eight|nine|ten)\s+\p{L}+", RegexOptions.IgnoreCase)]
    private static partial Regex SpecificScope();

    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "and", "the", "with", "for", "from", "using", "you", "our", "will", "must", "are", "have", "all", "this",
        "strong", "high", "good", "experience", "skill", "ability", "work", "working", "role", "position", "required",
        "preferred", "senior", "junior", "technical", "software", "engineer", "engineering", "system", "team"
    };

    public static ResumeSummaryPlan Create(string listing, string? title, JobMatchResult? analysis, CandidateProfile profile,
        string? revisionFocus = null)
    {
        title = string.IsNullOrWhiteSpace(title) ? analysis?.JobTitle : title;
        if (string.IsNullOrWhiteSpace(title))
        {
            var firstLine = Regex.Split(listing, @"[\r\n]+|(?<=[.!?])\s+").FirstOrDefault()?.Trim().TrimEnd('.');
            if (firstLine is { Length: > 0 and <= 100 } &&
                Regex.IsMatch(firstLine, @"\b(?:engineer|developer|architect|lead|manager|analyst|specialist|intern)\b", RegexOptions.IgnoreCase))
                title = firstLine;
        }
        var titleTerms = Terms(title);
        var focus = Terms(revisionFocus);
        var listingTerms = Terms(listing);
        var analyzed = (analysis?.Responsibilities ?? []).Select(text => (Text: text, Weight: 4))
            .Concat((analysis?.Requirements ?? []).Select(item => (Text: item.Skill,
                Weight: item.Critical ? 8 : item.Importance == "required" ? 3 : 0)))
            .Concat((analysis?.Technologies ?? []).Select(text => (Text: text, Weight: 1)));
        var fallback = Regex.Split(listing, @"[\r\n]+|(?<=[.!?])\s+").Take(50).Select(text => (Text: text, Weight: 0));
        var priorities = analyzed.Concat(fallback)
            .Where(item => !string.IsNullOrWhiteSpace(item.Text))
            .Select(item => (Text: Limit(item.Text), item.Weight, Terms: Terms(item.Text)))
            .Where(item => item.Terms.Count > 0 && (item.Weight > 0 || !item.Terms.SetEquals(titleTerms)))
            .OrderByDescending(item => item.Weight + item.Terms.Count(titleTerms.Contains) * 3)
            .DistinctBy(item => ResumeQualityValidator.Normalize(item.Text))
            .Take(5).ToArray();
        var priorityTerms = priorities.Where(item => item.Weight > 0).SelectMany(item => item.Terms).ToHashSet();
        var priorityCitations = (analysis?.RequirementMatches ?? [])
            .Where(match => match.Status is "exact" or "equivalent" or "semantic")
            .Where(match => priorities.Any(priority => priority.Terms.SetEquals(Terms(match.Requirement.Skill))))
            .SelectMany(match => match.Citations ?? []).Select(citation => citation.Id).ToHashSet(StringComparer.Ordinal);
        var evidence = SemanticEvidence.Collect(profile).Select(record =>
            {
                var item = record.Citation;
                var concrete = item.Kind is ("project" or "project achievement" or "responsibility" or "achievement" or "verified competency")
                    && ResumeQualityValidator.IsUsableSource(item.Excerpt);
                var terms = Terms(string.Join(' ', item.Excerpt, item.Project, item.Role));
                var professionalRole = item.Kind is "employment" or "professional title";
                var relevance = terms.Count(titleTerms.Contains) * 8 + terms.Count(priorityTerms.Contains) * 4 +
                    terms.Count(focus.Contains) * 5 + Math.Min(terms.Count(listingTerms.Contains), 4) +
                    (priorityCitations.Contains(item.Id) ? 12 : 0);
                var score = relevance + (concrete ? 4 : 0) + (concrete && item.Project is not null ? 3 : 0) +
                    (concrete && SpecificScope().IsMatch(item.Excerpt) ? 4 : 0) +
                    (concrete && item.Kind is ("achievement" or "project achievement") ? 2 : 0);
                return (Fact: new ResumeSummaryFact(item.Id, item.Kind, item.Excerpt, item.Project, item.Role,
                    relevance > 0, concrete), Score: score, ProfessionalRole: professionalRole,
                    Start: int.TryParse(Year().Match(record.Start ?? "").Value, out var year) ? year : 0);
            }).ToArray();
        var strongest = evidence.Where(item => item.Fact.IsConcrete).OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Start).ToArray();
        var hasRelevantWork = strongest.Any(item => item.Fact.IsRelevant);
        var shortlist = strongest.Where(item => item.Fact.IsRelevant || !hasRelevantWork).Take(8).Select(item => item.Fact)
            .Concat(evidence.Where(item => item.ProfessionalRole).OrderByDescending(item => item.Score).Take(3).Select(item => item.Fact))
            .Concat(evidence.Where(item => item.Fact is { IsRelevant: true, Kind: "verified skill" or "used technology" })
                .OrderByDescending(item => item.Score).Take(5).Select(item => item.Fact));
        if (!hasRelevantWork)
            shortlist = shortlist.Concat(evidence.Where(item => item.Fact.Kind is "professional profile" or "core strength")
                .OrderByDescending(item => item.Score).Take(2).Select(item => item.Fact));
        var expectedSeniority = Seniority().Match(title ?? listing[..Math.Min(listing.Length, 250)]).Value;
        var educationLedRole = Regex.IsMatch(expectedSeniority, @"graduate|junior|intern|entry.level|^jr$", RegexOptions.IgnoreCase);
        var established = profile.Experiences.Any(role => Seniority().Matches(role.Position).Any(match =>
            !Regex.IsMatch(match.Value, @"graduate|junior|intern|entry.level|^jr$", RegexOptions.IgnoreCase)) || IsEstablished(role));
        var primaryPurpose = (analysis?.Responsibilities ?? []).Where(text => !string.IsNullOrWhiteSpace(text))
            .OrderByDescending(text => Terms(text).Count(titleTerms.Contains)).Select(Limit).FirstOrDefault()
            ?? priorities.Select(item => item.Text).FirstOrDefault() ?? title;
        return new(title, primaryPurpose, expectedSeniority.Length == 0 ? null : expectedSeniority, priorities.Select(item => item.Text).ToArray(),
            shortlist.DistinctBy(item => ResumeQualityValidator.Normalize(item.Text)).ToArray(), established, educationLedRole);
    }

    private static bool IsEstablished(WorkExperience role)
    {
        if (!int.TryParse(Year().Match(role.StartDate ?? "").Value, out var start))
            return false;
        if (string.Equals(role.EndDate, "present", StringComparison.OrdinalIgnoreCase))
            return DateTime.UtcNow.Year - start >= 5;
        return int.TryParse(Year().Match(role.EndDate ?? "").Value, out var end) && end - start >= 5;
    }

    private static string Limit(string text)
    {
        var trimmed = text.Trim();
        return trimmed[..Math.Min(240, trimmed.Length)];
    }

    private static HashSet<string> Terms(string? text) =>
        Words().Matches((text ?? "").ToLowerInvariant()).Select(match => match.Value.TrimEnd('.', '-'))
            .Select(word => word.Length > 4 && word.EndsWith('s') ? word[..^1] : word)
            .Where(word => word.Length > 1 && !Common.Contains(word) && !char.IsDigit(word[0]))
            .Select(word => word switch
            {
                "architecture" or "architectural" or "architected" => "architect",
                "led" or "leader" or "leadership" or "leading" => "lead",
                "integrate" or "integration" or "integrating" or "integrated" => "integrate",
                "deploy" or "deployment" or "deployed" or "deploying" => "deploy",
                _ => word
            }).ToHashSet();
}
