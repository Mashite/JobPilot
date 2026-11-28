using System.Text.Json;
using JobPilot.Api.Services.Ai;

namespace JobPilot.Tests;

internal static class ResumeTestReply
{
    public static AiAssistantMessage For(AiRequest request, params string[] skills) =>
        new(Create(Assert.IsType<AiUserMessage>(Assert.Single(request.History)).Text, skills), []);

    public static string FromOllama(string request, params string[] skills)
    {
        using var json = JsonDocument.Parse(request);
        var message = json.RootElement.GetProperty("messages").EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() == "user").GetProperty("content").GetString();
        return Create(message!, skills);
    }

    private static string Create(string prompt, string[] skills)
    {
        using var input = JsonDocument.Parse(prompt);
        var evidence = input.RootElement.GetProperty("evidence").EnumerateArray().ToArray();
        var first = evidence[0].GetProperty("id").GetString();
        return JsonSerializer.Serialize(new
        {
            headline = new { text = "Technical Engineering Professional", evidenceIds = new[] { first } },
            summary = new[]
            {
                new { text = "Brings verified engineering experience to software delivery and technical operations.", evidenceIds = new[] { first } }
            },
            selectedSkills = skills,
            experience = evidence.Where(item => item.GetProperty("roleIndex").ValueKind == JsonValueKind.Number &&
                item.GetProperty("kind").GetString() is ("responsibility" or "achievement" or "project"))
                .DistinctBy(item => item.GetProperty("roleIndex").GetInt32()).Select(item => new
                {
                    roleIndex = item.GetProperty("roleIndex").GetInt32(),
                    text = "Contributed to engineering delivery through work on " +
                        item.GetProperty("text").GetString()!.TrimEnd('.').ToLowerInvariant() + ".",
                    evidenceIds = new[] { item.GetProperty("id").GetString() }
                }).ToArray(),
            projects = Array.Empty<object>()
        });
    }
}
