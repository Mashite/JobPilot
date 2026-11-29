using System.Text.Json;
using System.Text.RegularExpressions;
using JobPilot.Api.Data;
using JobPilot.Api.Data.Entities;
using JobPilot.Api.Endpoints;
using JobPilot.Api.Models.Resume;
using JobPilot.Api.Services.Ai;
using Microsoft.EntityFrameworkCore;

namespace JobPilot.Api.Services.Agent;

internal sealed record ManualResumeVersion(Guid ResumeId, GeneratedResume Resume, int? ApplicationId);

internal sealed partial class AgentWorkflowService
{
    private static readonly string[] EditableSections = ["headline", "summary", "skills", "experience", "projects"];
    private static readonly JsonElement ResumeActionSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object", properties = new
        {
            action = new { type = "string", @enum = new[] { "revise_resume", "restore_resume_version", "get_resume", "respond" } },
            sections = new { type = "array", items = new { type = "string", @enum = EditableSections } },
            format = new { type = new[] { "string", "null" } },
            shorter = new { type = "boolean" },
            version = new { type = new[] { "integer", "null" } }
        },
        required = new[] { "action", "sections", "format", "shorter", "version" }, additionalProperties = false
    });

    internal async Task<AgentWorkflowView?> GetActiveResumeAsync(Guid conversation, CancellationToken token)
    {
        var current = await ActiveVersionAsync(conversation, token);
        return current is null ? null : View(current);
    }

    internal async Task<AgentWorkflowView?> FollowUpAsync(Guid conversation, Guid operation, string message, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        if (!gate.Active.TryAdd(conversation, 0))
            return null;
        try
        {
            var root = await FindAsync(conversation, deadline.Token);
            var current = await ActiveVersionAsync(conversation, deadline.Token);
            if (root is null || current is null || ReadResume(current) is not { } baseline)
                return Failure(operation, "This conversation has no active resume. Open the relevant conversation first.", false);
            var hash = JobRequirementCache.Key(message);
            if (await FindAsync(operation, deadline.Token) is { } previous)
                return previous.ConversationId == conversation && previous.InputHash == hash ? View(previous) : null;

            var intentReply = await provider.GenerateAsync(new AiRequest("""
                You are a personal career assistant with an active saved resume. Select a tool for the user's request.
                Use revise_resume for natural-language changes to the active resume. Select only the requested sections.
                An explicit request to regenerate the active resume may edit all writing sections using the same job.
                Manufacturing or project emphasis and requests to add duties normally affect experience.
                When the user wants the professional summary to be more job-specific, concrete, or less generic, select just summary.
                When the user names the summary as the target, keep the emphasis changes in the summary. Requests to shorten the whole resume may edit all writing sections.
                Use format concise for one page, standard for two pages, detailed for three pages, and null to keep the current format.
                Use shorter only for a shorter draft in the current concise format without an explicit page count.
                Use restore_resume_version to restore an earlier version, with null version meaning the immediately preceding version.
                Use get_resume to show the active resume or retrieve a named version without activating it.
                Use respond for other questions. The active resume is already identified. Classify only.
                """, [new AiUserMessage(message)], ResumeActionSchema, Operation: AiOperation.Agent), deadline.Token);
            var action = AiOutput.ReadJson<ResumeAction>(intentReply.Text, "resume action");
            var version = current.ResumeVersion ?? 1;
            GeneratedResume next;
            string summary;
            switch (action.Action)
            {
                case "get_resume":
                {
                    var requested = action.Version is int number ? await FindVersionAsync(root, number, deadline.Token) : current;
                    return requested is null ? Failure(operation, "That resume version could not be found.", false) :
                        new(operation, "completed", "completed", null, "Here is the requested resume version.", false, null, View(requested).Resume);
                }
                case "restore_resume_version":
                {
                    var previousVersion = action.Version ?? version - 1;
                    if (previousVersion >= version || await FindVersionAsync(root, previousVersion, deadline.Token) is not { } source ||
                        ReadResume(source) is not { } restored)
                        return Failure(operation, "There is no earlier resume with that version number.", false);
                    next = restored;
                    summary = $"Restored the content from version {previousVersion}. Earlier versions are still available.";
                    break;
                }
                case "revise_resume":
                {
                    var format = RequestedFormat(message) ?? action.Format?.Trim().ToLowerInvariant();
                    if (format is not (null or "concise" or "standard" or "detailed") ||
                        (action.Sections ?? []).Any(section => !EditableSections.Contains(section)))
                        throw new AiProviderException("The assistant returned an invalid resume revision plan.");
                    var sections = (action.Sections ?? []).ToHashSet(StringComparer.Ordinal);
                    var summaryOnly = Regex.IsMatch(message, @"\b(?:only|just)\s+(?:the\s+|my\s+)?(?:professional\s+)?summary\b|\bsummary\s+only\b",
                        RegexOptions.IgnoreCase);
                    if (summaryOnly)
                    {
                        sections = ["summary"];
                        format = null;
                    }
                    else if (format is not null && (format != baseline.Format || sections.Count == 0) || action.Shorter)
                        sections.UnionWith(EditableSections);
                    if (sections.Count == 0)
                        return Failure(operation, "Specify which resume section or content you want to change.", false);
                    var profile = (await profiles.GetSnapshotAsync(deadline.Token)).Profile;
                    next = await resumes.ReviseAsync(baseline, profile, root.JobDescription, ReadAnalysis(root), message, sections,
                        format, !summaryOnly && action.Shorter && format is null, deadline.Token);
                    summary = "Revised " + string.Join(", ", EditableSections.Where(sections.Contains)) +
                        (next.Format != baseline.Format ? $" in the {next.Format} format." : ".");
                    break;
                }
                case "respond":
                {
                    var reply = await provider.GenerateAsync(new AiRequest(
                        "Answer the career question concisely. A saved resume is active. Do not claim you changed it.",
                        [new AiUserMessage(message)], Operation: AiOperation.FinalResponse), deadline.Token);
                    return new(operation, "completed", "completed", null, reply.Text, false, null, null);
                }
                default:
                    throw new AiProviderException("The assistant returned an unknown resume action.");
            }
            if (SameContent(baseline, next))
                return new(operation, "completed", "completed", null, "The current saved version already contains this content.", false,
                    null, View(current).Resume);
            return View(await SaveVersionAsync(root, current, operation, hash, next, current.JobApplicationId, summary, deadline.Token));
        }
        catch (AiProviderException ex)
        {
            return Failure(operation, ex.Message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return Failure(operation, "The resume revision timed out. The saved version is still available.");
        }
        finally
        {
            gate.Active.TryRemove(conversation, out _);
        }
    }

    internal async Task<AgentWorkflowView?> SaveManualVersionAsync(Guid conversation, Guid operation, ManualResumeVersion request,
        CancellationToken token)
    {
        if (!gate.Active.TryAdd(conversation, 0))
            return null;
        try
        {
            var root = await FindAsync(conversation, token);
            var current = await ActiveVersionAsync(conversation, token);
            if (root is null || current is null || ReadResume(current) is not { } baseline)
                return Failure(operation, "This conversation has no active resume.", false);
            var hash = JobRequirementCache.Key(JsonSerializer.Serialize(request, Json));
            if (await FindAsync(operation, token) is { } previous)
                return previous.ConversationId == conversation && previous.InputHash == hash ? View(previous) : null;
            if (current.Id != request.ResumeId)
                return Failure(operation, "A newer version exists. Open the latest conversation version before saving changes.", false);
            if (current.JobApplicationId is int existing && request.ApplicationId is int selected && existing != selected)
                return Failure(operation, "This conversation is already linked to a different application.", false);
            var application = request.ApplicationId ?? current.JobApplicationId;
            var revised = request.Resume;
            var budget = ResumeBudget.Resolve(baseline.Format);
            revised.Format = baseline.Format;
            revised.TargetJobTitle = baseline.TargetJobTitle;
            revised.TargetEmployer = baseline.TargetEmployer;
            var editedQuality = ResumeQualityValidator.Validate(revised, budget, revised.Experiences.Select(_ => int.MaxValue).ToArray(),
                0, [], [], revised.IncludeContact, checkSummary: false, checkExperience: false);
            revised.Quality = editedQuality with { Warnings = [.. editedQuality.Warnings, .. editedQuality.Errors], Errors = [] };
            if (SameContent(baseline, revised) && application == current.JobApplicationId)
                return View(current);
            revised.SupportingEvidence = [];
            return View(await SaveVersionAsync(root, current, operation, hash, revised, application,
                "Saved the changes from Resume Editor.", token));
        }
        catch (AiProviderException ex)
        {
            return Failure(operation, ex.Message, false);
        }
        finally
        {
            gate.Active.TryRemove(conversation, out _);
        }
    }

    private async Task<AgentWorkflowRecord> SaveVersionAsync(AgentWorkflowRecord root, AgentWorkflowRecord current, Guid id,
        string hash, GeneratedResume resume, int? applicationId, string summary, CancellationToken token)
    {
        await using var transaction = database.Database.IsRelational() ? await database.Database.BeginTransactionAsync(token) : null;
        var row = await StageVersionAsync(database, root, current, id, hash, resume, applicationId, summary, token);
        await database.SaveChangesAsync(token);
        if (transaction is not null)
            await transaction.CommitAsync(token);
        return row;
    }

    internal static async Task<AgentWorkflowRecord> StageVersionAsync(JobPilotDbContext database, AgentWorkflowRecord root,
        AgentWorkflowRecord current, Guid id, string hash, GeneratedResume resume, int? applicationId, string summary, CancellationToken token)
    {
        var employer = root.Employer;
        if (applicationId is int jobId)
        {
            employer = await JobApplicationEndpoints.LockApplications(database).Where(job => job.Id == jobId)
                .Select(job => job.CompanyName).SingleOrDefaultAsync(token)
                ?? throw new AiProviderException("The linked application is no longer available.");
            await JobApplicationEndpoints.AddResumeIfChanged(database, jobId, resume, token);
        }
        var row = new AgentWorkflowRecord
        {
            Id = id, InputHash = hash, ConversationId = root.Id, ResumeVersion = (current.ResumeVersion ?? 1) + 1,
            JobApplicationId = applicationId, Employer = employer, JobDescription = root.JobDescription,
            Stage = "completed", State = "completed", Reply = summary, ResumeJson = JsonSerializer.Serialize(resume, Json)
        };
        database.AgentWorkflows.Add(row);
        return row;
    }

    private async Task<AgentWorkflowRecord?> ActiveVersionAsync(Guid conversation, CancellationToken token) =>
        await database.AgentWorkflows.AsNoTracking().Where(row =>
                row.ConversationId == conversation || row.Id == conversation && row.ConversationId == null && row.ResumeJson != null)
            .OrderByDescending(row => row.ResumeVersion).FirstOrDefaultAsync(token);

    private async Task<AgentWorkflowRecord?> FindVersionAsync(AgentWorkflowRecord root, int version, CancellationToken token) =>
        version == 1 ? root : await database.AgentWorkflows.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ConversationId == root.Id && row.ResumeVersion == version, token);

    internal static bool SameContent(GeneratedResume first, GeneratedResume second)
    {
        static string Content(GeneratedResume value)
        {
            var fields = JsonSerializer.SerializeToNode(value, Json)!.AsObject();
            fields.Remove("quality");
            fields.Remove("supportingEvidence");
            return fields.ToJsonString(Json);
        }
        return Content(first) == Content(second);
    }

    private static string? RequestedFormat(string userMessage)
    {
        var match = Regex.Match(userMessage, @"\b(?:(one|1)|(two|2)|(three|3))[- ]pages?\b", RegexOptions.IgnoreCase);
        return !match.Success ? null : match.Groups[1].Success ? "concise" : match.Groups[2].Success ? "standard" : "detailed";
    }

    private static AgentWorkflowView Failure(Guid operation, string message, bool retry = true) =>
        new(operation, "revising_resume", "failed", message, null, retry, null, null);

    private sealed record ResumeAction(string Action, string[] Sections, string? Format, bool Shorter, int? Version);
}
