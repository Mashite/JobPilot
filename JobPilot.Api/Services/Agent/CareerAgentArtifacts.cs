using System.Text.Json;
using System.Text.RegularExpressions;
using JobPilot.Api.Models;
using JobPilot.Api.Models.Resume;

namespace JobPilot.Api.Services.Agent;

internal sealed record CareerStatement(string Text, string[] EvidenceIds);
internal sealed record CareerSkill(string Text, string Category, string[] EvidenceIds);
internal sealed record CareerRoleDraft(int RoleIndex, CareerStatement[] Highlights);
internal sealed record CareerResumeDraft(CareerStatement? Headline, CareerStatement? Summary, CareerSkill[]? Skills,
    CareerRoleDraft[]? Experience, CareerStatement[]? Projects, string? Format, string? TargetTitle, string? TargetEmployer);
internal sealed record CareerRevision(Guid ResumeId, CareerResumeDraft Changes);
internal sealed record CareerResumeRepair(Guid DraftId, string[] Fields, CareerResumeDraft Changes);
internal sealed record CareerQualification(string Requirement, string ListingExcerpt, string Importance,
    string Group, string Status, string Explanation, string[] EvidenceIds);
internal sealed record CareerAssessment(string RoleTitle, string Overview, CareerQualification[] Qualifications);

internal static partial class CareerAgentArtifacts
{
    public const int SkillNameLimit = 120;
    public const int CategoryLimit = 80;

