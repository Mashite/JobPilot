using System.Text.Json;

namespace JobPilot.Api.Services.Agent;

internal static class CareerAgentTools
{
    private static readonly object Text = new { type = "string" };
    private static readonly object Integer = new { type = "integer" };
    private static readonly object OptionalText = new { type = new[] { "string", "null" } };
    private static readonly object OptionalInteger = new { type = new[] { "integer", "null" } };
    private static readonly object EvidenceIds = List(Text);
    private static readonly object Statement = Shape([("text", Text), ("evidenceIds", EvidenceIds)]);
    private static readonly object Draft = Shape([
        ("headline", Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true)),
        ("summary", Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true)),
        ("skills", List(Shape([("text", Text), ("category", Text), ("evidenceIds", EvidenceIds)]), optional: true)),
        ("experience", List(Shape([("roleIndex", Integer), ("highlights", List(Statement))]), optional: true)),
        ("projects", List(Statement, optional: true)),
        ("format", OptionalText), ("targetTitle", OptionalText), ("targetEmployer", OptionalText)
    ]);

    public static readonly IReadOnlyList<Ai.AiTool> Catalog =
    [
        Tool("get_candidate_profile", "Read structured career facts and evidence IDs. Start at offset 0 and continue at nextOffset.",
            Shape([("offset", Integer)])),
        Tool("read_master_cv", "Read available Master CV context including imported document sections. Start at offset 0 and continue at nextOffset.",
            Shape([("offset", Integer)])),
        Tool("get_job_description", "Read the current listing. Start at offset 0 and continue at nextOffset.", Shape([("offset", Integer)])),
        Tool("get_job_analysis", "Retrieve a saved assessment for the current job.", Shape([])),
        Tool("save_job_analysis", "Save a contextual assessment. Use exact listing excerpts and cite returned verified career IDs for supported, transferable, and confirmed gap findings.",
            Shape([("roleTitle", Text), ("overview", Text), ("qualifications", List(Shape([
                ("requirement", Text), ("listingExcerpt", Text), ("importance", Choice("required", "preferred", "unclear")),
                ("group", Text), ("status", Choice("supported", "transferable", "unverified", "confirmed_gap")),
                ("explanation", Text), ("evidenceIds", EvidenceIds)])))])),
        Tool("get_resume", "Read the active resume or a saved version by number. Use null for active.", Shape([("version", OptionalInteger)])),
        Tool("save_resume", "Save a first draft with a cited headline and summary, optional cited skills, highlights, and projects. Use arbitrary skill category labels. Cite verified IDs. Use null for unspecified fields.",
            Draft),
        Tool("save_resume_revision", "Save changes to the active resume. Supply its ID, set only requested changes, and use null for unchanged fields. Cite changed claims. Keep target metadata null.",
            Shape([("resumeId", Text), ("changes", Draft)])),
        Tool("export_resume", "Render a saved resume as DOCX. Use null for the active version.", Shape([("version", OptionalInteger)]))
    ];

    public static readonly JsonElement GroundingSchema =
        JsonSerializer.SerializeToElement(Shape([("unsupportedClaims", List(Integer))]));

    private static Ai.AiTool Tool(string name, string description, object schema) =>
        new(name, description, JsonSerializer.SerializeToElement(schema));

    private static object Choice(params string[] choices) => new { type = "string", @enum = choices };

    private static object List(object items, bool optional = false) =>
        optional ? new { type = new[] { "array", "null" }, items } : new { type = "array", items };

    private static object Shape((string Name, object Schema)[] fields, bool optional = false) => new
    {
        type = optional ? (object)new[] { "object", "null" } : "object",
        properties = fields.ToDictionary(field => field.Name, field => field.Schema),
        required = fields.Select(field => field.Name).ToArray(),
        additionalProperties = false
    };
}
