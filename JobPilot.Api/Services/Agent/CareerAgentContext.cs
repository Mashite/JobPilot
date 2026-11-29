using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using JobPilot.Api.Services.Ai;

namespace JobPilot.Api.Services.Agent;

internal static class CareerAgentContext
{
    public static string ToolKey(AiToolCall call)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        Write(call.Arguments);
        writer.Flush();
        return call.Name + "\n" + Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));

        void Write(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(property.Name);
                        Write(property.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var element in value.EnumerateArray())
                        Write(element);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Undefined:
                    writer.WriteNullValue();
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }

    public static string ToolSource(string tool) => tool switch
    {
        "get_candidate_profile" => "profile",
        "read_master_cv" => "masterCv",
        "get_job_description" => "listing",
        "get_job_analysis" => "analysis",
        "get_resume" => "resume",
        _ => "other"
    };

    public static bool IsResumeWrite(string tool) => tool is "save_resume" or "save_resume_revision" or "repair_resume_draft";
    public static bool IsArtifactWrite(string tool) => IsResumeWrite(tool) || tool == "save_job_analysis";
}
