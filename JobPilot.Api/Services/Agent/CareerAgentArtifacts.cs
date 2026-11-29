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
internal sealed record CareerQualification(string Requirement, string ListingExcerpt, string Importance,
    string Group, string Status, string Explanation, string[] EvidenceIds);
internal sealed record CareerAssessment(string RoleTitle, string Overview, CareerQualification[] Qualifications);
internal sealed record CareerGroundedClaim(string Claim, string[] Sources);

internal static partial class CareerAgentArtifacts
{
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
            var sources = evidence.Resolve(statement!.EvidenceIds, roleIndex, field + ".evidenceIds").Select(item => item.Text).ToArray();
            AddClaim(text, sources, checks, field: field + ".text");
            resume.SupportingEvidence[key] = statement.EvidenceIds;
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
            if (skills.Length > budget.Skills ||
                skills.Any(skill => skill is null || !ValidText(skill.Text, 120) || !ValidText(skill.Category, 80)) ||
                skills.Select(skill => skill.Text.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != skills.Length)
                throw new CareerToolException("Supply distinct skills with short, nonempty category labels within the length budget.",
                    "invalid_skills", Fields: ["skills", "skills.category"]);
            ClearEvidence("skills:");
            resume.TechnicalSkills = skills.Select((skill, index) =>
                Write(new(skill.Text, skill.EvidenceIds), $"skills:{index}", 120)).ToList();
            resume.SkillCategories = skills.ToDictionary(skill => skill.Text.Trim(), skill => skill.Category.Trim());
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
                Recovery: "Shorten the draft within the requested format while preserving factual evidence.");
        resume.Quality = quality;
        return resume;
    }

    public static void Validate(CareerAssessment analysis, string listing, CareerAgentEvidence evidence, List<CareerGroundedClaim> checks)
    {
        if (string.IsNullOrWhiteSpace(listing) || !ValidText(analysis.RoleTitle, 150) || !ContainsExcerpt(listing, analysis.RoleTitle) ||
            !ValidText(analysis.Overview, 1800) ||
            analysis.Qualifications is not { Length: >= 1 and <= 40 })
            throw new CareerToolException("A saved assessment needs a job listing, role title, overview, and one to forty qualifications.",
                "invalid_assessment", Retryable: !string.IsNullOrWhiteSpace(listing), Fields: ["roleTitle", "overview", "qualifications"]);
        foreach (var item in analysis.Qualifications)
        {
            if (item is null || !ValidText(item.Requirement, 300) || !ValidText(item.Group, 100) || !ValidText(item.Explanation, 600) ||
                item.Importance is not ("required" or "preferred" or "unclear") ||
                item.Status is not ("supported" or "transferable" or "unverified" or "confirmed_gap") ||
                !ValidText(item.ListingExcerpt, 900) || !ContainsExcerpt(listing, item.ListingExcerpt))
                throw new CareerToolException("Each qualification needs a valid status, importance, group, and excerpt from the current listing.",
                    "invalid_qualification", Fields: ["qualifications"]);
            var sources = item.Status == "unverified" && item.EvidenceIds is null or { Length: 0 }
                ? []
                : evidence.Resolve(item.EvidenceIds).Select(fact => "Candidate evidence: " + fact.Text).ToArray();
            AddClaim($"{item.Importance} job qualification: {item.Requirement}. Candidate assessment ({item.Status}): {item.Explanation}",
                [.. sources, "Job listing only: " + item.ListingExcerpt], checks, checkNumbers: false);
        }
        var assessmentSources = checks.SelectMany(check => check.Sources).Distinct(StringComparer.Ordinal).ToArray();
        checks.Add(new(analysis.Overview, assessmentSources));
    }

    private static void AddClaim(string text, string[] sources, List<CareerGroundedClaim> checks, bool checkNumbers = true, string field = "qualifications")
    {
        if (checkNumbers)
        {
            var sourceNumbers = Number().Matches(string.Join(' ', sources)).Select(match => match.Value).ToHashSet();
            if (Number().Matches(text).Any(match => !sourceNumbers.Contains(match.Value)))
                throw new CareerToolException("A cited source must support every numeric claim.", "unsupported_number", Fields: [field]);
        }
        checks.Add(new(text, sources));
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
