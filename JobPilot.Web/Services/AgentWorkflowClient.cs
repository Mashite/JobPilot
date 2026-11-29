using System.Net.Http.Json;
using System.Text.Json;
using JobPilot.Web.Models.Agent;

namespace JobPilot.Web.Services;

internal static class AgentWorkflowClient
{
    public static HttpRequestMessage Request(HttpMethod method, Guid id, string suffix = "")
        => LocalRequest(method, $"api/agent/workflows/{id:D}{suffix}");

    public static async Task<bool> GetCareerAgentModeAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var request = LocalRequest(HttpMethod.Get, "api/agent/assistant-mode");
        using var response = await client.SendAsync(request, cancellationToken);
        await response.EnsureJobPilotSuccessAsync(cancellationToken);
        var mode = await response.Content.ReadFromJsonAsync<AssistantMode>(cancellationToken);
        return mode?.CareerAgentEnabled ?? throw new JsonException("The API did not report the Assistant mode.");
    }

    public static async Task<CareerConversationContext?> GetCareerContextAsync(HttpClient client, Guid id, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, id, "/career-context");
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        await response.EnsureJobPilotSuccessAsync(cancellationToken);
        return await response.Content.ReadFromJsonAsync<CareerConversationContext>(cancellationToken) ?? throw new JsonException();
    }

    private static HttpRequestMessage LocalRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-JobPilot-Profile-Write", "1");
        return request;
    }

    private sealed record AssistantMode(bool? CareerAgentEnabled);
}
