using System.Data.Common;
using JobPilot.Api.Models.Agent;
using JobPilot.Api.Services;
using JobPilot.Api.Services.Agent;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobPilot.Api.Endpoints;

internal static class AgentWorkflowEndpoints
{
    public static void MapAgentWorkflows(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/agent/assistant-mode", (IConfiguration configuration) =>
            Results.Ok(new { careerAgentEnabled = IsCareerAgentEnabled(configuration) }))
            .AddEndpointFilter(ProfileEndpoints.RequireLocalProfileWriter)
            .AddEndpointFilter(HandleStorageError);
        var group = endpoints.MapGroup("/api/agent/workflows/{id:guid}")
            .AddEndpointFilter(ProfileEndpoints.RequireLocalProfileWriter)
            .AddEndpointFilter(HandleStorageError);
        group.MapPost("/career-turns/{operation:guid}", RunCareerTurnAsync);
        group.MapPost("", async (Guid id, AgentRequest request, AgentWorkflowService workflows, CancellationToken token) =>
        {
            if (id == Guid.Empty || string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 8_000 ||
                string.IsNullOrWhiteSpace(request.JobDescription) || request.JobDescription.Length > 80_000 ||
                !JobPilotEndpoints.IsResumeFormatValid(request.ResumeFormat))
                return Results.BadRequest("Supply a message and job listing within the input limits.");

            var result = await workflows.RunAsync(id, request.Message.Trim(), request.JobDescription.Trim(), token,
                request.ResumeFormat, request.IncludeContact);
            return result is null ? Results.Conflict("This workflow is already running or belongs to another request.") : Results.Ok(result);
        });
        group.MapGet("", async (Guid id, AgentWorkflowService workflows, CancellationToken token) =>
            await workflows.FindAsync(id, token) is { } row ? Results.Ok(AgentWorkflowService.View(row)) : Results.NotFound());
        group.MapGet("/analysis", async (Guid id, AgentWorkflowService workflows, CancellationToken token) =>
            await workflows.FindAsync(id, token) is { } row && AgentWorkflowService.ReadAnalysis(row) is { } analysis
                ? Results.Ok(analysis) : Results.NotFound());
        group.MapGet("/resume", async (Guid id, AgentWorkflowService workflows, CancellationToken token) =>
            await workflows.FindAsync(id, token) is { } row && AgentWorkflowService.ReadResume(row) is { } resume
                ? Results.Ok(new { resume, row.JobDescription, row.JobApplicationId,
                    ConversationId = row.ConversationId ?? row.Id, ResumeId = row.Id }) : Results.NotFound());
        group.MapGet("/active-resume", async (Guid id, AgentWorkflowService workflows, CancellationToken token) =>
            await workflows.GetActiveResumeAsync(id, token) is { } current ? Results.Ok(current) : Results.NotFound());
        group.MapGet("/career-context", async (Guid id, AgentWorkflowService workflows, CancellationToken token) =>
        {
            var root = await workflows.FindAsync(id, token);
            if (root is not { ConversationId: null })
                return Results.NotFound();
            return Results.Ok(new
            {
                listingFingerprint = string.IsNullOrWhiteSpace(root.JobDescription) ? null : JobRequirementCache.Key(CareerAgentService.NormalizeListing(root.JobDescription)),
                activeResume = await workflows.GetActiveResumeAsync(id, token)
            });
        });
        group.MapPost("/turns/{operation:guid}", async (Guid id, Guid operation, AgentRequest request,
            AgentWorkflowService workflows, CancellationToken token) =>
        {
            if (operation == Guid.Empty || operation == id || string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 8_000)
                return Results.BadRequest("Supply a valid resume conversation message.");
            return await workflows.FollowUpAsync(id, operation, request.Message.Trim(), token) is { } result
                ? Results.Ok(result) : Results.Conflict("A resume action is already running or this request was reused.");
        });
        group.MapPost("/resume/versions/{operation:guid}", async (Guid id, Guid operation, ManualResumeVersion request,
            AgentWorkflowService workflows, CancellationToken token) =>
        {
            if (operation == Guid.Empty || operation == id || string.IsNullOrWhiteSpace(request.Resume?.FullName))
                return Results.BadRequest("Resume full name is required.");
            return await workflows.SaveManualVersionAsync(id, operation, request, token) is { } result
                ? Results.Ok(result) : Results.Conflict("A resume action is already running or this request was reused.");
        });
    }

    private static async Task<IResult> RunCareerTurnAsync(Guid id, Guid operation, CareerAgentRequest request,
        [FromServices] CareerAgentService career, IConfiguration configuration, CancellationToken token)
    {
        if (!IsCareerAgentEnabled(configuration))
            return Results.NotFound("The Career Agent is disabled in the API configuration.");
        if (id == Guid.Empty || operation == Guid.Empty || id == operation || string.IsNullOrWhiteSpace(request.Message) ||
            request.Message.Length > 8_000 || request.JobDescription?.Length > 80_000 ||
            !JobPilotEndpoints.IsResumeFormatValid(request.ResumeFormat) ||
            request.History is { } history && (history.Length > 8 ||
                history.Any(turn => turn is null || turn.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(turn.Text) ||
                    turn.Text.Length > 4_000)))
            return Results.BadRequest("Supply a current message and conversation context within the input limits.");
        request = request with { Message = request.Message.Trim(), JobDescription = request.JobDescription?.Trim() };
        var result = await career.RunAsync(id, operation, request, token);
        return result is null ? Results.Conflict("The conversation is busy or the operation conflicts with its saved context.") : Results.Ok(result);
    }

    private static bool IsCareerAgentEnabled(IConfiguration configuration) =>
        configuration.GetValue("CareerAgent:Enabled", true);

    private static async ValueTask<object?> HandleStorageError(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Results.Conflict("A newer version was saved. Reopen the conversation and retry.");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Agent workflow storage is unavailable.",
                detail: ex is SqlException { Number: 208 } or DbUpdateException { InnerException: SqlException { Number: 208 } }
                    ? "Apply the JobPilot workflow migrations and retry."
                    : "Check the JobPilot database and retry this workflow.");
        }
    }
}
