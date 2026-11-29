using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace JobPilot.Tests;

public sealed class CareerAgentTests(ITestOutputHelper output)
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
        Assert.Null(first.Document);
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
        Assert.Null(revision.Document);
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

        const string exportMessage = "Export my latest resume.";
        app.Provider.Next = request => ToolResult(request, "export_resume") is null
            ? Calls(ExportCall(exportMessage)) : Answer("The DOCX is ready.");
        var exportStart = app.Provider.Executed.Count;
        var exportId = Guid.NewGuid();
        var exportRequest = new CareerAgentRequest(exportMessage, null, null, true, []);
        var exported = await app.Send(conversation, exportId, exportRequest);
        Assert.Null(exported.Error);
        Assert.Equal(["export_resume"], app.Provider.Executed.Skip(exportStart));
        using var document = WordprocessingDocument.Open(new MemoryStream(exported.Document!), false);
        Assert.Contains(label, document.MainDocumentPart!.Document!.InnerText);
        Assert.Contains(editable.ProfessionalSummary, document.MainDocumentPart.Document.InnerText);
        Assert.NotNull((await app.Send(conversation, exportId, exportRequest)).Document);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompletedSavePreservesTheCurrentGoalAcrossCompaction(bool requestedExport, bool attemptWithoutRequest)
    {
        const string edit = "export it as Word.";
        const string listing = "Opening for an archive specialist.";
        const string fact = "Cataloged recordings for public access.";
        var goal = requestedExport ? "Create a tailored resume and " + edit : "Create a tailored resume.";
        var profile = Profile("Archivist", fact, false);
        profile.ImportReviewSections.Add(new("Synthetic archive context",
            [.. Enumerable.Range(1, 20).Select(index => $"Item {index}. " + new string('x', 650))], true));
        await using var app = await CareerTestApp.StartAsync(profile);
        Guid artifactId = Guid.Empty;
        app.Provider.Next = request =>
        {
            Assert.Contains("When the goal is complete, stop calling tools", request.Instructions);
            Assert.Contains("Export is a separate outcome", request.Instructions);
            if (Observe(request, "export_resume") is { } exported)
            {
                var data = exported.GetProperty("data");
                Assert.Equal(requestedExport ? "exported" : "request_required", data.GetProperty("status").GetString());
                Assert.Equal(requestedExport, data.GetProperty("exported").GetBoolean());
                if (requestedExport)
                {
                    Assert.Equal(artifactId, data.GetProperty("resumeId").GetGuid());
                    Assert.Equal(1, data.GetProperty("version").GetInt32());
                    Assert.Equal("docx", data.GetProperty("format").GetString());
                }
                return Answer(requestedExport ? "Saved Version 1 and exported the DOCX." : "Saved Version 1.");
            }
            if (Observe(request, "save_resume") is { } saved)
            {
                var saveData = saved.GetProperty("data");
                Assert.Equal("saved", saveData.GetProperty("status").GetString());
                Assert.Equal("concise", saveData.GetProperty("format").GetString());
                Assert.Equal(1, saveData.GetProperty("version").GetInt32());
                artifactId = saveData.GetProperty("resumeId").GetGuid();
                var context = Assert.Single(request.History.OfType<AiUserMessage>(), message =>
                    message.Text.StartsWith("{\"context\":", StringComparison.Ordinal));
                var currentRequest = Assert.Single(request.History.OfType<AiUserMessage>(), message =>
                    message.Text.StartsWith("{\"message\":", StringComparison.Ordinal));
                using var original = JsonDocument.Parse(currentRequest.Text);
                using var compacted = JsonDocument.Parse(context.Text);
                Assert.Equal(goal, original.RootElement.GetProperty("message").GetString());
                var progress = compacted.RootElement.GetProperty("completed");
                Assert.Equal(artifactId, progress.GetProperty("savedResume").GetProperty("resumeId").GetGuid());
                Assert.Equal(JsonValueKind.Null, progress.GetProperty("exportedResumeId").ValueKind);
                Assert.Contains(compacted.RootElement.GetProperty("sourcesRead").EnumerateArray(),
                    item => item.GetString() == "read_master_cv");
                return requestedExport || attemptWithoutRequest ? Calls(ExportCall(edit)) : Answer("Saved Version 1.");
            }
            if (ToolResult(request, "read_master_cv") is not { } evidence)
                return Calls(Call("read_master_cv", new { offset = 0 }), Call("get_job_description", new { offset = 0 }));
            return Calls(Call("save_resume", new CareerResumeDraft(new("Archivist", [FindEvidence(evidence, "Archivist")]),
                new(fact, [FindEvidence(evidence, fact)]), null, null, null, "concise", null, null)));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new(goal, listing, "concise", false, []));
        Assert.Null(result.Error);
        Assert.Equal("created", result.ResumeStatus);
        Assert.Equal(artifactId, result.Resume!.ResumeId);
        Assert.Equal(requestedExport, result.Document is not null);
        Assert.Equal(requestedExport ? "Saved Version 1 and exported the DOCX." : "Saved Version 1.", result.Message);
        Assert.Equal(3 + (requestedExport || attemptWithoutRequest ? 1 : 0), app.ToolExecutions.Count);
        Assert.Equal(4 + (requestedExport || attemptWithoutRequest ? 1 : 0), app.Provider.Calls);
        Assert.Contains(app.ContextEvents, item => Equals(item["CompactionReason"], "saved_artifact"));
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
    public async Task WebUsesApiSelectedModeAndCareerEndpointRequiresExistingLoopbackGuard()
    {
        await using var disabled = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false), enabled: false);
        var path = $"api/agent/workflows/{Guid.NewGuid():D}/career-turns/{Guid.NewGuid():D}";
        var input = new CareerAgentRequest("Hello", null, null, false, []);
        Assert.False(await AgentWorkflowClient.GetCareerAgentModeAsync(disabled.Client, CancellationToken.None));
        using var unavailable = await disabled.Client.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Equal(0, disabled.Provider.Calls);

        await using var enabled = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        Assert.True(await AgentWorkflowClient.GetCareerAgentModeAsync(enabled.Client, CancellationToken.None));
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
        var trace = Assert.Single(app.Traces);
        Assert.Equal("none", trace["RequestedTools"]);
        Assert.Equal("none", trace["ToolSequence"]);
        Assert.Equal(1, trace["ProviderCalls"]);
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
    [InlineData("Teacher", "Built assessment plans for a mixed-age classroom.")]
    [InlineData("Archivist", "Cataloged recordings and documented source condition.")]
    public async Task FreshConversationReadsPersistedMasterCvWithoutJobContext(string profession, string fact)
    {
        const string prompt = "Read my Master CV and tell me about my strongest professional capabilities.";
        await using var app = await CareerTestApp.StartAsync(Profile(profession, fact, true));
        Assert.True(await AgentWorkflowClient.GetCareerAgentModeAsync(app.Client, CancellationToken.None));
        app.Provider.Next = request =>
        {
            Assert.Contains("independently of chat", request.Instructions);
            if (ToolResult(request, "read_master_cv") is not { } result)
            {
                Assert.DoesNotContain(fact, Assert.Single(request.History.OfType<AiUserMessage>()).Text);
                return Calls(Call("read_master_cv", new { offset = 0 }));
            }
            Assert.Equal("available", result.GetProperty("status").GetString());
            Assert.True(result.GetProperty("importedSectionsAvailable").GetBoolean());
            Assert.Contains("Original imported context", result.GetRawText());
            Assert.NotEmpty(FindEvidence(result, fact));
            return Answer($"Your {profession} work is documented. {fact}");
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new(prompt, null, null, false, null));
        Assert.Null(result.Error);
        Assert.Null(result.Assessment);
        Assert.Null(result.Resume);
        Assert.Contains(fact, result.Message);
        Assert.Equal(["read_master_cv"], app.Provider.Executed);
        Assert.Equal(2, app.Provider.Calls);
        var trace = Assert.Single(app.Traces);
        Assert.Equal("CareerAgentService", trace["Implementation"]);
        Assert.Equal("OpenAI", trace["Provider"]);
        Assert.Equal("mock-model", trace["Model"]);
        Assert.Contains("get_candidate_profile", Assert.IsType<string>(trace["AvailableTools"]));
        Assert.Equal("read_master_cv", trace["RequestedTools"]);
        Assert.Equal("read_master_cv:ok", trace["ToolSequence"]);
        Assert.Equal("completed", trace["Outcome"]);
        Assert.DoesNotContain(fact, string.Join(" ", trace.Values));
        Assert.DoesNotContain(prompt, string.Join(" ", trace.Values));
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(true, "incomplete")]
    public async Task CandidateToolsDistinguishMissingAndIncompleteProfiles(bool hasProfile, string status)
    {
        await using var app = await CareerTestApp.StartAsync(hasProfile ? new CandidateProfile
        {
            ProfessionalTitle = "Teacher",
            ImportReviewSections = [new("Review", ["Unconfirmed source note"], true)]
        } : null);
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "read_master_cv") is not { } result)
                return Calls(Call("read_master_cv", new { offset = 0 }));
            Assert.Equal(status, result.GetProperty("status").GetString());
            if (hasProfile)
                Assert.Contains("Unconfirmed source note", result.GetRawText());
            return Answer(hasProfile ? "Please tell me more about your experience." : "Please import your Master CV.");
        };
        var reply = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("What are my strongest capabilities?", null, null, false, []));
        Assert.Null(reply.Error);
        Assert.Contains(hasProfile ? "experience" : "import", reply.Message);
    }

    [Fact]
    public async Task CandidateStorageFailureReachesTheModelAndDoesNotReportAMissingCv()
    {
        await using var app = await CareerTestApp.StartAsync(null, failProfileRead: true);
        app.Provider.Next = request =>
        {
            var result = request.History.OfType<AiToolResultMessage>().SingleOrDefault();
            if (result is null)
                return Calls(Call("get_candidate_profile", new { offset = 0 }));
            Assert.False(result.Result.GetProperty("ok").GetBoolean());
            Assert.Equal("candidate_retrieval_failed", result.Result.GetProperty("code").GetString());
            return Answer("Please import your Master CV.");
        };
        var reply = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Read my Master CV.", null, null, false, []));
        Assert.Contains("could not retrieve", reply.Error);
        Assert.Null(reply.Message);
        Assert.True(reply.CanRetry);
        var trace = Assert.Single(app.Traces);
        Assert.Equal("get_candidate_profile:candidate_retrieval_failed", trace["ToolSequence"]);
        Assert.Equal("tool_failed", trace["Outcome"]);
    }

    [Fact]
    public async Task NativeOpenAiRequestIncludesMasterCvToolsAndReplaysTheResult()
    {
        const string fact = "Mentored students on independent projects.";
        using var handler = new CareerWireHandler();
        using var provider = new OpenAiModelProvider(new HttpClient(handler), "test-key",
            new OpenAiProviderSettings("gpt-6-luna", 4096, TimeSpan.FromSeconds(10)), NullLogger<OpenAiModelProvider>.Instance);
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", fact, true), wireProvider: provider,
            settings: new() { ["CareerAgent:MaxOutputTokens"] = "1000" });
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Read my Master CV.", null, null, false, []));
        Assert.Null(result.Error);
        Assert.Equal(2, handler.Requests.Count);
        var initial = handler.Requests[0];
        Assert.Equal("gpt-6-luna", initial.GetProperty("model").GetString());
        Assert.Equal(1000, initial.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(997, handler.Requests[1].GetProperty("max_output_tokens").GetInt32());
        Assert.Contains(initial.GetProperty("tools").EnumerateArray(), tool =>
            tool.GetProperty("name").GetString() == "read_master_cv" && tool.GetProperty("type").GetString() == "function");
        Assert.DoesNotContain(fact, initial.GetRawText());
        var output = handler.Requests[1].GetProperty("input").EnumerateArray().Single(item =>
            item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
        Assert.Equal("call_cv", output.GetProperty("call_id").GetString());
        Assert.Contains(fact, output.GetProperty("output").GetString());
        var trace = Assert.Single(app.Traces);
        Assert.Equal(22, trace["InputTokens"]);
        Assert.Equal(6, trace["OutputTokens"]);
        Assert.Collection(app.ProviderRequests, first =>
        {
            Assert.Equal(1, first["RequestSequence"]);
            Assert.Equal(11, first["InputTokens"]);
            Assert.Equal(3, first["OutputTokens"]);
            Assert.Equal(4, first["CachedInputTokens"]);
            Assert.Equal(1, first["ReasoningTokens"]);
            Assert.Equal("read_master_cv", first["RequestedTools"]);
        }, second =>
        {
            Assert.Equal(2, second["RequestSequence"]);
            Assert.Equal("none", second["RequestedTools"]);
            Assert.Contains("masterCv=", Assert.IsType<string>(second["ContextSizes"]));
        });
    }

    [Fact]
    public async Task CorrectedDraftCanBeSavedAfterStructuredErrorWithoutReplayingRejectedPayload()
    {
        const string fact = "Cataloged lacquer discs for a public sound archive.";
        const string marker = "discarded-synthetic-draft";
        var rejected = new CareerResumeDraft(null, new(string.Concat(Enumerable.Repeat(marker, 350)), ["unknown"]), null, null, null,
            null, null, null);
        var rejectedBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(rejected, Json));
        await using var app = await CareerTestApp.StartAsync(Profile("Archivist", fact, true));
        app.Provider.Next = request =>
        {
            var failure = Observe(request, "save_resume");
            if (failure is { } saved && saved.GetProperty("ok").GetBoolean())
                return Answer("A resume was saved.");
            if (Observe(request, "get_candidate_profile") is not { } candidate)
                return Calls(Call("get_candidate_profile", new { offset = 0 }), Call("read_master_cv", new { offset = 0 }),
                    Call("get_resume", new { version = (int?)null }));
            var profile = candidate.GetProperty("data");
            var source = Observe(request, "read_master_cv")!.Value.GetProperty("data");
            Assert.Contains("Original imported context", source.GetRawText());
            Assert.DoesNotContain(fact, source.GetRawText());
            Assert.Equal("not_found", Observe(request, "get_resume")!.Value.GetProperty("data").GetProperty("status").GetString());
            if (failure is null)
                return Calls(Call("save_resume", rejected));
            Assert.Equal("required_fields", failure.Value.GetProperty("code").GetString());
            Assert.True(failure.Value.GetProperty("retryable").GetBoolean());
            Assert.Equal("headline", failure.Value.GetProperty("fields")[0].GetString());
            var retainedBytes = request.History.OfType<AiAssistantMessage>().SelectMany(message => message.ToolCalls)
                .Where(call => call.Name == "save_resume").Sum(call => Encoding.UTF8.GetByteCount(call.Arguments.GetRawText()));
            Assert.Equal(0, retainedBytes);
            Assert.DoesNotContain(request.History.OfType<AiUserMessage>(), message => message.Text.Contains(marker, StringComparison.Ordinal));
            output.WriteLine($"Rejected synthetic draft arguments before compaction: {rejectedBytes} bytes. Replayed on the repair request: {retainedBytes} bytes.");
            return Calls(Call("save_resume", new CareerResumeDraft(new("Archivist", [FindEvidence(profile, "Archivist")]),
                new(fact + "\n" + "Works with archival media.", [FindEvidence(profile, fact)]),
                [new("Lacquer disc cataloging", "Sound carrier stewardship", [FindEvidence(profile, fact)])], null, null, null, null, null)));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Write a tailored resume.", "Archive role", null, false, []));
        Assert.Null(result.Error);
        Assert.Equal("created", result.ResumeStatus);
        var resume = await app.Resume(result.Resume!.ResumeId);
        Assert.Equal("Sound carrier stewardship", resume.SkillCategories["Lacquer disc cataloging"]);
        Assert.DoesNotContain('\n', resume.ProfessionalSummary);
        Assert.Equal(1, Assert.Single(app.Traces)["Compactions"]);
        var trace = Assert.Single(app.ToolExecutions, item => Equals(item["ErrorCode"], "required_fields"));
        Assert.Equal("headline", trace["ValidationFields"]);
        Assert.Equal(rejectedBytes, trace["RequestBytes"]);
    }

    [Theory]
    [InlineData("duplicate", "duplicate_skill_name", "skills.1.text", 0)]
    [InlineData("blank-category", "skill_category_required", "skills.0.category", 0)]
    [InlineData("long-category", "skill_category_too_long", "skills.0.category", 80)]
    [InlineData("long-name", "skill_name_too_long", "skills.0.text", 120)]
    [InlineData("count", "skill_count_exceeded", "skills", 15)]
    public void SkillsValidationIdentifiesSpecificConditionsAndLimits(string scenario, string code, string field, int limit)
    {
        const string fact = "Cataloged recordings.";
        var profile = Profile("Archivist", fact, false);
        var evidence = new CareerAgentEvidence(profile, 1_000);
        var items = evidence.Read(0, 8_000).Items;
        var id = items.Single(item => item.Text == fact).Id;
        var label = new CareerSkill("Sound preservation", "Archival practice", [id]);
        CareerSkill[] skills = scenario switch
        {
            "duplicate" => [label, label with { Category = "Different group" }],
            "blank-category" => [label with { Category = " " }],
            "long-category" => [label with { Category = new string('x', 81) }],
            "long-name" => [label with { Text = new string('x', 121) }],
            _ => Enumerable.Range(1, 16).Select(index => label with { Text = $"Distinct archival entry {index}" }).ToArray()
        };
        var draft = new CareerResumeDraft(new("Archivist", [items.Single(item => item.Text == "Archivist").Id]),
            new(fact, [id]), skills, null, null, null, null, null);
        var error = Assert.Throws<CareerToolException>(() => CareerAgentArtifacts.Assemble(draft, null, profile, evidence, "", null, false, []));
        Assert.Equal(code, error.Error.Code);
        Assert.Contains(field, error.Error.Fields);
        Assert.Equal(limit == 0 ? null : limit, error.Error.Limit?.Maximum);
    }

    [Fact]
    public void SkillNormalizationPreservesCitationsAndRemovesOnlyCompatibleDuplicates()
    {
        const string fact = "Cataloged recordings.";
        var profile = Profile("Archivist", fact, false);
        var evidence = new CareerAgentEvidence(profile, 1_000);
        var items = evidence.Read(0, 8_000).Items;
        var id = items.Single(item => item.Text == fact).Id;
        var skill = new CareerSkill(" Sound  preservation ", " Collection\tcare ", [id]);
        var draft = new CareerResumeDraft(new("Archivist", [items.Single(item => item.Text == "Archivist").Id]),
            new(fact, [id]), [new(" ", " ", []), skill, skill with { Text = "Sound preservation" }],
            null, null, null, null, null);
        var saved = CareerAgentArtifacts.Assemble(draft, null, profile, evidence, "", null, false, []);
        Assert.Equal("Sound preservation", Assert.Single(saved.TechnicalSkills));
        Assert.Equal("Collection care", saved.SkillCategories["Sound preservation"]);
        Assert.StartsWith("cv-", Assert.Single(saved.SupportingEvidence["skills:1"]));
    }

    [Fact]
    public void OverviewAndImportedSectionsShareEvidenceWithoutRepeatingItsText()
    {
        const string fact = "Cataloged recordings.";
        var profile = Profile("Archivist", fact, false);
        profile.ImportReviewSections.Add(new("Preserved section heading", [fact], true));
        var evidence = new CareerAgentEvidence(profile, 1_000);
        var overview = evidence.ReadOverview(3_200);
        var overviewFact = Assert.Single(overview.Items, item => item.Text == fact);
        var detailed = evidence.Read(0, 30_000);
        Assert.DoesNotContain(detailed.Items, item => item.Text == fact);
        var imported = Assert.Single(detailed.Items, item => item.Section.Contains("Preserved section heading", StringComparison.Ordinal));
        Assert.Equal(overviewFact.Id, imported.ReferenceId);
        Assert.False(imported.Verified);
        Assert.Equal(fact, Assert.Single(evidence.Read(0, 3_200, overviewFact.Id).Items).Text);
    }

    [Fact]
    public void ResumeWordLimitIsIndependentOfSkillValidation()
    {
        const string fact = "Cataloged recordings.";
        var profile = Profile("Archivist", fact, false);
        var evidence = new CareerAgentEvidence(profile, 1_000);
        var items = evidence.Read(0, 8_000).Items;
        var id = items.Single(item => item.Text == fact).Id;
        var draft = new CareerResumeDraft(new("Archivist", [items.Single(item => item.Text == "Archivist").Id]),
            new(string.Join(" ", Enumerable.Repeat("record", 200)), [id]), null, null,
            Enumerable.Range(0, 4).Select(_ => new CareerStatement(string.Join(" ", Enumerable.Repeat("archive", 85)), [id])).ToArray(),
            "concise", null, null);
        var error = Assert.Throws<CareerToolException>(() => CareerAgentArtifacts.Assemble(draft, null, profile, evidence, "", null, false, []));
        Assert.Equal("resume_length_exceeded", error.Error.Code);
        Assert.Equal(500, error.Error.Limit!.Maximum);
        Assert.True(error.Error.Limit.Actual > 500);
    }

    [Fact]
    public void SkillsOnlyRepairCannotOverwriteOtherSections()
    {
        var draft = new CareerResumeDraft(null, new("Original summary", ["e1"]), [], null, null, null, null, null);
        var pending = new CareerPendingDraft(Guid.NewGuid(), draft, null, new("skill_category_required", "Field required.", true, ["skills.0.category"]));
        var repair = new CareerResumeRepair(pending.Id, ["skills"], draft with { Summary = new("Changed summary", ["e1"]) });
        var error = Assert.Throws<CareerToolException>(() => pending.Apply(repair));
        Assert.Equal("invalid_repair_scope", error.Error.Code);
        Assert.Equal("Original summary", pending.Content.Summary!.Text);
    }

    [Fact]
    public async Task ScopedSkillsRepairSavesTheOriginalDraftWithoutResendingUnrelatedSections()
    {
        const string fact = "Cataloged recordings during a public archive placement.";
        const string summary = "Preserves access to audiovisual collections through documented archival work.";
        const string heading = "Archive professional";
        const string listing = "Archive specialist vacancy.";
        var profile = Profile("Archivist", fact, false);
        profile.ImportReviewSections.Add(new("Archive description", [
            .. Enumerable.Range(0, 24).Select(index => $"Additional archive exhibit number {index}. " +
                string.Join(" ", Enumerable.Repeat("Collections descriptions preserve their historical and archival context.", 10)))
        ], true));
        await using var app = await CareerTestApp.StartAsync(profile);
        app.Provider.Next = request =>
        {
            if (Observe(request, "repair_resume_draft") is { } saved)
            {
                Assert.True(saved.GetProperty("ok").GetBoolean());
                return Answer("A corrected resume was saved.");
            }
            if (Observe(request, "save_resume") is { } failed)
            {
                Assert.Equal("skill_category_required", failed.GetProperty("code").GetString());
                Assert.Equal("skills.0.category", failed.GetProperty("fields")[0].GetString());
                Assert.Equal("skills", failed.GetProperty("repairableFields")[0].GetString());
                var continuation = Assert.Single(request.History.OfType<AiUserMessage>(), message => message.Text.Contains("\"affected\"", StringComparison.Ordinal));
                Assert.DoesNotContain(summary, continuation.Text);
                Assert.DoesNotContain(heading, continuation.Text);
                using var envelope = JsonDocument.Parse(continuation.Text);
                var draft = envelope.RootElement.GetProperty("draft");
                var factId = draft.GetProperty("evidence").EnumerateArray().First(item => item.GetProperty("text").GetString() == fact).GetProperty("id").GetString()!;
                return Calls(Call("repair_resume_draft", new CareerResumeRepair(failed.GetProperty("draftId").GetGuid(), ["skills"],
                    new(null, null, [new("Audiovisual cataloging", "Sound collection stewardship", [factId])], null, null, null, null, null))));
            }
            if (Observe(request, "read_master_cv") is not { } source)
                return Calls(Call("read_master_cv", new { offset = 0 }), Call("get_job_description", new { offset = 0 }));
            var context = source.GetProperty("data");
            Assert.Equal(JsonValueKind.Null, context.GetProperty("page").GetProperty("nextOffset").ValueKind);
            var id = FindEvidence(context, fact);
            return Calls(Call("save_resume", new CareerResumeDraft(new(heading, [FindEvidence(context, "Archivist")]),
                new(summary, [id]), [new("Audiovisual cataloging", "", [id])], null, null, "concise", null, null)));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Draft a tailored resume.", listing, null, false, []));
        Assert.Null(result.Error);
        Assert.Equal("created", result.ResumeStatus);
        var artifact = await app.Resume(result.Resume!.ResumeId);
        Assert.Equal(summary, artifact.ProfessionalSummary);
        Assert.Equal(heading, artifact.ProfessionalTitle);
        Assert.Equal("Sound collection stewardship", artifact.SkillCategories["Audiovisual cataloging"]);
        Assert.Equal(1, app.Provider.Executed.Count(tool => tool == "save_resume"));
        Assert.Equal(1, app.Provider.Executed.Count(tool => tool == "read_master_cv"));
        var compact = Assert.Single(app.ContextEvents, entry => Equals(entry["CompactionReason"], "scoped_repair"));
        Assert.True((int)compact["AfterBytes"]! < (int)compact["BeforeBytes"]!);
        output.WriteLine($"Scoped repair request context: {compact["BeforeBytes"]} bytes before, {compact["AfterBytes"]} bytes after compaction.");

        var oldLimitEvidence = new CareerAgentEvidence(profile, 1_000);
        var offset = (int?)0;
        var oldPages = 0;
        while (offset is int position)
        {
            offset = oldLimitEvidence.Read(position, 12_000).NextOffset;
            oldPages++;
        }
        Assert.True(oldPages > 1);
        output.WriteLine($"Same synthetic evidence with the prior 12,000-byte page cap: {oldPages} pages. With the new detailed read: 1 page.");
    }

    [Fact]
    public async Task SourceReadsPreserveACompletionReserve()
    {
        var profile = Profile("Teacher", "Mentored students.", false);
        await using var app = await CareerTestApp.StartAsync(profile, settings: new()
        {
            ["CareerAgent:MaxInputTokens"] = "20000",
            ["CareerAgent:CompletionInputReserve"] = "7000"
        });
        app.Provider.ReportedInput = 12_000;
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "read_master_cv") is not { } source)
            {
                app.Provider.ReportedInput = 2_000;
                return Calls(Call("read_master_cv", new { offset = 0 }));
            }
            Assert.True(source.GetProperty("contextLimitReached").GetBoolean());
            Assert.Empty(source.GetProperty("page").GetProperty("items").EnumerateArray());
            return Answer("I need a more focused evidence request.");
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Read my Master CV.", null, null, false, []));
        Assert.Null(result.Error);
        var limited = Assert.Single(app.BudgetEvents, entry => Equals(entry["AdmissionReason"], "completion_reserve"));
        Assert.Equal(0, limited["AllowedBytes"]);
        Assert.Equal(2, app.Provider.Calls);
    }

    [Fact]
    public async Task IdenticalInvalidArgumentsAreBlockedEvenIfPropertyOrderChanges()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        app.Provider.Next = request =>
        {
            var prior = Observe(request, "get_resume");
            if (prior is null)
                return Calls(Call("get_resume", new { version = "wrong type", extra = 1 }));
            Assert.Equal("invalid_arguments", prior.Value.GetProperty("code").GetString());
            Assert.Contains("version", prior.Value.GetProperty("fields").GetRawText());
            return Calls(Call("get_resume", new { extra = 1, version = "wrong type" }));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Show my resume.", null, null, false, []));
        Assert.NotNull(result.Error);
        Assert.False(result.CanRetry);
        Assert.Equal(2, app.Provider.Calls);
        Assert.Equal(["failed", "blocked"], app.ToolExecutions.Select(item => item["ToolStatus"]));
        Assert.Equal("repeated_failure", Assert.Single(app.Traces)["Outcome"]);
    }

    [Fact]
    public async Task MissingRevisionTargetIsNonRetryableEvenWithDifferentArguments()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false));
        app.Provider.Next = request =>
        {
            if (Observe(request, "save_resume_revision") is { } prior)
            {
                Assert.Equal("resume_not_found", prior.GetProperty("code").GetString());
                Assert.False(prior.GetProperty("retryable").GetBoolean());
                Assert.Contains("save_resume", prior.GetProperty("recovery").GetString());
            }
            return Calls(Call("save_resume_revision", new CareerRevision(Guid.NewGuid(), new(null, null, null, null, null, null, null, null))));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Revise my resume.", null, null, false, []));
        Assert.Null(result.Resume);
        Assert.False(result.CanRetry);
        Assert.Equal(2, app.Provider.Calls);
        Assert.Equal(["failed", "blocked"], app.ToolExecutions.Select(item => item["ToolStatus"]));
    }

    [Fact]
    public async Task CorrectableFailuresStopAtConfiguredRepairLimit()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false),
            settings: new() { ["CareerAgent:RepairAttempts"] = "1" });
        app.Provider.Next = _ => Calls(Call("get_resume", new { version = -app.Provider.Calls }));
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Show my resume.", null, null, false, []));
        Assert.Contains("repair limit", result.Error);
        Assert.Equal(2, app.Provider.Calls);
        Assert.Equal("repair_limit", Assert.Single(app.Traces)["Outcome"]);
    }

    [Fact]
    public async Task PersistenceFailureDoesNotClaimAnArtifactWasSaved()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false), rejectResumeSave: true);
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "get_candidate_profile") is not { } evidence)
                return Calls(Call("get_candidate_profile", new { offset = 0 }));
            return Calls(Call("save_resume", new CareerResumeDraft(new("Teacher", [FindEvidence(evidence, "Teacher")]),
                new("Mentored students.", [FindEvidence(evidence, "Mentored students.")]), null, null, null, null, null, null)),
                ExportCall("export it."));
        };
        var conversation = Guid.NewGuid();
        var result = await app.Send(conversation, Guid.NewGuid(), new("Save a resume and export it.", null, null, false, []));
        Assert.Equal("persistence_failed", result.ResumeStatus);
        Assert.Contains("could not be saved", result.Error);
        Assert.Null(result.Message);
        Assert.Null(result.Resume);
        Assert.Null(result.Document);
        Assert.True(result.CanRetry);
        Assert.Equal(3, app.Provider.Calls);
        using var absent = await app.Client.GetAsync($"api/agent/workflows/{conversation:D}/active-resume");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal("persistence_failed", app.ToolExecutions.Last()["ErrorCode"]);
        Assert.DoesNotContain(app.ToolExecutions, item => Equals(item["ToolName"], "export_resume"));
    }

    [Fact]
    public async Task OperationInputBudgetStopsFurtherProviderRequests()
    {
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Mentored students.", false),
            settings: new() { ["CareerAgent:MaxInputTokens"] = "8000" });
        app.Provider.ReportedInput = 8_000;
        app.Provider.Next = _ => Calls(Call("read_master_cv", new { offset = 0 }));
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new("Read my Master CV.", null, null, false, []));
        Assert.Contains("token budget", result.Error);
        Assert.DoesNotContain("Saved work", result.Error);
        Assert.Equal(1, app.Provider.Calls);
        Assert.Equal(8_000, Assert.Single(app.ProviderRequests)["InputTokens"]);
        Assert.Equal("operation_token_budget", Assert.Single(app.Traces)["Outcome"]);
    }

    [Theory]
    [InlineData("unsupported_credential")]
    [InlineData("invalid_evidence_ids")]
    [InlineData("citation_mismatch")]
    public async Task UnknownToolsAndUnsupportedClaimsCannotPersistAResume(string reason)
    {
        var invalidReference = reason == "invalid_evidence_ids";
        await using var app = await CareerTestApp.StartAsync(Profile("Teacher", "Taught writing.", true));
        app.Provider.Grounding = _ => [new(1, reason)];
        app.Provider.Next = request =>
        {
            if (Observe(request, "save_resume") is { } rejected)
            {
                var issue = rejected.GetProperty("issues")[0];
                Assert.Equal("summary", issue.GetProperty("claimId").GetString());
                Assert.Equal(invalidReference ? "summary.evidenceIds" : "summary.text", issue.GetProperty("path").GetString());
                Assert.Equal(reason, issue.GetProperty("reasonCode").GetString());
                Assert.NotEqual(Guid.Empty, rejected.GetProperty("draftId").GetGuid());
                return Answer("The draft could not be saved.");
            }
            var context = ToolResult(request, "get_candidate_profile");
            if (context is null)
                return Calls(Call("get_candidate_profile", new { offset = 0 }), Call("unlisted_tool", new { }));
            Assert.Contains(request.History.OfType<AiToolResultMessage>(), item => item.Call.Name == "unlisted_tool" &&
                !item.Result.GetProperty("ok").GetBoolean());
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
    public async Task GroundingCombinesCitedSourcesAndRepairsOnlyTheRejectedClaimBeforeExport()
    {
        const string fact = "Cataloged recordings for public access.";
        const string companion = "Trained volunteers to locate and handle recordings.";
        const string irrelevant = "Organized an unrelated charity lunch.";
        const string unsupported = "Holds a professional preservation license.";
        const string paraphrase = "Made recordings accessible and taught volunteers how to handle them.";
        const string capability = "Collection access and practical training";
        const string exportMessage = "Save and export a resume.";
        var profile = Profile("Archivist", fact, true);
        profile.Experiences[0].Achievements = [companion, irrelevant];
        await using var app = await CareerTestApp.StartAsync(profile);
        app.Provider.ReportedInput = 700;
        app.Provider.Grounding = request =>
        {
            Assert.Contains("even if the capability label does not occur verbatim", request.Instructions);
            var payload = Assert.Single(request.History.OfType<AiUserMessage>()).Text;
            Assert.DoesNotContain(irrelevant, payload);
            using var json = JsonDocument.Parse(payload);
            var claims = json.RootElement.GetProperty("claims").EnumerateArray().ToArray();
            var summary = claims.Single(item => item.GetProperty("path").GetString() == "summary.text");
            Assert.Equal(2, summary.GetProperty("sources").GetArrayLength());
            if (summary.GetProperty("claim").GetString() == unsupported)
            {
                Assert.Contains(claims, item => item.GetProperty("claim").GetString() == capability && item.GetProperty("sources").GetArrayLength() == 2);
                Assert.Contains(claims, item => item.GetProperty("claim").GetString() == "Archivist");
                return [new(summary.GetProperty("index").GetInt32(), "unsupported_credential")];
            }
            Assert.Equal(paraphrase, summary.GetProperty("claim").GetString());
            Assert.Single(claims);
            return [];
        };
        app.Provider.Next = request =>
        {
            if (Observe(request, "export_resume") is { } export && export.GetProperty("ok").GetBoolean())
                return Answer("Saved and exported the corrected resume.");
            if (Observe(request, "repair_resume_draft") is not null)
                return Calls(ExportCall(exportMessage));
            if (Observe(request, "save_resume") is { } failure)
            {
                var issue = failure.GetProperty("issues")[0];
                Assert.Equal("unsupported_credential", issue.GetProperty("reasonCode").GetString());
                Assert.Equal(unsupported, issue.GetProperty("statement").GetString());
                Assert.Equal("summary", failure.GetProperty("repairableFields")[0].GetString());
                if (Observe(request, "export_resume") is not { } blockedExport)
                    return Calls(ExportCall(exportMessage));
                Assert.Equal("draft_not_saved", blockedExport.GetProperty("code").GetString());
                Assert.Equal(failure.GetProperty("draftId").GetGuid(), blockedExport.GetProperty("draftId").GetGuid());
                var ids = issue.GetProperty("evidenceIds").Deserialize<string[]>(Json)!;
                return Calls(Call("repair_resume_draft", new CareerResumeRepair(failure.GetProperty("draftId").GetGuid(), ["summary"],
                    new(null, new(paraphrase, ids), null, null, null, null, null, null))));
            }
            if (ToolResult(request, "read_master_cv") is not { } evidence)
                return Calls(Call("read_master_cv", new { offset = 0 }));
            string[] idsForWork = [FindEvidence(evidence, fact), FindEvidence(evidence, companion)];
            return Calls(Call("save_resume", new CareerResumeDraft(new("Archivist", [FindEvidence(evidence, "Archivist")]),
                new(unsupported, idsForWork), [new(capability, "Archive operations", idsForWork)], null, null, null, null, null)));
        };
        var result = await app.Send(Guid.NewGuid(), Guid.NewGuid(), new(exportMessage, null, null, false, []));
        Assert.Null(result.Error);
        Assert.NotNull(result.Document);
        var artifact = await app.Resume(result.Resume!.ResumeId);
        Assert.Equal(paraphrase, artifact.ProfessionalSummary);
        Assert.Equal("Archivist", artifact.ProfessionalTitle);
        Assert.Equal(capability, Assert.Single(artifact.TechnicalSkills));
        Assert.Equal(2, Assert.Single(artifact.SupportingEvidence, item => item.Key.StartsWith("skills:", StringComparison.Ordinal)).Value.Length);
        var operation = Assert.Single(app.Traces);
        Assert.Equal(2, operation["VerificationCalls"]);
        Assert.Equal(1400, operation["VerificationInputTokens"]);
        Assert.Equal(200, operation["VerificationOutputTokens"]);
        Assert.Equal(app.Provider.Calls * 700, operation["InputTokens"]);
        Assert.Equal(app.Provider.Calls * 100, operation["OutputTokens"]);
        Assert.Equal(app.Provider.Calls - 2, operation["AgentLoopCalls"]);
        Assert.Equal((app.Provider.Calls - 2) * 700, operation["AgentLoopInputTokens"]);
        Assert.Equal((app.Provider.Calls - 2) * 100, operation["AgentLoopOutputTokens"]);
        Assert.Equal(2, app.ProviderRequests.Count(item => Equals(item["Purpose"], "verification")));
        Assert.Contains(app.ContextEvents, item => Equals(item["CompactionReason"], "scoped_repair"));
        Assert.DoesNotContain(unsupported, string.Join(" ", app.ToolExecutions.SelectMany(item => item.Values)));
    }

    [Fact]
    public void NumericClaimCannotPassThroughToTheSupportCheckerWithoutADocumentedNumber()
    {
        const string fact = "Cataloged recordings.";
        var profile = Profile("Archivist", fact, false);
        var evidence = new CareerAgentEvidence(profile, 1_000);
        var items = evidence.Read(0, 8000).Items;
        var id = items.Single(item => item.Text == fact).Id;
        var draft = new CareerResumeDraft(new("Archivist", [items.Single(item => item.Text == "Archivist").Id]),
            new("Cataloged 900 recordings.", [id]), null, null, null, null, null, null);
        var error = Assert.Throws<CareerToolException>(() => CareerAgentArtifacts.Assemble(draft, null, profile, evidence, "", null, false, []));
        Assert.Equal("unsupported_number", error.Error.Code);
        var issue = Assert.Single(error.Error.Issues!);
        Assert.Equal("unsupported_metric", issue.ReasonCode);
        Assert.Equal("summary.text", issue.Path);
        Assert.Equal([id], issue.EvidenceIds);
    }

    [Fact]
    public async Task ReopeningConversationAndPastingSameListingKeepsSavedVersionOne()
    {
        const string listing = "Archive collections specialist.\nWork with sound collections.";
        const string fact = "Cataloged recordings.";
        await using var app = await CareerTestApp.StartAsync(Profile("Archivist", fact, false));
        app.Provider.Next = request =>
        {
            if (ToolResult(request, "save_resume") is not null)
                return Answer("Saved Version 1.");
            if (ToolResult(request, "get_candidate_profile") is not { } evidence)
                return Calls(Call("get_candidate_profile", new { offset = 0 }));
            return Calls(Call("save_resume", new CareerResumeDraft(new("Archivist", [FindEvidence(evidence, "Archivist")]),
                new(fact, [FindEvidence(evidence, fact)]), null, null, null, null, null, null)));
        };
        var conversation = Guid.NewGuid();
        var saved = await app.Send(conversation, Guid.NewGuid(), new("Save a resume.", listing, null, false, []));
        var reopened = await AgentWorkflowClient.GetCareerContextAsync(app.Client, conversation, CancellationToken.None);
        Assert.Equal(saved.Resume!.ResumeId, reopened!.ActiveResume!.Resume!.ResumeId);
        var web = new AgentConversationState();
        web.SetCareerContext(conversation, reopened.ListingFingerprint);
        Assert.Equal(conversation, web.SelectCareerConversation(null));
        Assert.Equal(conversation, web.SelectCareerConversation(" " + listing + " "));
        Assert.Equal(conversation, web.SelectCareerConversation(listing.ReplaceLineEndings("\r\n")));
        var different = web.SelectCareerConversation("A different posting.");
        Assert.NotEqual(conversation, different);

        app.Provider.Next = request =>
        {
            if (ToolResult(request, "get_resume") is not { } found)
                return Calls(Call("get_resume", new { version = 1 }));
            Assert.Equal(saved.Resume.ResumeId, found.GetProperty("resumeId").GetGuid());
            if (ToolResult(request, "export_resume") is not { } exported)
                return Calls(ExportCall("export Version 1.", 1));
            Assert.Equal(saved.Resume.ResumeId, exported.GetProperty("resumeId").GetGuid());
            return Answer("Here is Version 1 and its DOCX.");
        };
        var same = await app.Send(conversation, Guid.NewGuid(), new("Find and export Version 1.", listing.ReplaceLineEndings("\r\n"), null, false, []));
        Assert.Equal("previously_saved", same.ResumeStatus);
        Assert.Equal(saved.Resume.ResumeId, same.Resume!.ResumeId);
        Assert.NotNull(same.Document);

        app.Provider.Next = request =>
        {
            if (ToolResult(request, "get_resume") is not { } found)
                return Calls(Call("get_resume", new { version = 1 }));
            Assert.Equal("not_found", found.GetProperty("status").GetString());
            return Answer("There is no resume in this conversation.");
        };
        var independent = await app.Send(different, Guid.NewGuid(), new("Find Version 1.", "A different posting.", null, false, []));
        Assert.Null(independent.Resume);
        Assert.Equal(fact, (await app.Resume(saved.Resume.ResumeId)).ProfessionalSummary);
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

    private static JsonElement? Observe(AiRequest request, string name)
    {
        var recent = request.History.OfType<AiToolResultMessage>().LastOrDefault(item => item.Call.Name == name);
        if (recent is not null)
            return recent.Result;
        var continuation = request.History.OfType<AiUserMessage>().LastOrDefault(item => item.Text.StartsWith("{\"context\":", StringComparison.Ordinal));
        if (continuation is null)
            return null;
        using var json = JsonDocument.Parse(continuation.Text);
        JsonElement? result = null;
        foreach (var item in json.RootElement.GetProperty("toolResults").EnumerateArray().Where(item => item.GetProperty("tool").GetString() == name))
            result = item.GetProperty("result").Clone();
        return result;
    }

    private static AiToolCall Call(string name, object arguments) => new(name, JsonSerializer.SerializeToElement(arguments, Json));
    private static AiToolCall ExportCall(string quote, int? version = null) => Call("export_resume", new { version, requestExcerpt = quote });
    private static AiAssistantMessage Calls(params AiToolCall[] calls) => new("", calls);
    private static AiAssistantMessage Answer(string text) => new(text, []);

    private sealed class ScriptedProvider : IAiModelProvider
    {
        public Func<AiRequest, AiAssistantMessage> Next { get; set; } = _ => throw new InvalidOperationException();
        public int Calls { get; private set; }
        public int VerificationCalls { get; private set; }
        public Func<AiRequest, CareerGroundingRejection[]>? Grounding { get; set; }
        public int? ReportedInput { get; set; }
        public List<string> Executed { get; } = [];

        public Task<AiAssistantMessage> GenerateAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (ReportedInput is int input)
                AiTurnMetrics.Record(input, 100);
            if (request.OutputSchema is not null)
            {
                VerificationCalls++;
                var issues = Grounding?.Invoke(request) ?? [];
                return Task.FromResult(Answer(JsonSerializer.Serialize(new CareerGroundingResult(issues), Json)));
            }
            Assert.Equal(CareerAgentTools.Catalog, request.Tools);
            var reply = Next(request);
            Executed.AddRange(reply.ToolCalls.Select(tool => tool.Name));
            return Task.FromResult(reply);
        }
    }

    private sealed class CareerWireHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var input = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Requests.Add(input);
            object response = Requests.Count == 1
                ? new { type = "function_call", id = "fc_test", call_id = "call_cv", name = "read_master_cv",
                    arguments = "{\"offset\":0}", status = "completed" }
                : new { type = "message", id = "msg_test", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = "Your saved experience includes mentoring.", annotations = Array.Empty<object>() } } };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id = "resp_test", @object = "response", status = "completed",
                    output = new[] { response }, usage = new { input_tokens = 11, output_tokens = 3, total_tokens = 14,
                        input_tokens_details = new { cached_tokens = 4 }, output_tokens_details = new { reasoning_tokens = 1 } } })
            };
        }
    }

    private sealed class CareerTrace : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<IReadOnlyDictionary<string, object?>> Entries { get; } = new();
        public ConcurrentQueue<IReadOnlyDictionary<string, object?>> ProviderRequests { get; } = new();
        public ConcurrentQueue<IReadOnlyDictionary<string, object?>> ToolExecutions { get; } = new();
        public ConcurrentQueue<IReadOnlyDictionary<string, object?>> ContextEvents { get; } = new();
        public ConcurrentQueue<IReadOnlyDictionary<string, object?>> BudgetEvents { get; } = new();
        public ILogger CreateLogger(string categoryName) => categoryName.EndsWith(nameof(CareerAgentService), StringComparison.Ordinal)
            ? this : NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> properties)
                return;
            var entry = properties.ToDictionary(item => item.Key, item => item.Value);
            if (entry.ContainsKey("Outcome"))
                Entries.Enqueue(entry);
            else if (entry.ContainsKey("RequestSequence"))
                ProviderRequests.Enqueue(entry);
            else if (entry.ContainsKey("ToolOrder"))
                ToolExecutions.Enqueue(entry);
            else if (entry.ContainsKey("CompactionReason"))
                ContextEvents.Enqueue(entry);
            else if (entry.ContainsKey("AdmissionReason"))
                BudgetEvents.Enqueue(entry);
        }
        public void Dispose() { }
    }

    private sealed class CareerTestApp(WebApplication app, SqliteConnection connection, HttpClient client, ScriptedProvider provider, CareerTrace trace)
        : IAsyncDisposable
    {
        public HttpClient Client => client;
        public ScriptedProvider Provider => provider;
        public IReadOnlyCollection<IReadOnlyDictionary<string, object?>> Traces => trace.Entries;
        public IReadOnlyCollection<IReadOnlyDictionary<string, object?>> ProviderRequests => trace.ProviderRequests;
        public IReadOnlyCollection<IReadOnlyDictionary<string, object?>> ToolExecutions => trace.ToolExecutions;
        public IReadOnlyCollection<IReadOnlyDictionary<string, object?>> ContextEvents => trace.ContextEvents;
        public IReadOnlyCollection<IReadOnlyDictionary<string, object?>> BudgetEvents => trace.BudgetEvents;

        public static async Task<CareerTestApp> StartAsync(CandidateProfile? profile, bool enabled = true, bool failProfileRead = false,
            IAiModelProvider? wireProvider = null, bool rejectResumeSave = false, Dictionary<string, string>? settings = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<JobPilotDbContext>().UseSqlite(connection).Options;
            var provider = new ScriptedProvider();
            var trace = new CareerTrace();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            if (!enabled)
                builder.Configuration["CareerAgent:Enabled"] = "false";
            foreach (var (key, value) in settings ?? [])
                builder.Configuration[key] = value;
            builder.Configuration["CandidateProfile:Path"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "fixture.json");
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(trace);
            builder.Services.AddScoped<JobPilotDbContext>(_ => new WorkflowDb(options));
            builder.Services.AddSingleton(wireProvider ?? provider);
            builder.Services.AddSingleton(new AiProviderSelection("OpenAI", wireProvider is null ? "mock-model" : "gpt-6-luna"));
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
                if (profile is not null)
                {
                    database.CareerProfiles.Add(new() { Id = 1, Version = "fixture", ProfileJson = JsonSerializer.Serialize(profile, Json) });
                    await database.SaveChangesAsync();
                }
                if (failProfileRead)
                    await database.Database.ExecuteSqlRawAsync("DROP TABLE CareerProfiles");
                if (rejectResumeSave)
                    await database.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER prevent_resume_save BEFORE UPDATE OF ResumeJson ON AgentWorkflows
                        WHEN NEW.ResumeJson IS NOT NULL BEGIN SELECT RAISE(ABORT, 'synthetic save failure'); END
                        """);
            }
            app.MapAgentWorkflows();
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Add("X-JobPilot-Profile-Write", "1");
            return new(app, connection, client, provider, trace);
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
