using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using JobPilot.Api.Models;
using JobPilot.Api.Models.Resume;
using JobPilot.Api.Services;
using JobPilot.Api.Services.Ai;

namespace JobPilot.Tests;

public sealed class ResumeGenerationV2Tests
{
    [Fact]
    public async Task ConciseManufacturingDraftRewritesEvidenceAndPreservesChronology()
    {
        var provider = new BenchmarkWriter();
        var profile = Profile();
        var draft = await Generate(provider, profile);

        Assert.Equal("concise", draft.Format);
        Assert.InRange(draft.Quality!.WordCount, 350, 500);
        Assert.InRange(ResumeQualityValidator.Words(draft.ProfessionalSummary), 50, 80);
        Assert.Empty(draft.Quality.Errors);
        Assert.Equal(0, draft.Quality.RevisionCount);
        Assert.NotEqual(profile.Summary, draft.ProfessionalSummary);
        Assert.Contains("Manufacturing", draft.ProfessionalTitle);
        Assert.Equal(["C#", ".NET", "MES", "Andon", "PLC", "ERP"], draft.TechnicalSkills);
        Assert.Equal("Systems integration", draft.SkillCategories["PLC"]);
        Assert.Equal("Industry systems", draft.SkillCategories["MES"]);
        Assert.Equal(profile.Email, draft.Email);
        Assert.Equal(profile.LinkedIn, draft.LinkedIn);
        Assert.Equal(profile.Education, draft.Education);
        Assert.Equal(profile.Experiences.Select(entry => (entry.Company, entry.Position, entry.StartDate, entry.EndDate)),
            draft.Experiences.Select(entry => (entry.Company, entry.Position, entry.StartDate, (string?)entry.EndDate)));
        Assert.Equal(7, draft.Experiences[0].Highlights.Count);
        Assert.All(draft.Experiences[0].Highlights, bullet => Assert.InRange(ResumeQualityValidator.Words(bullet), 15, 35));
        Assert.Equal("Developed C# and .NET applications that brought MES and Andon workflows together across five factories, supporting consistent production visibility and local plant operations.", draft.Experiences[0].Highlights[0]);
        Assert.Empty(draft.Projects);
        Assert.NotEmpty(draft.SupportingEvidence);
        var prompt = Assert.Single(provider.Prompts);
        Assert.DoesNotContain(profile.FullName, prompt);
        Assert.DoesNotContain(profile.Email!, prompt);
    }

    [Fact]
    public async Task StandardAllowsMoreDetailAndContactCanBeExcluded()
    {
        var provider = new BenchmarkWriter();
        var draft = await Generate(provider, Profile(), "standard", includeContact: false);
        using var request = JsonDocument.Parse(Assert.Single(provider.Prompts));
        Assert.Equal(850, request.RootElement.GetProperty("maximumWords").GetInt32());
        Assert.Equal(9, request.RootElement.GetProperty("roles")[0].GetProperty("maxBullets").GetInt32());
        Assert.Equal("standard", draft.Format);
        Assert.Null(draft.Email);
        Assert.Null(draft.Phone);
        Assert.Null(draft.Location);
        Assert.Null(draft.LinkedIn);
        Assert.Equal(4, draft.Experiences.Count);
    }

