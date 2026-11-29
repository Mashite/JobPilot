using System.Text.Json;

namespace JobPilot.Api.Services.Agent;

internal static class CareerAgentTools
{
    private static readonly object Text = new { type = "string" };
    private static readonly object Integer = new { type = "integer" };
    private static readonly object OptionalText = new { type = new[] { "string", "null" } };
    private static readonly object OptionalInteger = new { type = new[] { "integer", "null" } };
    private static readonly object EvidenceIds = new { type = "array", items = Text, maxItems = 8,
        description = "Use one to eight distinct verified evidence IDs for positive claims. Leave empty only for an unverified job qualification." };
    private static readonly object Statement = Shape([("text", Text), ("evidenceIds", EvidenceIds)]);
    private static readonly string SkillLimits = string.Join(", ", new[] { "concise", "standard", "detailed" }.Select(format =>
    {
        var budget = ResumeBudget.Resolve(format);
        return $"{format}: {budget.Skills} skills and {budget.MaxWords} total words";
    }));
    private static readonly object SkillItems = Shape([
        ("text", new { type = "string", description = $"Distinct skill name, up to {CareerAgentArtifacts.SkillNameLimit} characters." }),
        ("category", new { type = "string", description = $"Nonempty model-chosen label, up to {CareerAgentArtifacts.CategoryLimit} characters." }),
        ("evidenceIds", EvidenceIds)]);
    private static object Draft(bool revision) => Shape([
        ("headline", revision ? Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true) : Statement),
        ("summary", revision ? Shape([("text", Text), ("evidenceIds", EvidenceIds)], optional: true) : Statement),
        ("skills", new { type = new[] { "array", "null" }, items = SkillItems, maxItems = ResumeBudget.Resolve("detailed").Skills,
            description = $"Use distinct names and verified evidence. Format limits: {SkillLimits}." }),
        ("experience", List(Shape([("roleIndex", Integer), ("highlights", List(Statement))]), optional: true)),
        ("projects", List(Statement, optional: true)),
        ("format", new { type = new[] { "string", "null" }, @enum = new string?[] { "concise", "standard", "detailed", null } }),
        ("targetTitle", OptionalText), ("targetEmployer", OptionalText)
    ]);

    public static readonly IReadOnlyList<Ai.AiTool> Catalog =
    [
        Tool("get_candidate_profile", "Read a compact career overview and representative evidence IDs. Use offset 0. Use read_master_cv for more source detail.",
            Shape([("offset", Integer)])),
        Tool("read_master_cv", "Read detailed, previously unread Master CV evidence. Use offset 0 or nextOffset. Set focus to null for broad retrieval, or use a source ID or search phrase for focused retrieval.",
            Shape([("offset", Integer), ("focus", OptionalText)])),
        Tool("get_job_description", "Read the current listing. Start at offset 0 and continue at nextOffset.", Shape([("offset", Integer)])),
        Tool("get_job_analysis", "Retrieve a saved assessment for the current job.", Shape([])),
        Tool("save_job_analysis", "Persist the requested assessment. A successful save completes a request to save an assessment. Cite verified evidence and exact listing excerpts.",
            Shape([("roleTitle", Text), ("overview", Text), ("qualifications", List(Shape([
                ("requirement", Text), ("listingExcerpt", Text), ("importance", Choice("required", "preferred", "unclear")),
                ("group", Text), ("status", Choice("supported", "transferable", "unverified", "confirmed_gap")),
                ("explanation", Text), ("evidenceIds", EvidenceIds)])))])),
        Tool("get_resume", "Read a saved version by number, or null for active. Returns not_found if none exists.", Shape([("version", OptionalInteger)])),
        Tool("save_resume", "Create and save the first resume. Success completes creation. Export is separate. Headline and summary require {text,evidenceIds}. Skills use {text,category,evidenceIds}. Experience uses {roleIndex,highlights} with verified IDs from that role. Projects use {text,evidenceIds}. Use null for unused fields and exact listing text or null for target metadata. JobPilot supplies the name, dates, education and credentials.",
            Draft(revision: false)),
        Tool("save_resume_revision", "Save requested changes to the active resume. Success completes revision. Export is separate. Supply the resume ID, cite changed claims, and use null for unchanged fields and target metadata.",
            Shape([("resumeId", Text), ("changes", Draft(revision: true))])),
        Tool("repair_resume_draft", "Apply a scoped correction to the unsaved draft in this turn, then validate and save it. Use the returned draft ID and select only affected fields. Set all other fields in changes to null.",
            Shape([("draftId", Text), ("fields", List(Choice(CareerPendingDraft.Sections))), ("changes", Draft(revision: true))])),
        Tool("export_resume", "Create a downloadable DOCX only when the current user request asks for or confirms a download. Creating, saving, and revising alone do not request export. Quote the words that express or confirm that outcome. Use null for the active saved version or a number for an earlier saved version.",
            Shape([("version", OptionalInteger), ("requestExcerpt", Text)]))
    ];

    public static readonly JsonElement GroundingSchema =
        JsonSerializer.SerializeToElement(Shape([("issues", List(Shape([("index", Integer), ("reason", Choice(CareerGrounding.ReasonCodes))])))]));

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