    public static GeneratedResume Assemble(CareerResumeDraft draft, GeneratedResume? baseline, CandidateProfile profile,
        CareerAgentEvidence evidence, string listing, string? format, bool includeContact, List<CareerGroundedClaim> checks)
    {
        if (baseline is null && (draft.Headline is null || draft.Summary is null))
            throw new CareerToolException("An initial draft requires a headline and summary supported by verified evidence.",
                "required_fields", Fields: [.. new[] { draft.Headline is null ? "headline" : null, draft.Summary is null ? "summary" : null }.OfType<string>()]);
        if (draft.Format is not (null or "concise" or "standard" or "detailed"))
            throw new CareerToolException("Use concise, standard, or detailed for the requested length.", "invalid_format", Fields: ["format"]);
        if (baseline is not null && (draft.TargetTitle is not null || draft.TargetEmployer is not null))
            throw new CareerToolException("A revision keeps the saved target job and employer.", "immutable_fields", Fields: ["targetTitle", "targetEmployer"], Recovery: "Set both target fields to null when revising.");
        if (baseline is not null && draft is { Headline: null, Summary: null, Skills: null, Experience: null, Projects: null, Format: null })
            throw new CareerToolException("Specify at least one change for the revision.", "empty_revision", Fields: ["changes"]);
        if (baseline is null && !ValidText(profile.FullName, 250))
            throw new CareerToolException("Master CV needs a saved name before a resume can be saved.", "candidate_name_missing",
                Retryable: false, Prerequisite: "A saved candidate name", Recovery: "Add a name in Master CV before drafting.");
        var resume = baseline ?? new GeneratedResume
        {
            FullName = profile.FullName,
            IncludeContact = includeContact,
            Email = includeContact ? profile.Email : null,
            Phone = includeContact ? profile.Phone : null,
            Location = includeContact ? profile.Location : null,
            LinkedIn = includeContact ? profile.LinkedIn : null,
            TargetJobTitle = ListingValue(draft.TargetTitle, listing, 150, "targetTitle"),
            TargetEmployer = ListingValue(draft.TargetEmployer, listing, 200, "targetEmployer"),
            Experiences = (profile.Experiences ?? []).Select(role => new ResumeExperience
            {
                Company = role.Company,
                Position = role.Position,
                StartDate = role.StartDate ?? "",
                EndDate = role.IsCurrentPosition ? "Present" : role.EndDate ?? ""
            }).ToList(),
            Education = CareerAgentEvidence.Education(profile),
            Certifications = CareerAgentEvidence.Certifications(profile)
        };
        var budget = ResumeBudget.Resolve(draft.Format ?? resume.Format ?? format);
        resume.Format = budget.Name;
        resume.SupportingEvidence ??= [];
        string Write(CareerStatement? statement, string key, int maxLength, int? roleIndex = null)
        {
            var field = key.Replace(':', '.');
            var text = statement?.Text;
            if (text is null || text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')) ||
                !ValidText(Whitespace().Replace(text, " ").Trim(), maxLength))
                throw new CareerToolException("Supply statement text within the section length limit.", "invalid_statement", Fields: [field + ".text"]);
            text = Whitespace().Replace(text, " ").Trim();
            var cited = evidence.Resolve(statement!.EvidenceIds, roleIndex, field + ".evidenceIds", text);
            AddClaim(text, cited.Select(item => item.Text).ToArray(), checks, field: field + ".text", evidenceIds: statement.EvidenceIds,
                groundedSources: cited.Select(item => $"{item.Section}: {item.Text}").ToArray());
            resume.SupportingEvidence[key] = evidence.PersistentIds(statement.EvidenceIds);
            return text;
        }

        void ClearEvidence(string prefix)
        {
            foreach (var key in resume.SupportingEvidence.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                resume.SupportingEvidence.Remove(key);
        }

        if (draft.Headline is not null)
            resume.ProfessionalTitle = Write(draft.Headline, "headline", 180);
        if (draft.Summary is not null)
        {
            ClearEvidence("summary");
            resume.ProfessionalSummary = Write(draft.Summary, "summary", 1600);
        }
        if (draft.Skills is { } skills)
        {
            var normalized = NormalizeSkills(skills, budget);
            ClearEvidence("skills:");
            resume.TechnicalSkills = normalized.Select(item =>
                Write(new(item.Skill.Text, item.Skill.EvidenceIds), $"skills:{item.Index}", SkillNameLimit)).ToList();
            resume.SkillCategories = normalized.ToDictionary(item => item.Skill.Text, item => item.Skill.Category);
        }
        if (draft.Experience is { } experience)
        {
            if (experience.Any(role => role is null || role.RoleIndex < 0 || role.RoleIndex >= resume.Experiences.Count ||
                    role.RoleIndex >= (profile.Experiences?.Count ?? 0) || role.Highlights is null || role.Highlights.Length > 12) ||
                experience.Select(role => role.RoleIndex).Distinct().Count() != experience.Length)
                throw new CareerToolException("Use distinct saved employment entry indices and at most 12 highlights per entry.",
                    "invalid_experience", Fields: ["experience.roleIndex", "experience.highlights"]);
            foreach (var role in experience)
            {
                var saved = resume.Experiences[role.RoleIndex];
                var current = profile.Experiences![role.RoleIndex];
                if (saved.Company != current.Company || saved.Position != current.Position ||
                    saved.StartDate != (current.StartDate ?? "") || saved.EndDate != (current.IsCurrentPosition ? "Present" : current.EndDate ?? ""))
                    throw new CareerToolException("The employment entry changed in Master CV. Create a new draft to use the updated chronology.",
                        "chronology_changed", Retryable: false, Fields: ["experience.roleIndex"]);
                var prefix = $"experience:{role.RoleIndex}:";
                ClearEvidence(prefix);
                saved.Highlights = role.Highlights.Select((item, index) => Write(item, prefix + index, 600, role.RoleIndex)).ToList();
            }
        }
        if (draft.Projects is { } projects)
        {
            if (projects.Length > 12)
                throw new CareerToolException("Provide at most 12 project statements.", "invalid_projects", Fields: ["projects"]);
            ClearEvidence("projects:");
            resume.Projects = projects.Select((item, index) => Write(item, $"projects:{index}", 700)).ToList();
        }
        var quality = ResumeQualityValidator.Validate(resume, budget, new int[resume.Experiences.Count], 0,
            [], [], resume.IncludeContact, checkSummary: false, checkExperience: false);
        if (quality.Errors.Count > 0)
            throw new CareerToolException(quality.Errors[0], "resume_length_exceeded", Fields: ["format", "headline", "summary", "experience", "projects"],
                Recovery: "Shorten the draft within the requested format while preserving factual evidence.",
                Limit: new(budget.MaxWords, quality.WordCount, "words"));
        resume.Quality = quality;
        return resume;
    }

    private static List<(CareerSkill Skill, int Index)> NormalizeSkills(CareerSkill[] skills, ResumeBudget budget)
    {
        var results = new List<(CareerSkill Skill, int Index)>();
        var names = new Dictionary<string, (CareerSkill Skill, int Index)>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < skills.Length; index++)
        {
            var skill = skills[index];
            if (skill is null || string.IsNullOrWhiteSpace(skill.Text) && string.IsNullOrWhiteSpace(skill.Category) &&
                skill.EvidenceIds is null or { Length: 0 })
                continue;
            var name = Label(skill.Text, "name", "text", SkillNameLimit, index);
            var category = Label(skill.Category, "category", "category", CategoryLimit, index);
            var entry = skill with { Text = name, Category = category };
            if (names.TryGetValue(name, out var previous))
            {
                if (previous.Skill.Text == name && previous.Skill.Category == category &&
                    (previous.Skill.EvidenceIds ?? []).Order(StringComparer.Ordinal).SequenceEqual((skill.EvidenceIds ?? []).Order(StringComparer.Ordinal)))
                    continue;
                throw new CareerToolException("Two entries use the same skill name with different spelling, grouping, or evidence.",
                    "duplicate_skill_name", Fields: [$"skills.{previous.Index}.text", $"skills.{index}.text"],
                    Recovery: "Keep distinct qualifications separate. If they are one qualification, choose its label and preserve the supporting citations.");
            }
            names.Add(name, (entry, index));
            results.Add((entry, index));
        }
        if (results.Count > budget.Skills)
            throw new CareerToolException($"The {budget.Name} format allows at most {budget.Skills} skills. The draft has {results.Count}.",
                "skill_count_exceeded", Fields: ["skills"], Recovery: "Keep the most relevant skills for this role.",
                Limit: new(budget.Skills, results.Count, "entries"));
        return results;
    }

