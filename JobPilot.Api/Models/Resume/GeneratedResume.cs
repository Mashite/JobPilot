
namespace JobPilot.Api.Models.Resume;

public class GeneratedResume
{
    public string FullName { get; set; } = "";
    public string ProfessionalTitle { get; set; } = "";
    public string ProfessionalSummary { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Location { get; set; }
    public string? LinkedIn { get; set; }
    public string? Format { get; set; }
    public bool IncludeContact { get; set; } = true;
    public string? TargetJobTitle { get; set; }
    public string? TargetEmployer { get; set; }
    public Dictionary<string, string> SkillCategories { get; set; } = [];
    public Dictionary<string, string[]> SupportingEvidence { get; set; } = [];
    public ResumeQualityReport? Quality { get; set; }

    public List<string> TechnicalSkills { get; set; } = [];

    public List<ResumeExperience> Experiences { get; set; } = [];

    public List<string> Projects { get; set; } = [];

    public List<string> Education { get; set; } = [];
    public List<string> Certifications { get; set; } = [];
}

public sealed record ResumeQualityReport(int WordCount, int RevisionCount, IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors);

public class ResumeExperience
{
    public string Company { get; set; } = "";
    public string Position { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string EndDate { get; set; } = "";

    public List<string> Highlights { get; set; } = [];
}
