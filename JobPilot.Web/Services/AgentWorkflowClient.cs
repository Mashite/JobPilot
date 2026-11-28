using System.Net.Http.Json;
using System.Text.Json;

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

    private static HttpRequestMessage LocalRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-JobPilot-Profile-Write", "1");
        return request;
    }

    private sealed record AssistantMode(bool? CareerAgentEnabled);
}
