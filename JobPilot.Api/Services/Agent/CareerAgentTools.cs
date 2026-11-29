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
    private static object Draft(bool revision) => Shape([
        ("headline", revision ? Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true) : Statement),
        ("summary", revision ? Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true) : Statement),
        ("skills", List(Shape([("text", Text), ("category", Text), ("evidenceIds", EvidenceIds)]), optional: true)),
        ("experience", List(Shape([("roleIndex", Integer), ("highlights", List(Statement))]), optional: true)),
        ("projects", List(Statement, optional: true)),
        ("format", new { type = new[] { "string", "null" }, @enum = new string?[] { "concise", "standard", "detailed", null } }),
        ("targetTitle", OptionalText), ("targetEmployer", OptionalText)
    ]);

    public static readonly IReadOnlyList<Ai.AiTool> Catalog =
    [
        Tool("get_candidate_profile", "Read previously unread structured career facts with evidence IDs and employment role indices. Start at offset 0 and use nextOffset.",
            Shape([("offset", Integer)])),
        Tool("read_master_cv", "Read previously unread Master CV evidence and stored import sections. This includes the structured profile. Use offset 0, the importedSectionsOffset, or nextOffset.",
            Shape([("offset", Integer)])),
        Tool("get_job_description", "Read the current listing. Start at offset 0 and continue at nextOffset.", Shape([("offset", Integer)])),
        Tool("get_job_analysis", "Retrieve a saved assessment for the current job.", Shape([])),
        Tool("save_job_analysis", "Save a contextual assessment. Use exact listing excerpts and cite returned verified career IDs for supported, transferable, and confirmed gap findings.",
            Shape([("roleTitle", Text), ("overview", Text), ("qualifications", List(Shape([
                ("requirement", Text), ("listingExcerpt", Text), ("importance", Choice("required", "preferred", "unclear")),
                ("group", Text), ("status", Choice("supported", "transferable", "unverified", "confirmed_gap")),
                ("explanation", Text), ("evidenceIds", EvidenceIds)])))])),
        Tool("get_resume", "Read a saved version by number, or null for active. Returns not_found if none exists.", Shape([("version", OptionalInteger)])),
        Tool("save_resume", "Save the first draft. Headline and summary require {text,evidenceIds}. Skills use {text,category,evidenceIds}. Experience uses {roleIndex,highlights} with verified IDs from that employment role. Projects use {text,evidenceIds}. Use null for unused fields and exact listing text or null for target metadata. JobPilot supplies the name, dates, education and credentials.",
            Draft(revision: false)),
        Tool("save_resume_revision", "Save changes to the active resume. Supply its ID, set only requested changes, and use null for unchanged fields. Cite changed claims. Keep target metadata null.",
            Shape([("resumeId", Text), ("changes", Draft(revision: true))])),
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
