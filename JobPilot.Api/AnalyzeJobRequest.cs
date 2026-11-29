using JobPilot.Api.Models;

namespace JobPilot.Api;

public record AnalyzeJobRequest(string JobDescription);

public record GenerateResumeRequest(
    string JobDescription, List<string>? ConfirmedSkills = null, List<string>? ConfirmedEvidence = null,
    bool IncludeAllExperiences = true, string? ResumeFormat = null, bool IncludeContact = true,
    string? TargetJobTitle = null, bool Shorter = false, List<string>? EvidenceIds = null, JobMatchResult? Analysis = null);