    [Theory]
    [InlineData("over_budget")]
    [InlineData("too_many_bullets")]
    [InlineData("unsupported")]
    [InlineData("wrong_metric")]
    [InlineData("wrong_role")]
    [InlineData("invalid_id")]
    [InlineData("heading")]
    public async Task InvalidDraftGetsOneRevision(string issue)
    {
        var provider = new BenchmarkWriter { Issue = issue };
        var draft = await Generate(provider, Profile());
        Assert.Equal(2, provider.Prompts.Count);
        using var revised = JsonDocument.Parse(provider.Prompts[1]);
        Assert.NotEmpty(revised.RootElement.GetProperty("correction").EnumerateArray());
        Assert.Equal(1, draft.Quality!.RevisionCount);
        Assert.Empty(draft.Quality.Errors);
        Assert.DoesNotContain(draft.Experiences.SelectMany(role => role.Highlights), line =>
            line.Contains("Python", StringComparison.OrdinalIgnoreCase) || line.Contains("250", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedRevisionSurfacesValidationError()
    {
        var provider = new BenchmarkWriter { Issue = "unsupported", KeepIssue = true };
        var error = await Assert.ThrowsAsync<AiProviderException>(() => Generate(provider, Profile()));
        Assert.Equal(2, provider.Prompts.Count);
        Assert.Contains("unsupported", error.Message);
    }

    [Fact]
    public async Task DocxRendersOnlyApprovedContentWithLetterLayoutAndLinks()
    {
        var draft = await Generate(new BenchmarkWriter(), Profile());
        using var document = WordprocessingDocument.Open(new MemoryStream(new WordDocumentService().Generate(draft)), false);
        var main = document.MainDocumentPart!;
        var body = main.Document!.Body!;
        var layout = body.GetFirstChild<SectionProperties>()!.GetFirstChild<PageSize>()!;
        Assert.Equal(12240U, layout.Width!.Value);
        Assert.Equal(15840U, layout.Height!.Value);
        Assert.Empty(body.Descendants<Table>());
        Assert.NotEmpty(body.Descendants<NumberingProperties>());
        Assert.Equal(2, main.HyperlinkRelationships.Count());
        Assert.DoesNotContain("Python", body.InnerText);
        Assert.DoesNotContain(draft.SupportingEvidence.Values.SelectMany(ids => ids).First(), body.InnerText);
        Assert.Empty(new OpenXmlValidator().Validate(document));
    }

    internal static Task<GeneratedResume> BenchmarkAsync() => Generate(new BenchmarkWriter(), Profile());

    private static Task<GeneratedResume> Generate(BenchmarkWriter writer, CandidateProfile profile, string? format = null,
        bool includeContact = true) => new ResumeGeneratorService(writer, new SkillNormalizer()).GenerateAsync(
        "Manufacturing systems engineer. Build MES and Andon workflows and integrate PLC and ERP systems. Python and EAM are preferred.",
        profile, format: format, includeContact: includeContact, targetJobTitle: "Manufacturing Systems Engineer");

    private static CandidateProfile Profile() => new()
    {
        FullName = "Synthetic Engineer",
        ProfessionalTitle = "Application Engineer",
        Email = "engineer@example.test", Phone = "555 0100", Location = "Example City",
        LinkedIn = "https://www.linkedin.com/in/example",
        Summary = "Manufacturing software and technical operations experience across enterprise systems.",
        TechnicalSkills = ["C#", ".NET", "MES", "Andon", "PLC", "ERP"],
        Education = ["Bachelor of Science, Software Engineering · Example University"],
        Experiences =
        [
            Role("Forge Software", "Senior Application Engineer", "2019", "Present",
                "Implemented manufacturing applications using C# and .NET to bring MES and Andon workflows together in 5 factories. Each deployment retained local process controls.",
                "Designed reusable manufacturing process templates so plant teams could configure production rules while continuing to use a common application framework.",
                "Connected PLC telemetry to production monitoring, validating timestamps and signals during commissioning to improve the quality of plant operational data.",
                "Integrated operational records with ERP interfaces to transfer manufacturing data between production software and enterprise operations.",
                "Coordinated requirements gathering with plant users, created acceptance checks, tested changes, and supported deployment and troubleshooting after release.",
                "Documented the production support procedures used by engineers to investigate application behavior, validate factory data, and make controlled changes.",
                "Reviewed release changes with plant operations and IT staff and traced defects found during user testing before deployment."),
            Role("Warehouse Systems", "Software Engineer", "2014", "2016",
                "Maintained enterprise logistics applications and translated warehouse process needs into changes that supported daily operations.",
                "Worked with technical teams to test warehouse software and prepare deployment changes for operational users."),
            Role("Tracking Systems", "Application Developer", "2010", "2013",
                "Designed relational data storage for a vehicle tracking application and implemented reliable background processing."),
            Role("Public Services Software", "Developer", "2006", "2009",
                "Developed operational billing software and implemented reporting workflows for administrative staff.")
        ],
        ProjectDetails = [new() { Name = "Factory workflow platform", Employer = "Forge Software",
            Description = "Designed reusable manufacturing process templates so plant teams could configure production rules while continuing to use a common application framework." }]
    };

    private static WorkExperience Role(string company, string title, string start, string end, params string[] facts) => new()
    {
        Company = company, Position = title, StartDate = start, EndDate = end, Responsibilities = facts.ToList()
    };

    private sealed class BenchmarkWriter : IAiModelProvider
    {
        public List<string> Prompts { get; } = [];
        public string? Issue { get; init; }
        public bool KeepIssue { get; init; }

        public Task<AiAssistantMessage> GenerateAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var prompt = Assert.IsType<AiUserMessage>(Assert.Single(request.History)).Text;
            Prompts.Add(prompt);
            using var json = JsonDocument.Parse(prompt);
            var evidence = json.RootElement.GetProperty("evidence").EnumerateArray().ToArray();
            string Id(string phrase) => evidence.First(item => item.GetProperty("text").GetString()!.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                .GetProperty("id").GetString()!;
            object Fact(string text, params string[] ids) => new { text, evidenceIds = ids };
            object Bullet(int roleIndex, string text, string id) => new { roleIndex, text, evidenceIds = new[] { id } };
            var manufacturing = Id("Implemented manufacturing");
            var templates = Id("Designed reusable");
            var telemetry = Id("Connected PLC");
            var integration = Id("Integrated operational");
            var lifecycle = Id("Coordinated requirements");
            var support = Id("Documented the production");
            var warehouse = Id("Maintained enterprise logistics");
            var text = "Developed C# and .NET applications that brought MES and Andon workflows together across five factories, supporting consistent production visibility and local plant operations.";
            var firstId = manufacturing;
            var failure = Prompts.Count == 1 || KeepIssue ? Issue : null;
            switch (failure)
            {
                case "unsupported": text = "Built Python manufacturing monitoring solutions for plant users working across several production environments."; break;
                case "wrong_metric": text = "Delivered manufacturing software that supported five engineers while improving visibility across the production environment."; break;
                case "wrong_role": firstId = warehouse; break;
                case "invalid_id": firstId = "not-supplied"; break;
                case "heading": text = "Architecture & Product Design"; break;
            }
            var bullets = new List<object>
            {
                Bullet(0, text, firstId),
                Bullet(0, "Architected common configuration templates to accommodate plant-specific manufacturing rules and preserve a shared software foundation across deployments without duplicating application logic.", templates),
                Bullet(0, "Integrated PLC signals with shop-floor monitoring tools and checked source timestamps during commissioning to support reliable production data for plant operations.", telemetry),
                Bullet(0, "Connected manufacturing records to ERP interfaces so operational information could move between shop-floor applications and enterprise systems used for production coordination.", integration),
                Bullet(0, "Translated plant user needs into requirements and acceptance checks, then tested changes and helped prepare releases for controlled production deployment.", lifecycle),
                Bullet(0, "Established production support documentation that helped technical staff inspect application behavior, validate factory data, and troubleshoot deployed software during ongoing operations.", support),
                Bullet(0, "Collaborated with plant operations and IT staff during release reviews, tracing defects found in user testing and sharing the results before production deployment.", Id("Reviewed release changes")),
                Bullet(1, "Maintained business-critical warehouse applications and used operational feedback to guide software changes that aligned with daily logistics processes.", warehouse),
                Bullet(1, "Partnered with technical teams on warehouse application testing and prepared release changes for the staff who relied on those workflows.", Id("Worked with technical teams")),
                Bullet(2, "Designed relational storage and built background processes that supported ingestion and handling of data for a vehicle tracking application.", Id("Designed relational data")),
                Bullet(3, "Developed billing applications and reporting workflows that helped administrative users work with day-to-day operational information.", Id("Developed operational billing"))
            };
            bullets.Add(bullets[1]); // Duplicate content must not appear twice.
            if (failure == "too_many_bullets")
            {
                bullets.Add(Bullet(0, "Prepared focused implementation changes around validation, application delivery, and the operation of systems used by production teams.", lifecycle));
                bullets.Add(Bullet(0, "Adapted process templates to improve how plant teams configured production rules and handled changes to local manufacturing operations.", templates));
            }
            var summary = new List<object>
            {
                Fact("Manufacturing software engineer with experience connecting plant workflows, enterprise data, and industrial signals through applications developed and supported in operating facilities.", manufacturing, telemetry, integration),
                Fact("Builds maintainable solutions for production teams by aligning requirements, acceptance checks, deployment preparation, and post-release troubleshooting with the needs of plant users.", lifecycle, support),
                Fact("Brings a systems perspective to manufacturing integration, with practical experience linking production monitoring and enterprise interfaces to day-to-day operational processes.", telemetry, integration)
            };
            if (failure == "over_budget")
                summary.Add(Fact(string.Join(" ", Enumerable.Repeat("additional engineering context", 150)), templates));
            return Task.FromResult(new AiAssistantMessage(JsonSerializer.Serialize(new
            {
                headline = Fact("Manufacturing Systems Engineer | MES, C#/.NET and Plant Integration", manufacturing),
                summary,
                selectedSkills = new[] { "C#", "c sharp", ".NET", "MES", "Andon", "PLC", "ERP", "Python", "EAM" },
                experience = bullets,
                projects = Array.Empty<object>()
            }), []));
        }
    }
}
