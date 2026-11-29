using System.Globalization;
using System.Text.RegularExpressions;
using JobPilot.Api.Models.Resume;

namespace JobPilot.Api.Services;

internal sealed record ResumeBudget(string Name, int MinWords, int MaxWords, int PrimaryBullets, int SecondaryBullets,
    int OlderBullets, int Skills, int ProjectLimit)
{
    public static ResumeBudget Resolve(string? format, bool shorter = false)
    {
        var budget = (format ?? "concise").Trim().ToLowerInvariant() switch
        {
            "concise" => new ResumeBudget("concise", 350, 500, 7, 3, 1, 15, 0),
            "standard" => new ResumeBudget("standard", 600, 850, 9, 5, 3, 21, 2),
            "detailed" => new ResumeBudget("detailed", 900, 1200, 11, 7, 4, 27, 3),
            _ => throw new ArgumentException("Choose Concise, Standard, or Detailed.")
        };
        return shorter ? new ResumeBudget("concise", 350, 400, 6, 2, 1, 12, 0) : budget;
    }
}

internal static partial class ResumeQualityValidator
{
    [GeneratedRegex(@"[\p{L}\p{N}#+]+(?:[-'’./][\p{L}\p{N}#+]+)*")]
    private static partial Regex WordPattern();
    [GeneratedRegex(@"^(?:core technologies|technologies|business impact|industrial integration|architecture\s*&\s*product design|erp systems)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingPattern();
    [GeneratedRegex(@"^(?:built|delivered|developed|designed|implemented|improved|reduced|maintained|deployed|tested|supported|integrated|created|led|resolved)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SourceAction();
    [GeneratedRegex(@"\b(?:related to|including|such as|for example|consists of|and|or|to|of|with)$", RegexOptions.IgnoreCase)]
    private static partial Regex FragmentEnding();
    [GeneratedRegex(@"\b(?:graduate|recent grad)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GraduateOpening();
    [GeneratedRegex(@"(?:^|\b(?:and|a)\s+)(?:hands.on\s+)?(?:technical|engineering|team)\s+lead\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadPositioning();
    [GeneratedRegex(@"\b(?<level>senior|principal|staff|director)\b(?=\s+(?:\w+\s+){0,3}(?:engineer|developer|architect|manager|consultant|analyst)\b)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SeniorPositioning();
    [GeneratedRegex(@"\b(?:results.driven|seasoned professional|proven track record|wide range of|passionate professional|highly motivated)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GenericIntroduction();

    public static int Words(string? text) => WordPattern().Matches(text ?? "").Count;

    public static bool IsStatement(string? text) => !string.IsNullOrWhiteSpace(text) &&
        Words(text) >= 5 && !HeadingPattern().IsMatch(text.Trim().TrimEnd('.', ':')) &&
        !text.TrimEnd().EndsWith(':') && !FragmentEnding().IsMatch(text.Trim().TrimEnd('.', ';', ',')) &&
        !text.Contains('\n') && !text.Contains('\r');

    public static bool IsUsableSource(string text) => IsStatement(text) ||
        Words(text) >= 2 && SourceAction().IsMatch(text.Trim()) && !text.TrimEnd().EndsWith(':');

    public static string Normalize(string value) =>
        string.Join(' ', WordPattern().Matches(value.ToLowerInvariant()).Select(match => match.Value));

    public static bool Redundant(string value, IEnumerable<string> prior)
    {
        var canonical = Normalize(value);
        var words = canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var existing in prior)
        {
            var other = Normalize(existing);
            if (canonical == other)
                return true;
            var previous = other.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var overlap = words.Intersect(previous).Count();
            if (words.Count >= 6 && previous.Count >= 6 && (double)overlap / (words.Count + previous.Count - overlap) >= 0.8)
                return true;
        }
        return false;
    }

    public static void ValidateSummary(IReadOnlyList<string> summary, string? professionalProfile, ResumeSummaryPlan plan,
        IEnumerable<string[]> sentenceCitations, List<string> errors, List<string> warnings)
    {
        if (summary.Count == 0)
            return;
        if (summary.Count is < 3 or > 4)
            warnings.Add("Aim for three or four concise summary sentences.");
        if (plan.HasEstablishedExperience && !plan.EducationLedRole && GraduateOpening().IsMatch(summary[0]))
            errors.Add("Open with supported professional experience for this role instead of positioning the candidate as a graduate.");
        var originals = Regex.Split(professionalProfile ?? "", @"[\r\n]+|(?<=[.!?])\s+")
            .Where(text => Words(text) >= 8).Select(Normalize).ToHashSet();
        if (summary.Select(Normalize).Any(originals.Contains))
            errors.Add("Write an original job-specific summary instead of repeating Master CV profile sentences.");

        var citations = sentenceCitations.ToArray();
        var citedIds = citations.SelectMany(ids => ids).ToHashSet(StringComparer.Ordinal);
        var cited = plan.Evidence.Where(fact => citedIds.Contains(fact.Id)).ToArray();
        var positioningEvidence = string.Join(' ', cited.Select(fact => fact.Role + " " + fact.Text));
        var level = SeniorPositioning().Match(summary[0]).Groups["level"].Value;
        if (level.Length > 0 && !Regex.IsMatch(positioningEvidence, $@"\b{Regex.Escape(level)}\b", RegexOptions.IgnoreCase))
            errors.Add("Cite verified professional evidence for the seniority claimed in the summary opening.");
        if (LeadPositioning().IsMatch(summary[0]) && !Regex.IsMatch(positioningEvidence,
                @"\b(?:lead|leader|leading|led|managed|supervised|manager)\b", RegexOptions.IgnoreCase))
            errors.Add("Cite verified leadership evidence for the summary opening.");
        var concreteIds = plan.Evidence.Where(fact => fact is { IsConcrete: true, IsRelevant: true })
            .Select(fact => fact.Id).ToHashSet(StringComparer.Ordinal);
        if (concreteIds.Count > 0)
        {
            if (!citedIds.Overlaps(concreteIds))
                warnings.Add("The summary does not cite the strongest available evidence for this position.");
            else if (summary.Count >= 3 && citations.Count(ids => ids.Any(concreteIds.Contains)) * 2 < summary.Count)
                warnings.Add("Connect more of the summary to the employer's priorities using specific work evidence.");
        }
        if (GenericIntroduction().IsMatch(string.Join(' ', summary)))
            warnings.Add("Replace generic summary language with a concrete responsibility, project, or achievement.");
    }

    public static ResumeQualityReport Validate(GeneratedResume resume, ResumeBudget budget, int[] roleCaps, int revision,
        List<string> errors, List<string> warnings, bool expectedContact, bool checkSummary = true, bool checkExperience = true)
    {
        var count = new[] { resume.FullName, resume.ProfessionalTitle, resume.ProfessionalSummary,
                resume.Email, resume.Phone, resume.Location, resume.LinkedIn }
            .Concat(resume.TechnicalSkills).Concat(resume.SkillCategories.Values.Distinct())
            .Concat(resume.Experiences.SelectMany(role => new[] { role.Company, role.Position, role.StartDate, role.EndDate }.Concat(role.Highlights)))
            .Concat(resume.Education).Concat(resume.Projects).Concat(resume.Certifications).Sum(Words);
        count += (Words(resume.ProfessionalSummary) > 0 ? 2 : 0) + (resume.TechnicalSkills.Count > 0 ? 2 : 0) +
            (resume.Experiences.Count > 0 ? 2 : 0) + (resume.Projects.Count > 0 ? 1 : 0) +
            (resume.Education.Count > 0 ? 1 : 0) + (resume.Certifications.Count > 0 ? 1 : 0);
        if (count > budget.MaxWords)
            errors.Add($"The draft has {count} words. Shorten it to {budget.MaxWords} or fewer.");
        else if (count < budget.MinWords)
            warnings.Add($"The draft is below the {budget.MinWords}-word target. Review whether more verified detail would help.");
        var summaryWords = Words(resume.ProfessionalSummary);
        if (checkSummary && summaryWords == 0)
            errors.Add("Write a professional summary supported by candidate evidence.");
        else if (checkSummary && summaryWords > 80)
            errors.Add("Shorten the professional summary to 80 words or fewer.");
        else if (checkSummary && summaryWords < 50)
            warnings.Add("The professional summary is below the 50-word target.");
        if (resume.Experiences.Count != roleCaps.Length)
            errors.Add("The resume must preserve every saved employment record.");
        for (var index = 0; checkExperience && index < resume.Experiences.Count && index < roleCaps.Length; index++)
        {
            var role = resume.Experiences[index];
            if (role.Highlights.Count > roleCaps[index])
                errors.Add($"Employment entry {index + 1} has too many bullets. Its limit is {roleCaps[index]}.");
            if (role.Highlights.Any(item => Words(item) > 35))
                errors.Add("Shorten each experience bullet to 35 words or fewer.");
            if (role.Highlights.Any(item => Words(item) < 15))
                warnings.Add("Some experience bullets are shorter than the 15-word target.");
            if (TryDate(role.StartDate, out var start) && TryDate(role.EndDate, out var end) && start > end)
                errors.Add($"Employment entry {index + 1} has an end date before its start date. Review the saved dates in Master CV.");
        }
        if (expectedContact && string.IsNullOrWhiteSpace(resume.Email) && string.IsNullOrWhiteSpace(resume.Phone) &&
            string.IsNullOrWhiteSpace(resume.LinkedIn))
            warnings.Add("No saved email, phone, or LinkedIn URL was available for the contact line.");
        if (resume.TechnicalSkills.Count == 0)
            warnings.Add("No verified skills were selected for the skills section.");
        return new(count, revision, warnings.Distinct().ToArray(), errors.Distinct().ToArray());
    }

    private static bool TryDate(string value, out DateTime date)
    {
        if (int.TryParse(value, out var year) && year is >= 1900 and <= 2100)
        {
            date = new DateTime(year, 1, 1);
            return true;
        }
        return DateTime.TryParseExact(value, ["MMM yyyy", "MMMM yyyy", "yyyy-MM", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);
    }
}
