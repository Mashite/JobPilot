using System.Text.Json;
using System.Text.RegularExpressions;
using JobPilot.Api.Models;

namespace JobPilot.Api.Services.Agent;

internal sealed record CareerEvidenceItem(string Id, string Section, string Text, bool Verified, int? RoleIndex,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ReferenceId = null);
internal sealed record CareerEvidencePage(IReadOnlyList<CareerEvidenceItem> Items, int? NextOffset);

internal sealed class CareerAgentEvidence
{
    private readonly List<CareerEvidenceItem> items = [];
    private readonly Dictionary<string, CareerEvidenceItem> byId;
    private readonly Dictionary<string, string> persistent = new(StringComparer.Ordinal);
    private readonly HashSet<string> supplied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> structuredText = new(StringComparer.Ordinal);
    private readonly HashSet<string> identities = new(StringComparer.Ordinal);

    public CareerAgentEvidence(CandidateProfile profile, int pageSize)
    {
        void Add(string section, string? text, bool verified = true, int? role = null, bool imported = false)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            foreach (var contact in new[] { profile.FullName, profile.Email, profile.Phone, profile.LinkedIn, profile.GitHub })
            {
                if (!string.IsNullOrWhiteSpace(contact) && contact.Length >= 3)
                    text = text.Replace(contact, "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
            text = Regex.Replace(text, @"[^\s@]+@[^\s@]+\.[^\s@]+", "[redacted]");
            section = section[..Math.Min(section.Length, 200)];
            var id = "cv-" + JobRequirementCache.Key($"{section}\n{role}\n{verified}\n{text}");
            // Keep long paragraphs addressable without dropping the remainder.
            for (var offset = 0; offset < text.Length;)
            {
                var end = Math.Min(offset + pageSize, text.Length);
                if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
                    end--;
                var persistentId = $"{id}-{offset}";
                if (identities.Add(persistentId))
                {
                    var alias = $"e{items.Count + 1}";
                    var excerpt = text[offset..end];
                    var reference = imported ? structuredText.GetValueOrDefault(excerpt.Trim()) : null;
                    items.Add(new(alias, section, reference is null ? excerpt : "", verified, role, reference));
                    persistent.Add(alias, persistentId);
                    if (!imported && verified)
                        structuredText.TryAdd(excerpt.Trim(), alias);
                }
                offset = end;
            }
        }

        Add("Professional title", profile.ProfessionalTitle);
        Add("Professional profile", profile.Summary);
        foreach (var strength in profile.CoreStrengths ?? [])
            Add("Core strengths", strength);
        foreach (var skill in profile.TechnicalSkills ?? [])
            Add("Skills", skill);
        foreach (var language in profile.Languages ?? [])
            Add("Languages", language);
        foreach (var (role, index) in (profile.Experiences ?? []).Select((role, index) => (role, index)))
        {
            var heading = $"Employment / {role.Company} / {role.Position}";
            Add(heading, Format(role.Position, role.Company, role.StartDate, role.IsCurrentPosition ? "Present" : role.EndDate), role: index);
            foreach (var text in role.Responsibilities ?? [])
                Add(heading + " / Responsibilities", text, role: index);
            foreach (var text in role.Achievements ?? [])
                Add(heading + " / Achievements", text, role: index);
            foreach (var text in role.Technologies ?? [])
                Add(heading + " / Tools and methods", text, role: index);
        }
        foreach (var project in profile.ProjectDetails ?? [])
        {
            var heading = "Projects / " + project.Name;
            Add(heading, Format(project.Name, project.Employer, project.Description));
            foreach (var text in project.Achievements ?? [])
                Add(heading + " / Achievements", text);
            foreach (var text in project.Technologies ?? [])
                Add(heading + " / Tools and methods", text);
        }
        foreach (var entry in profile.Projects ?? [])
            Add("Projects", entry);
        foreach (var entry in Education(profile))
            Add("Education", entry);
        foreach (var entry in Certifications(profile))
            Add("Certifications", entry);
        foreach (var entry in profile.CareerEvidence ?? [])
        {
            var verified = entry.Verification is EvidenceVerification.ImportConfirmed or EvidenceVerification.ManuallyConfirmed;
            var roles = (profile.Experiences ?? []).Select((role, index) => (role, index)).Where(item =>
                !string.IsNullOrWhiteSpace(entry.Employer) && string.Equals(entry.Employer, item.role.Company, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            Add("Candidate evidence / " + entry.SourceSection,
                Format(entry.OriginalName, entry.Employer, entry.Project, entry.ExperienceScope, entry.SourceExcerpt,
                    entry.ConfirmedExperienceMonths is int months ? $"{months} months" : null), verified,
                roles.Length == 1 && entry.ExperienceScope != "personal_project" ? roles[0].index : null);
        }
        ProfileCount = items.Count;
        HasVerifiedCareerContent = items.Any(item => item.Verified && item.Section != "Professional title");
        foreach (var section in profile.ImportReviewSections ?? [])
        {
            // Imported review text provides discovery context. Only the confirmed profile projection supports saved facts.
            foreach (var line in section.Lines ?? [])
                Add("Imported sections / " + section.Heading, line, verified: false, imported: true);
        }
        byId = items.DistinctBy(item => item.Id).ToDictionary(item => item.Id, StringComparer.Ordinal);
    }

    public int ProfileCount { get; }
    public bool HasVerifiedCareerContent { get; }
    public int Count => items.Count;

    public CareerEvidencePage ReadOverview(int limit)
    {
        var structured = items.Take(ProfileCount);
        var selected = structured.GroupBy(item => item.Section)
            .Select(group => group.First()).Concat(structured).DistinctBy(item => item.Id);
        return ReadPage(selected, 0, limit, includePreviouslyRead: false) with { NextOffset = null };
    }

    public CareerEvidencePage Read(int offset, int limit, string? focus = null)
    {
        var filtered = focus is null ? items : items.Where(item => item.Id.Equals(focus, StringComparison.OrdinalIgnoreCase) ||
            item.Section.Contains(focus, StringComparison.OrdinalIgnoreCase) || item.Text.Contains(focus, StringComparison.OrdinalIgnoreCase));
        return ReadPage(filtered.Skip(offset), offset, limit, includePreviouslyRead: focus is not null);
    }

    public CareerEvidenceItem[] ForRepair(IEnumerable<string> ids, int limit) =>
        ReadPage(ids.Where(id => id is not null && supplied.Contains(id)).Distinct(StringComparer.Ordinal).Select(id => byId[id]),
            0, limit, includePreviouslyRead: true).Items.ToArray();

    public string[] PersistentIds(IEnumerable<string> ids) => ids.Select(id => persistent[id]).ToArray();

    private CareerEvidencePage ReadPage(IEnumerable<CareerEvidenceItem> candidates, int offset, int limit, bool includePreviouslyRead)
    {
        var page = new List<CareerEvidenceItem>();
        var size = 64;
        foreach (var item in candidates)
        {
            if (!includePreviouslyRead && supplied.Contains(item.Id))
            {
                offset++;
                continue;
            }
            var length = JsonSerializer.SerializeToElement(item, JsonSerializerOptions.Web).GetRawText().Length + 1;
            if (size + length > limit)
                return new(page, offset);
            size += length;
            supplied.Add(item.Id);
            page.Add(item);
            offset++;
        }
        return new(page, null);
    }

    public CareerEvidenceItem[] Resolve(string[]? ids, int? roleIndex = null, string field = "evidenceIds", string? statement = null)
    {
        if (ids is null || ids.Length is < 1 or > 8 || ids.Any(id => id is null || !supplied.Contains(id)) ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new CareerToolException("Cite one to eight distinct evidence IDs returned by a context tool in this turn.",
                "invalid_evidence_ids", Fields: [field], Recovery: "Use the IDs already returned by a candidate context tool.",
                Issues: [CareerGrounding.Issue(field, ids, "invalid_evidence_ids", "Use distinct references from this turn's candidate evidence.", statement)]);
        var facts = ids.Select(id => byId[id]).ToArray();
        if (facts.Any(fact => !fact.Verified || roleIndex is not null && fact.RoleIndex != roleIndex))
            throw new CareerToolException("Use verified evidence from the relevant employment entry for this claim.",
                "evidence_scope_mismatch", Fields: [field], Recovery: "Use a verified ID that matches the item's role index.",
                Issues: [CareerGrounding.Issue(field, ids, "evidence_scope_mismatch", "The evidence was unverified or from a different employment entry.", statement)]);
        return facts;
    }

    public static List<string> Education(CandidateProfile profile) =>
        profile.EducationDetails is { Count: > 0 } education
            ? education.Select(entry => Format(entry.Degree, entry.Institution, entry.GraduationDate, entry.Details)).ToList()
            : [.. profile.Education ?? []];

    public static List<string> Certifications(CandidateProfile profile) =>
        (profile.Certifications ?? []).Select(entry => Format(entry.Name, entry.Issuer, entry.Date)).ToList();

    private static string Format(params string?[] values) =>
        string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));
}

internal sealed record CareerToolError(string Code, string Message, bool Retryable, string[] Fields,
    string? Prerequisite = null, string? Recovery = null, CareerToolLimit? Limit = null, CareerClaimIssue[]? Issues = null);

internal sealed record CareerToolLimit(int Maximum, int Actual, string Unit);

internal sealed class CareerToolException(string message, string code = "validation_failed", bool Retryable = true,
    string[]? Fields = null, string? Prerequisite = null, string? Recovery = null, CareerToolLimit? Limit = null,
    CareerClaimIssue[]? Issues = null) : Exception(message)
{
    public CareerToolError Error { get; } = new(code, message, Retryable, Fields ?? [], Prerequisite, Recovery, Limit, Issues);
}
