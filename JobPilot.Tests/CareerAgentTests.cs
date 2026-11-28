using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using JobPilot.Api.Data;
using JobPilot.Api.Endpoints;
using JobPilot.Api.Models;
using JobPilot.Api.Models.Resume;
using JobPilot.Api.Services;
using JobPilot.Api.Services.Agent;
using JobPilot.Api.Services.Ai;
using JobPilot.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobPilot.Tests;

public sealed class CareerAgentTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static TheoryData<string, string, string, string, bool> Professions => new()
    {
        { "Software Engineer", "Maintained accessibility features in a scheduling application.", "Accessible product development", "Accessibility maintenance", true },
        { "Teacher", "Designed formative assessments for a mixed-age classroom.", "Classroom assessment", "Formative assessment", true },
        { "Medical Professional", "Documented medication reconciliation during a supervised placement.", "Supervised clinical practice", "Medication reconciliation", false },
        { "Accountant", "Reconciled intercompany balances for the monthly close.", "Financial operations", "Intercompany reconciliation", true },
        { "Architect", "Coordinated facade mock-up reviews with project consultants.", "Design coordination", "Facade mock-up review", true },
        { "Acoustic Archive Rehousing Technician", "Rehoused lacquer discs in inert sleeves and documented groove condition.", "Sound carrier preservation", "Lacquer disc rehousing", false }
    };

    [Theory]
    [MemberData(nameof(Professions))]
    public async Task SameToolsPreserveArbitraryCategoriesThroughSaveRevisionEditorAndExport(string profession, string fact,
        string label, string skill, bool employed)
    {
        var profile = Profile(profession, fact, employed);
        var listing = $"Role: {profession}. Required: {skill}. Preferred: Additional training.";
        await using var app = await CareerTestApp.StartAsync(profile);
        app.Provider.Next = request =>
        {
            var evidence = ToolResult(request, "read_master_cv");
            if (evidence is not { } context)
                return Calls(Call("read_master_cv", new { offset = 0 }), Call("get_job_description", new { offset = 0 }));
            Assert.False(context.GetProperty("originalDocumentAvailable").GetBoolean());
            Assert.True(context.GetProperty("importedSectionsAvailable").GetBoolean());
            Assert.Contains("Unusual archival heading", context.GetRawText());
            Assert.Contains("User-confirmed context", context.GetRawText());
            Assert.DoesNotContain("private@example.invalid", context.GetRawText());
            Assert.Equal(JsonValueKind.Null, context.GetProperty("page").GetProperty("nextOffset").ValueKind);
            Assert.Contains(skill, ToolResult(request, "get_job_description")!.Value.GetProperty("text").GetString());
            if (ToolResult(request, "save_resume") is not null)
                return Answer("The tailored resume is saved.");
            var titleId = FindEvidence(context, profession);
            var factId = FindEvidence(context, fact);
            return Calls(Call("save_resume", new CareerResumeDraft(new(profession, [titleId]), new(fact, [factId]),
                [new(skill, label, [factId])], employed ? [new(0, [new(fact, [factId])])] : null, null,
                "concise", profession, null)));
        };
        var conversation = Guid.NewGuid();
        var initialOperation = Guid.NewGuid();
        var initialRequest = new CareerAgentRequest("Create a tailored one-page resume.", listing, "concise", false, []);
        var first = await app.Send(conversation, initialOperation, initialRequest);
        Assert.Null(first.Error);
        Assert.Equal(1, first.Resume!.Version);
        var original = await app.Resume(first.Resume.ResumeId);
        Assert.Equal(label, original.SkillCategories[skill]);
        Assert.Equal(employed ? 1 : 0, original.Experiences.Count);
        Assert.Equal(employed ? "2021" : null, original.Experiences.FirstOrDefault()?.StartDate);
        Assert.Null(original.Email);
        Assert.Equal(["read_master_cv", "get_job_description", "save_resume"], app.Provider.Executed);
        Assert.Equal(initialOperation, (await app.Send(conversation, initialOperation, initialRequest)).Id);
        Assert.Equal(4, app.Provider.Calls);

        app.Provider.Next = request =>
        {
            var resume = ToolResult(request, "get_resume");
            if (resume is null)
                return Calls(Call("get_resume", new { version = (int?)null }), Call("get_candidate_profile", new { offset = 0 }));
            if (ToolResult(request, "save_resume_revision") is not null)
                return Answer("The summary is revised.");
            var evidence = ToolResult(request, "get_candidate_profile")!.Value;
            var changes = new CareerResumeDraft(null, new($"{skill}. {fact}", [FindEvidence(evidence, fact)]),
                null, null, null, null, null, null);
            return Calls(Call("save_resume_revision", new CareerRevision(resume.Value.GetProperty("resumeId").GetGuid(), changes)));
        };
        var revision = await app.Send(conversation, Guid.NewGuid(), new("Rewrite only the summary.", null, null, true,
            [new("user", "Create an initial draft."), new("assistant", "The draft is saved.")]));
        Assert.Null(revision.Error);
        Assert.Equal(2, revision.Resume!.Version);
        var updated = await app.Resume(revision.Resume.ResumeId);
        Assert.Equal($"{skill}. {fact}", updated.ProfessionalSummary);
        Assert.Equal(original.ProfessionalTitle, updated.ProfessionalTitle);
        Assert.Equal(original.SkillCategories, updated.SkillCategories);
        Assert.Equal(original.Experiences.SelectMany(role => role.Highlights), updated.Experiences.SelectMany(role => role.Highlights));
        Assert.Equal(fact, (await app.Resume(first.Resume.ResumeId)).ProfessionalSummary);

        var editor = new AgentResumeDraftState();
        editor.Open(JsonSerializer.Deserialize<JobPilot.Web.Models.GeneratedResume>(JsonSerializer.Serialize(updated, Json), Json)!,
            listing, conversation, revision.Resume.ResumeId);
        var editable = editor.Current!.Resume;
        editable.ProfessionalSummary = "Candidate reviewed the summary.";
        using var manual = await app.Client.PostAsJsonAsync(
            $"api/agent/workflows/{conversation:D}/resume/versions/{Guid.NewGuid():D}",
            new { resumeId = revision.Resume.ResumeId, resume = editable });
        manual.EnsureSuccessStatusCode();
        var manualCard = (await manual.Content.ReadFromJsonAsync<AgentWorkflowView>())!.Resume!;
        Assert.Equal(label, (await app.Resume(manualCard.ResumeId)).SkillCategories[skill]);
        Assert.Equal(3, manualCard.Version);

        app.Provider.Next = request => ToolResult(request, "export_resume") is null
            ? Calls(Call("export_resume", new { version = (int?)null })) : Answer("The DOCX is ready.");
        var exportStart = app.Provider.Executed.Count;
        var exportId = Guid.NewGuid();
        var exportRequest = new CareerAgentRequest("Export my latest resume.", null, null, true, []);
        var exported = await app.Send(conversation, exportId, exportRequest);
        Assert.Null(exported.Error);
        Assert.Equal(["export_resume"], app.Provider.Executed.Skip(exportStart));
        using var document = WordprocessingDocument.Open(new MemoryStream(exported.Document!), false);
        Assert.Contains(label, document.MainDocumentPart!.Document!.InnerText);
        Assert.Contains(editable.ProfessionalSummary, document.MainDocumentPart.Document.InnerText);
        Assert.NotNull((await app.Send(conversation, exportId, exportRequest)).Document);
    }

    [Fact]
    public async Task ContextualAssessmentIsStoredWithoutARequiredScoreOrResume()
    {
        const string role = "Teacher";
        const string fact = "Designed formative assessments during a placement.";
        const string excerpt = "Requires formative assessment experience.";
        await using var app = await CareerTestApp.StartAsync(Profile(role, fact, false));
        var conversation = Guid.NewGuid();
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "save_job_analysis") is not null)
                return Answer("Here is the assessment.");
            if (ToolResult(request, "get_candidate_profile") is not { } evidence)
                return Calls(Call("get_candidate_profile", new { offset = 0 }), Call("get_job_description", new { offset = 0 }));
            return Calls(Call("save_job_analysis", new CareerAssessment(role, "The placement is relevant.",
            [
                new("Formative assessment", excerpt, "required", "Instructional design", "supported", fact, [FindEvidence(evidence, fact)]),
                new("Additional certification", "Additional certification preferred.", "preferred", "Credentials", "unverified", "No confirmation yet.", [])
            ])));
        };
        var assessed = await app.Send(conversation, Guid.NewGuid(), new("Am I suitable?",
            $"{role}. {excerpt} Additional certification preferred.", null, false, []));
        Assert.Null(assessed.Error);
        Assert.Null(assessed.Resume);
        Assert.Equal(["Instructional design", "Credentials"], assessed.Assessment!.Qualifications.Select(item => item.Group));
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "get_job_analysis") is not { } saved)
                return Calls(Call("get_job_analysis", new { }));
            Assert.Equal(role, saved.GetProperty("assessment").GetProperty("roleTitle").GetString());
            return Answer("You have evidence of relevant assessment experience.");
        };
        Assert.Null((await app.Send(conversation, Guid.NewGuid(), new("Summarize the saved assessment.", null, null, false, []))).Error);
    }

    [Fact]
    public async Task CareerEndpointIsOptInAndRequiresExistingLoopbackGuard()
    {
        await using var disabled = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false), enabled: false);
        var path = $"api/agent/workflows/{Guid.NewGuid():D}/career-turns/{Guid.NewGuid():D}";
        var input = new CareerAgentRequest("Hello", null, null, false, []);
        using var unavailable = await disabled.Client.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Equal(0, disabled.Provider.Calls);

        await using var enabled = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        enabled.Client.DefaultRequestHeaders.Remove("X-JobPilot-Profile-Write");
        using var forbidden = await enabled.Client.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(0, enabled.Provider.Calls);
    }

    [Fact]
    public async Task FreeConversationNeedsNoJobAndCanAskForClarification()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        var conversation = Guid.NewGuid();
        app.Provider.Next = request => Answer("Hello. How can I help?");
        Assert.NotNull((await app.Send(conversation, Guid.NewGuid(), new("Hello", null, null, false, []))).Message);
        Assert.Empty(app.Provider.Executed);
        app.Provider.Next = request =>
        {
            Assert.Contains(request.History.OfType<AiUserMessage>(), message => message.Text == "Hello");
            if (ToolResult(request, "get_candidate_profile") is not { } profile)
                return Calls(Call("get_candidate_profile", new { offset = 0 }));
            Assert.Contains("Mentored students", profile.GetRawText());
            return Answer("Education support may fit. What age group would you prefer?");
        };
        var id = Guid.NewGuid();
        var result = await app.Send(conversation, id, new("What kind of positions should I apply for?", null, null, false,
            [new("user", "Hello"), new("assistant", "Hello. How can I help?")]));
        Assert.Contains("age group", result.Message);
        Assert.Equal(["get_candidate_profile"], app.Provider.Executed);
        using var collision = await app.Client.PostAsJsonAsync($"api/agent/workflows/{conversation:D}/career-turns/{id:D}",
            new CareerAgentRequest("Different request", null, null, false, []));
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownToolsAndUnsupportedClaimsCannotPersistAResume(bool invalidReference)
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Taught writing.", true));
        app.Provider.UnsupportedClaims = [1];
        app.Provider.Next = request =>
        {
            var context = ToolResult(request, "get_candidate_profile");
            if (context is null)
                return Calls(Call("get_candidate_profile", new { offset = 0 }), Call("unlisted_tool", new { }));
            Assert.Contains(request.History.OfType<AiToolResultMessage>(), item => item.Call.Name == "unlisted_tool" &&
                !item.Result.GetProperty("ok").GetBoolean());
            if (request.History.OfType<AiToolResultMessage>().Any(item => item.Call.Name == "save_resume"))
                return Answer("The draft could not be saved.");
            return Calls(Call("save_resume", new CareerResumeDraft(new("Teacher", [FindEvidence(context.Value, "Teacher")]),
                new("Holds a professional license.", [invalidReference ? "unknown-id" : FindEvidence(context.Value, "Taught writing.")]),
                null, null, null, null, null, null)));
        };
        var conversation = Guid.NewGuid();
        var result = await app.Send(conversation, Guid.NewGuid(), new("Create a resume.", null, null, false, []));
        Assert.NotNull(result.Error);
        Assert.Null(result.Resume);
        using var absent = await app.Client.GetAsync($"api/agent/workflows/{conversation:D}/active-resume");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(invalidReference ? 0 : 1, app.Provider.VerificationCalls);
    }

    [Fact]
    public async Task InterruptedTurnResumesWithoutWritingTheSameArtifactTwice()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "save_resume") is not null)
                throw new AiProviderException("Provider interrupted the final response.");
            if (ToolResult(request, "get_candidate_profile") is not { } evidence)
                return Calls(Call("get_candidate_profile", new { offset = 0 }));
            return Calls(Call("save_resume", new CareerResumeDraft(new("Teacher", [FindEvidence(evidence, "Teacher")]),
                new("Mentored students.", [FindEvidence(evidence, "Mentored students.")]), null, null, null, null, null, null)));
        };
        var conversation = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var input = new CareerAgentRequest("Save a resume.", null, null, false, []);
        Assert.True((await app.Send(conversation, operation, input)).CanRetry);
        app.Provider.Next = _ => Answer("Your resume is ready.");
        var replay = await app.Send(conversation, operation, input);
        Assert.Equal(1, replay.Resume!.Version);
        Assert.Equal(1, app.Provider.VerificationCalls);
    }

    private static CandidateProfile Profile(string profession, string fact, bool employed) => new()
    {
        FullName = "Synthetic Candidate", Email = "private@example.invalid", ProfessionalTitle = profession,
        Summary = "Synthetic professional background.",
        Experiences = employed ? [new WorkExperience
        {
            Company = "Synthetic Organization", Position = profession, StartDate = "2021", EndDate = "2024",
            Responsibilities = [fact]
        }] : [],
        Projects = employed ? [] : [fact],
        ImportReviewSections = [new("Unusual archival heading", ["Original imported context"], true)],
        CareerEvidence = [new(Guid.NewGuid(), "User-confirmed context", "context", "General",
            EvidenceClassification.ExplicitlyDocumented, EvidenceVerification.ManuallyConfirmed, null, null,
            "Participated in continuing professional study.", "Confirmed by candidate", DateTimeOffset.UtcNow)]
    };

    private static string FindEvidence(JsonElement context, string text) =>
        context.GetProperty("page").GetProperty("items").EnumerateArray()
            .First(item => item.GetProperty("text").GetString() == text).GetProperty("id").GetString()!;

    private static JsonElement? ToolResult(AiRequest request, string name) => request.History.OfType<AiToolResultMessage>()
        .LastOrDefault(item => item.Call.Name == name && item.Result.GetProperty("ok").GetBoolean())?.Result.GetProperty("data");

    private static AiToolCall Call(string name, object arguments) => new(name, JsonSerializer.SerializeToElement(arguments, Json));
    private static AiAssistantMessage Calls(params AiToolCall[] calls) => new("", calls);
    private static AiAssistantMessage Answer(string text) => new(text, []);

    private sealed class ScriptedProvider : IAiModelProvider
    {
        public Func<AiRequest, AiAssistantMessage> Next { get; set; } = _ => throw new InvalidOperationException();
        public int Calls { get; private set; }
        public int VerificationCalls { get; private set; }
        public int[] UnsupportedClaims { get; set; } = [];
        public List<string> Executed { get; } = [];

        public Task<AiAssistantMessage> GenerateAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (request.OutputSchema is not null)
            {
                VerificationCalls++;
                return Task.FromResult(Answer(JsonSerializer.Serialize(new { unsupportedClaims = UnsupportedClaims }, Json)));
            }
            Assert.Equal(CareerAgentTools.Catalog, request.Tools);
            var reply = Next(request);
            Executed.AddRange(reply.ToolCalls.Select(tool => tool.Name));
            return Task.FromResult(reply);
        }
    }

    private sealed class CareerTestApp(WebApplication app, SqliteConnection connection, HttpClient client, ScriptedProvider provider)
        : IAsyncDisposable
    {
        public HttpClient Client => client;
        public ScriptedProvider Provider => provider;

        public static async Task<CareerTestApp> StartAsync(CandidateProfile profile, bool enabled = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<JobPilotDbContext>().UseSqlite(connection).Options;
            var provider = new ScriptedProvider();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            if (enabled)
                builder.Configuration["CareerAgent:Enabled"] = "true";
            builder.Logging.ClearProviders();
            builder.Services.AddScoped<JobPilotDbContext>(_ => new WorkflowDb(options));
            builder.Services.AddSingleton<IAiModelProvider>(provider);
            builder.Services.AddSingleton(new AiProviderSelection("OpenAI", "mock-model"));
            builder.Services.AddSingleton<AgentWorkflowGate>();
            builder.Services.AddSingleton<SkillNormalizer>();
            builder.Services.AddScoped<WordDocumentService>();
            builder.Services.AddScoped<JobAnalysisService>();
            builder.Services.AddScoped<SemanticJobMatcher>();
            builder.Services.AddSingleton<SemanticMatchCache>();
            builder.Services.AddScoped<JobMatchingService>();
            builder.Services.AddScoped<JobMatchReviewStore>();
            builder.Services.AddScoped<CandidateProfileValidator>();
            builder.Services.AddScoped<ResumeGeneratorService>();
            builder.Services.AddScoped<AgentWorkflowService>();
            builder.Services.AddScoped<CareerAgentService>();
            builder.Services.AddScoped(services => new CandidateProfileService(builder.Environment, builder.Configuration,
                services.GetRequiredService<SkillNormalizer>(), services.GetRequiredService<JobPilotDbContext>()));
            var app = builder.Build();
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<JobPilotDbContext>();
                await database.Database.EnsureCreatedAsync();
                database.CareerProfiles.Add(new() { Id = 1, Version = "fixture", ProfileJson = JsonSerializer.Serialize(profile, Json) });
                await database.SaveChangesAsync();
            }
            app.MapAgentWorkflows();
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add("X-JobPilot-Profile-Write", "1");
            return new(app, connection, client, provider);
        }

        public async Task<CareerAgentResult> Send(Guid conversation, Guid operation, CareerAgentRequest input)
        {
            using var response = await client.PostAsJsonAsync($"api/agent/workflows/{conversation:D}/career-turns/{operation:D}", input);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<CareerAgentResult>())!;
        }

        public async Task<GeneratedResume> Resume(Guid id)
        {
            var content = await client.GetFromJsonAsync<JsonElement>($"api/agent/workflows/{id:D}/resume");
            return content.GetProperty("resume").Deserialize<GeneratedResume>(Json)!;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class WorkflowDb(DbContextOptions<JobPilotDbContext> options) : JobPilotDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<JobPilot.Api.Data.Entities.JobApplication>().Property(item => item.JobDescription).HasColumnType("TEXT");
            modelBuilder.Entity<JobPilot.Api.Data.Entities.SavedResume>().Property(item => item.ResumeJson).HasColumnType("TEXT");
        }
    }
}
