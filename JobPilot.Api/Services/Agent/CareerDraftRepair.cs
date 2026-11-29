namespace JobPilot.Api.Services.Agent;

internal sealed record CareerPendingDraft(Guid Id, CareerResumeDraft Content, Guid? ResumeId, CareerToolError? Error = null)
{
    public static readonly string[] Sections = ["headline", "summary", "skills", "experience", "projects", "format", "targetTitle", "targetEmployer"];

    public string[] RepairableFields => Error?.Fields.Select(path => path.Split('.')[0])
        .Where(Sections.Contains).Distinct(StringComparer.Ordinal).ToArray() ?? [];

    public CareerResumeDraft Apply(CareerResumeRepair repair)
    {
        if (repair.Fields is not { Length: > 0 } || repair.Changes is null ||
            repair.Fields.Distinct(StringComparer.Ordinal).Count() != repair.Fields.Length ||
            repair.Fields.Any(field => !RepairableFields.Contains(field, StringComparer.Ordinal)))
            throw new CareerToolException("Select only the affected draft sections listed in the validation error.", "invalid_repair_scope", Fields: ["fields"]);
        bool Includes(string field) => repair.Fields.Contains(field, StringComparer.Ordinal);
        var changes = repair.Changes;
        if (changes.Headline is not null && !Includes("headline") || changes.Summary is not null && !Includes("summary") ||
            changes.Skills is not null && !Includes("skills") || changes.Experience is not null && !Includes("experience") ||
            changes.Projects is not null && !Includes("projects") || changes.Format is not null && !Includes("format") ||
            changes.TargetTitle is not null && !Includes("targetTitle") || changes.TargetEmployer is not null && !Includes("targetEmployer"))
            throw new CareerToolException("Set fields outside the selected repair sections to null.", "invalid_repair_scope", Fields: ["changes"]);
        return Content with
        {
            Headline = Includes("headline") ? changes.Headline : Content.Headline,
            Summary = Includes("summary") ? changes.Summary : Content.Summary,
            Skills = Includes("skills") ? changes.Skills : Content.Skills,
            Experience = Includes("experience") ? changes.Experience : Content.Experience,
            Projects = Includes("projects") ? changes.Projects : Content.Projects,
            Format = Includes("format") ? changes.Format : Content.Format,
            TargetTitle = Includes("targetTitle") ? changes.TargetTitle : Content.TargetTitle,
            TargetEmployer = Includes("targetEmployer") ? changes.TargetEmployer : Content.TargetEmployer
        };
    }

    public CareerResumeDraft Preview()
    {
        var fields = RepairableFields;
        return new(fields.Contains("headline") ? Content.Headline : null, fields.Contains("summary") ? Content.Summary : null,
            fields.Contains("skills") ? Content.Skills : null, fields.Contains("experience") ? Content.Experience : null,
            fields.Contains("projects") ? Content.Projects : null, fields.Contains("format") ? Content.Format : null,
            fields.Contains("targetTitle") ? Content.TargetTitle : null, fields.Contains("targetEmployer") ? Content.TargetEmployer : null);
    }

    public static IEnumerable<string> Citations(CareerResumeDraft draft) =>
        (draft.Headline?.EvidenceIds ?? []).Concat(draft.Summary?.EvidenceIds ?? [])
            .Concat((draft.Skills ?? []).SelectMany(skill => skill?.EvidenceIds ?? []))
            .Concat((draft.Experience ?? []).SelectMany(role => role?.Highlights ?? []).SelectMany(item => item?.EvidenceIds ?? []))
            .Concat((draft.Projects ?? []).SelectMany(item => item?.EvidenceIds ?? []));
}
