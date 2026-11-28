using System.Text.Json;
using JobPilot.Api.Models;
using JobPilot.Api.Services;
using JobPilot.Api.Services.Ai;

namespace JobPilot.Tests;

public sealed class ResumeSummaryTests
{
    [Theory]
    [InlineData("Manufacturing Systems Engineer", "manufacturing", "Factory Trace")]
    [InlineData("Senior .NET Developer", ".NET", "Billing Gateway")]
    [InlineData("Software Architect", "architecture", "Platform Blueprint")]
    [InlineData("Warehouse Management Systems Engineer", "warehouse", "Stock Route")]
    [InlineData("Technical Lead", "leadership", "Release Rotation")]
    public void SameProfilePrioritizesDifferentVerifiedProjects(string title, string priority, string project)
    {
        var profile = Profile();
        var plan = ResumeSummaryPlanner.Create(title, null, Analysis(title, priority), profile);

        Assert.Equal(title, plan.TargetPosition);
        Assert.Equal(priority, plan.HiringPriorities[0], ignoreCase: true);
        Assert.Equal(project, plan.Evidence.First(fact => fact.IsConcrete).Project);
        Assert.All(plan.Evidence.Where(fact => fact.IsConcrete), fact => Assert.Equal(project, fact.Project));
        Assert.True(plan.HasEstablishedExperience);
        Assert.DoesNotContain(plan.Evidence, fact => fact.Kind == "professional profile" || fact.Text.Contains("Python"));
    }

    [Fact]
    public async Task WriterGetsJobPrioritiesAndVerifiedScaleInTheSameRequest()
    {
        var writer = new SummaryWriter();
        var result = await new ResumeGeneratorService(writer, new SkillNormalizer()).GenerateAsync(
            "Manufacturing Systems Engineer. Python preferred.", Profile(),
            analysis: Analysis("Manufacturing Systems Engineer", "manufacturing"));

        Assert.Equal(1, writer.Calls);
        Assert.Contains("four plants", result.ProfessionalSummary);
        Assert.Contains("Senior systems engineer", result.ProfessionalSummary);
        Assert.DoesNotContain("Python", result.ProfessionalSummary);
        Assert.DoesNotContain("warehouse", result.ProfessionalSummary, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(ResumeQualityValidator.Words(result.ProfessionalSummary), 50, 80);
        Assert.Empty(result.Quality!.Errors);
    }

    [Fact]
    public void ValidatorFlagsCopiedProfileUnsupportedPositioningAndWeakEvidence()
    {
        var profile = Profile();
        var plan = ResumeSummaryPlanner.Create("Manufacturing Systems Engineer", null,
            Analysis("Manufacturing Systems Engineer", "manufacturing"), profile);
        var errors = new List<string>();
        var warnings = new List<string>();
        ResumeQualityValidator.ValidateSummary(
            ["Recent graduate and principal software engineer with a proven track record in delivery.", profile.Summary],
            profile.Summary, plan, [], errors, warnings);

        Assert.Contains(errors, message => message.Contains("graduate"));
        Assert.Contains(errors, message => message.Contains("seniority"));
        Assert.Contains(errors, message => message.Contains("repeating"));
        Assert.Contains(warnings, message => message.Contains("strongest"));
        Assert.Contains(warnings, message => message.Contains("generic"));
    }

    [Fact]
    public void GraduatePositioningCanBeAppropriateForAGraduateRole()
    {
        var profile = Profile();
        var plan = ResumeSummaryPlanner.Create("Graduate Software Engineer", "Graduate Software Engineer", null, profile);
        var errors = new List<string>();
        ResumeQualityValidator.ValidateSummary(["Computer science graduate who develops tools for delivery teams."],
            profile.Summary, plan, [], errors, []);
        Assert.Empty(errors);
    }

    private static JobMatchResult Analysis(string title, string priority) => new()
    {
        JobTitle = title,
        Requirements =
        [
            new() { Skill = priority, Critical = true },
            new() { Skill = "Python", Importance = "preferred" }
        ]
    };

    private static CandidateProfile Profile() => new()
    {
        FullName = "Synthetic Candidate",
        ProfessionalTitle = "Senior systems engineer",
        Summary = "Broad software experience across commercial systems and multiple unrelated technical domains.",
        Experiences =
        [
            new() { Company = "Example Systems", Position = "Senior systems engineer", StartDate = "2018", EndDate = "Present" }
        ],
        ProjectDetails =
        [
            Project("Factory Trace", "Deployed manufacturing traceability across four plants, connected line sensors, and tested trace reports with operators."),
            Project("Billing Gateway", "Developed .NET billing services and automated validation for customer invoices."),
            Project("Platform Blueprint", "Designed the architecture of a modular application platform and documented tenant boundaries."),
            Project("Stock Route", "Created warehouse picking workflows and introduced scan validation for stock movement."),
            Project("Release Rotation", "Led release planning and coached engineers through incident reviews and handoffs.")
        ]
    };

    private static ProfileProject Project(string name, string description) =>
        new() { Name = name, Employer = "Example Systems", Description = description };

    private sealed class SummaryWriter : IAiModelProvider
    {
        public int Calls { get; private set; }
        public Task<AiAssistantMessage> GenerateAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            using var data = JsonDocument.Parse(Assert.IsType<AiUserMessage>(Assert.Single(request.History)).Text);
            var plan = data.RootElement.GetProperty("summaryPlan");
            Assert.Equal("manufacturing", plan.GetProperty("hiringPriorities")[0].GetString());
            var evidence = plan.GetProperty("evidence").EnumerateArray().ToArray();
            var factory = evidence.First(item => item.GetProperty("text").GetString()!.Contains("four plants"));
            var id = factory.GetProperty("id").GetString();
            var role = evidence.First(item => item.GetProperty("text").GetString() == "Senior systems engineer").GetProperty("id").GetString();
            var generalId = data.RootElement.GetProperty("evidence").EnumerateArray()
                .First(item => item.GetProperty("text").GetString()!.Contains("four plants")).GetProperty("id").GetString();
            object Statement(string text, params string?[] evidenceIds) => new { text, evidenceIds };
            return Task.FromResult(new AiAssistantMessage(JsonSerializer.Serialize(new
            {
                headline = Statement("Manufacturing traceability engineer", generalId),
                summary = new[]
                {
                    Statement("Senior systems engineer who deployed Factory Trace across four plants, helping operators follow production activity through traceability reports.", id, role),
                    Statement("Connects line sensors with manufacturing software so shop-floor teams can see the information needed to track production activity.", id),
                    Statement("Tests traceability reports with operators to check that production information is usable in day-to-day work.", id)
                },
                selectedSkills = Array.Empty<string>(),
                experience = new[]
                {
                    new { roleIndex = 0, text = "Delivered traceability tooling for operating plants and validated reporting with the teams who use it.", evidenceIds = new[] { generalId } }
                },
                projects = Array.Empty<object>()
            }), []));
        }
    }
}