    private static string Label(string? value, string codePart, string property, int limit, int index)
    {
        var fields = new[] { $"skills.{index}.{property}" };
        if (string.IsNullOrWhiteSpace(value))
            throw new CareerToolException($"The skill {codePart} is required.", $"skill_{codePart}_required", Fields: fields);
        if (value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw new CareerToolException("Remove control characters from the skill label.", $"skill_{codePart}_invalid", Fields: fields);
        var normalized = Whitespace().Replace(value.Trim(), " ");
        if (normalized.Length > limit)
            throw new CareerToolException($"The skill {codePart} must be at most {limit} characters.", $"skill_{codePart}_too_long",
                Fields: fields, Limit: new(limit, normalized.Length, "characters"));
        return normalized;
    }

    public static void Validate(CareerAssessment analysis, string listing, CareerAgentEvidence evidence, List<CareerGroundedClaim> checks)
    {
        if (string.IsNullOrWhiteSpace(listing) || !ValidText(analysis.RoleTitle, 150) || !ContainsExcerpt(listing, analysis.RoleTitle) ||
            !ValidText(analysis.Overview, 1800) ||
            analysis.Qualifications is not { Length: >= 1 and <= 40 })
            throw new CareerToolException("A saved assessment needs a job listing, role title, overview, and one to forty qualifications.",
                "invalid_assessment", Retryable: !string.IsNullOrWhiteSpace(listing), Fields: ["roleTitle", "overview", "qualifications"]);
        foreach (var (item, index) in analysis.Qualifications.Select((item, index) => (item, index)))
        {
            if (item is null || !ValidText(item.Requirement, 300) || !ValidText(item.Group, 100) || !ValidText(item.Explanation, 600) ||
                item.Importance is not ("required" or "preferred" or "unclear") ||
                item.Status is not ("supported" or "transferable" or "unverified" or "confirmed_gap") ||
                !ValidText(item.ListingExcerpt, 900) || !ContainsExcerpt(listing, item.ListingExcerpt))
                throw new CareerToolException("Each qualification needs a valid status, importance, group, and excerpt from the current listing.",
                    "invalid_qualification", Fields: ["qualifications"]);
            var path = $"qualifications.{index}";
            var sources = item.Status == "unverified" && item.EvidenceIds is null or { Length: 0 }
                ? []
                : evidence.Resolve(item.EvidenceIds, field: path + ".evidenceIds", statement: item.Explanation)
                    .Select(fact => $"Candidate evidence ({fact.Section}): {fact.Text}").ToArray();
            AddClaim($"{item.Importance} job qualification: {item.Requirement}. Candidate assessment ({item.Status}): {item.Explanation}",
                [.. sources, "Job listing only: " + item.ListingExcerpt], checks, checkNumbers: false, field: path + ".explanation", evidenceIds: item.EvidenceIds);
        }
        var assessmentSources = checks.SelectMany(check => check.Sources).Distinct(StringComparer.Ordinal).ToArray();
        checks.Add(new(analysis.Overview, assessmentSources, "overview", analysis.Qualifications.SelectMany(item => item.EvidenceIds ?? [])
            .Distinct(StringComparer.Ordinal).ToArray()));
    }

    private static void AddClaim(string text, string[] sources, List<CareerGroundedClaim> checks, bool checkNumbers = true, string field = "qualifications",
        string[]? evidenceIds = null, string[]? groundedSources = null)
    {
        if (checkNumbers)
        {
            var sourceNumbers = Number().Matches(string.Join(' ', sources)).Select(match => match.Value).ToHashSet();
            if (Number().Matches(text).Any(match => !sourceNumbers.Contains(match.Value)))
                throw new CareerToolException("A cited source must support every numeric claim.", "unsupported_number", Fields: [field],
                    Issues: [CareerGrounding.Issue(field, evidenceIds, "unsupported_metric", "The cited excerpts do not contain the stated number.", text)]);
        }
        checks.Add(new(text, groundedSources ?? sources, field, evidenceIds ?? []));
    }

    private static string? ListingValue(string? text, string listing, int limit, string field)
    {
        if (text is null)
            return null;
        if (!ValidText(text, limit) || !ContainsExcerpt(listing, text))
            throw new CareerToolException("Use target metadata exactly as written in the listing, or set it to null.",
                "listing_metadata_mismatch", Fields: [field]);
        return text.Trim();
    }

    private static bool ValidText(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(char.IsControl);

    private static bool ContainsExcerpt(string source, string excerpt) =>
        Whitespace().Replace(source, " ").Contains(Whitespace().Replace(excerpt.Trim(), " "), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*(?:%|×)?")]
    private static partial Regex Number();
}
