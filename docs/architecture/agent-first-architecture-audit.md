# Agent-first architecture audit

**Status** — Proposed for approval, November 28, 2026

**Baseline** — Resume Generation V2 at `ef8495b302ca5fed5d04b6d0dc87629fd0a504eb`

Make AI Assistant the primary entry point for a job application workflow. Keep Job Analyzer, Master CV, Resume Editor, and Application Workspace available as direct entry points. Both chat and direct controls should invoke the same server-side operations. The model can interpret a request and draft language. Application code decides which operation is allowed, what evidence it can use, and what may be saved.

## Current architecture

JobPilot runs a Blazor web app, an ASP.NET Core API, and SQL Server through EF Core. Provider adapters implement `IAiModelProvider` for OpenAI, Gemini, and Ollama. The deployment documented in the repository is single-user and loopback-only.

| Entry point | Current flow |
| --- | --- |
| AI Assistant at `/ai-assistant` | The Blazor page starts a workflow and polls for progress. The API classifies intent, loads a Master CV snapshot, extracts requirements, performs matching, and optionally drafts a resume. It checkpoints requirements, semantic results, and the first draft in `AgentWorkflows`. Follow-up and editor endpoints can save new resume versions. |
| Stateless `POST /api/agent/chat` | A separate bounded model tool loop calls job matching and resume generation through HTTP back into the same API. It returns tool results in the response without using the durable workflow. |
| Job Analyzer at `/jobs` | The page coordinates matching, manual evidence review, generation, editing, export, and application save through individual endpoints. The API shares matching and generation components with the Assistant. |
| Resume Editor and Application Workspace | Chat resume versions are read with GUIDs. Application resume history is read with integer IDs from `SavedResumes`. A linked conversation save can write to both histories in a transaction. Standalone application saves write to application history. |

The audit uses the [Graphify workflow](../../.codex/skills/graphify/SKILL.md) for orientation and the committed source for findings. The graph reports an older commit than the V2 baseline. V2 already has evidence selection, summary planning, statement provenance, validation with bounded repair, scoped revision, and deterministic DOCX rendering. Those are the starting points for the proposal. [Generation](../../JobPilot.Api/Services/ResumeGeneratorService.cs) · [Revision](../../JobPilot.Api/Services/ResumeGeneratorService.Revision.cs) · [DOCX rendering](../../JobPilot.Api/Services/WordDocumentService.cs)

## Findings

| Priority | Architectural problem | Consequence and evidence |
| --- | --- | --- |
| High | Workflow policy differs across entry points. | The durable workflow can draft from verified CV evidence when requirement extraction fails. The stateless chat route blocks generation following a failed analysis tool call. Standalone endpoints also repeat profile and request validation across JSON and DOCX generation. Changes to one path can leave the others behind. [Durable workflow](../../JobPilot.Api/Services/Agent/AgentWorkflowService.cs) · [Stateless agent](../../JobPilot.Api/Services/Agent/JobPilotAgentService.cs) · [Direct endpoints](../../JobPilot.Api/Endpoints/JobPilotEndpoints.cs) |
| High | Workflow state, resume history, and operation receipts share one record shape. | A root workflow holds checkpoints and the initial draft. Later rows also act as version entries and, for successful writes, replay records. Read-only replies and no-op revisions return without writing a receipt. A repeated request can call the provider again or observe a later active version. The application history has its own identity and content deduplication. [Workflow record](../../JobPilot.Api/Data/Entities/AgentWorkflowRecord.cs) · [Follow-up and save](../../JobPilot.Api/Services/Agent/AgentWorkflowService.Revision.cs) · [Application history](../../JobPilot.Api/Endpoints/JobApplicationEndpoints.cs) |
| High | Progress and write coordination rely partly on the HTTP request and process memory. | The initial run and follow-up calls have deadlines. The active-operation gate is in memory. The filtered version index prevents duplicate persisted version numbers, but cannot prevent two processes from doing the same provider work. A retry needs a durable way to distinguish a completed write, an interrupted attempt, and another active worker. [Workflow execution](../../JobPilot.Api/Services/Agent/AgentWorkflowService.cs) · [Version index](../../JobPilot.Api/Migrations/20261127120000_AddConversationResumeVersions.cs) |
| High | Workflows lack an explicit persisted evidence context. | The main workflow can reuse saved matching output while reading the current Master CV for unfinished work. A revision reads the current profile while using the root’s saved listing and analysis. Standalone generation accepts analysis and evidence inputs from the request. Without recording the versions or provenance used, a later change can obscure which evidence informed a draft. [Workflow execution](../../JobPilot.Api/Services/Agent/AgentWorkflowService.cs) · [Follow-up](../../JobPilot.Api/Services/Agent/AgentWorkflowService.Revision.cs) · [Profile snapshot and version](../../JobPilot.Api/Services/CandidateProfileService.cs) · [Generation endpoint](../../JobPilot.Api/Endpoints/JobPilotEndpoints.cs) |
| Medium | Application services depend on HTTP adapter code. | The revision service calls application endpoint helpers for locking and deduplication. The stateless tool loop reaches business logic through a fixed loopback HTTP client. Error mapping, persistence rules, and transport become harder to test and change independently. [Version save](../../JobPilot.Api/Services/Agent/AgentWorkflowService.Revision.cs) · [Application endpoints](../../JobPilot.Api/Endpoints/JobApplicationEndpoints.cs) · [API startup](../../JobPilot.Api/Program.cs) |
| Medium | The UI owns part of the conversation lifecycle. | The scoped Blazor state holds messages, retry payloads, and active IDs. A conversation URL can recover a saved resume, while chat transcript and pending action state depend on the live scope. Job Analyzer also carries review and draft state through its own screens. [Assistant page](../../JobPilot.Web/Components/Pages/AgentChat.razor) · [Conversation state](../../JobPilot.Web/Services/AgentConversationState.cs) · [Job Analyzer](../../JobPilot.Web/Components/Pages/JobAnalyzer.razor) |

## Proposed architecture

Keep the existing API, Web, and database deployment. Introduce the boundaries below inside the API and extract only the code needed to serve the current workflows.

| Boundary | Responsibility |
| --- | --- |
| HTTP and Blazor | Validate transport-level input, map typed results to existing status codes and DTOs, display progress, and collect explicit decisions. Keep stable URLs and DTOs through compatibility adapters. A page action can invoke a typed operation directly. |
| Agent interpretation | Classify free text into a small set of typed operations covering job analysis, draft generation, scoped revision, version lookup or restore, and questions. Validate the proposed operation, its parameters, and its target against the current conversation. Use the stored listing as context and treat listing content as untrusted data. |
| Application operations | Orchestrate analysis, review, resume generation, manual edits, version operations, application linking, and export. Centralize the workflow rules shared by chat and direct controls. Preserve the distinction between a provisional match and a usable resume. Keep an explicit user action for profile updates and application creation or linking. |
| Evidence, writing, and rendering | Reuse Master CV, matching, and Resume V2 components. Resolve evidence references against the applicable verified profile. Keep provenance and quality warnings on the artifact. Mark manual edits as user-authored under the existing editor policy. Render DOCX from the selected artifact or current editor draft without another model call. |
| Persistence and provider adapters | Store conversation context, operation state and outcomes, and immutable resume versions. Integrate the existing provider adapters through `IAiModelProvider`. Record stage, duration, retry counts, and diagnostic codes without logging prompts, listings, CV content, or contact data. Keep workflow and profile access within the current single-user deployment boundary. Reassess authentication and per-user data isolation before shared deployment. |

```mermaid
flowchart LR
    Chat[AI Assistant] --> Intent[Typed intent and validation]
    Intent --> Operations[Application operations]
    Direct[Analyzer and editors] --> Operations
    Operations --> Evidence[Verified CV and job analysis]
    Operations --> Resume[Resume V2 and DOCX]
    Operations --> State[Conversation, operation and version storage]
    Intent --> Providers[AI provider adapters]
    Evidence --> Providers
    Resume --> Providers
```

### Workflow and artifact rules

- Store an operation ID, conversation ID, normalized input identity, current stage, and a replayable result or artifact reference. Reuse the stored result for an identical completed request. Return a conflict for different input under the same ID. Persist receipts for successful no-ops and reads that are retried using an operation ID.
- Persist checkpoints and a database-backed claim with expiry for provider work. A worker must still own the claim when committing its result. Commit the receipt, version, and linked application entry together where applicable. Keep external provider calls outside write transactions. A crash after a provider response can require a repeat provider call. Replay guarantees apply to committed outcomes.
- Carry the listing identity, profile version, relevant review identity, and evidence references through analysis and drafting. Verify context when resuming. If evidence changed, refresh the affected step or ask for explicit confirmation when the change would alter a user-approved artifact. Start with version and evidence references to avoid storing redundant Master CV copies. Existing versions remain readable with provenance recorded as unknown where the source cannot establish it.
- Save each changed revision as an immutable version. Restore by copying earlier content into a new version. Use an expected active version for editor saves and coordinate concurrent writes at the database. Keep stable lookup by old GUID or integer ID through explicit mappings. Preserve application and conversation views, including link timing and deduplication.
- Keep the current web experience during extraction. Once persisted receipts support reconnect and retry, let the page recover progress by operation ID. Retain request-bound execution initially. Evaluate an in-process worker backed by persisted operations only if request lifetime still limits recovery.

## Migration plan

1. **Extract shared operations without schema changes.** Move use-case policy out of endpoint handlers and move locking and deduplication behind an application-owned persistence boundary. Keep existing routes and response shapes. Replace loopback dispatch with in-process calls behind the stateless chat compatibility route. Characterize intentional behavior differences before changing policy.
2. **Expand the SQL schema additively.** Keep every existing EF migration and add new migrations for workflow operation receipts, context references, and resume identity mapping. Start with nullable references and supporting indexes. Preserve old application and conversation IDs. Keep new canonical persistence dark while existing tables remain authoritative.
3. **Backfill and verify on representative data.** Treat a root with saved resume content as conversation version 1 and preserve persisted child ordinals. Retain application-only versions and order. Use explicit source IDs for mappings. Keep ambiguous historical copies independently addressable when no source mapping exists. Make backfill rerunnable and verify source counts, uniqueness, ordinal ordering, application links, and artifact content before switching reads. Include pre-V2 workflow rows, unlinked histories, linked histories, and edited or restored versions in migration fixtures.
4. **Switch behind compatibility adapters.** First verify old and new reads agree on committed fixtures. Deploy the writer that updates both representations transactionally while old handlers still need the legacy tables. Drain or stop legacy writers at authority cutover. Switch the application-facing reads once reconciliation passes. Retain the legacy tables and stable route contracts during the observation period.
5. **Keep rollback practical.** During the compatibility period, roll back by routing to the legacy handlers over the preserved tables after verifying reconciliation. Leave additive migrations applied and verify that records written since rollout remain visible. Any future retirement of legacy writes, tables, or endpoints needs a separate approval and a verified data recovery plan.

## Implementation phases and acceptance checks

| Phase | Work | Acceptance checks |
| --- | --- | --- |
| 0 — Audit | Review the V2 baseline and propose the design and sequence. | Audit committed and pushed. Implementation requires explicit approval. |
| 1 — Shared operations | Extract common matching and resume commands, move persistence rules out of endpoint types, and adapt legacy chat to in-process operations. | Existing user paths and API contracts pass characterization tests. Cover a provisional or failed extraction with a valid CV, invalid input, explicit profile and application writes, format and contact settings, unchanged saves, and deterministic export. |
| 2 — Durable workflow | Introduce typed operation state, receipts, database claims and checkpoints, with additive schema changes. | Verify same-ID replay, input collisions, concurrent callers with separate database contexts, timeout and restart recovery, lease expiry, stale write conflicts, and retry from the last completed step. Test a lost HTTP response after a successful commit. |
| 3 — Resume and evidence history | Add stable version mappings and provenance, run the backfill, and cut over reads and writes with compatibility adapters. | Verify pre-V2 and V2 migration fixtures on SQL Server, rerun the backfill, compare historical lookups and linked saves, test changed profile or review context, and exercise rollback on a disposable database. Existing history and selected-version DOCX output remain accessible. |
| 4 — Agent-first UI | Drive Assistant progress and resume cards from server state. Route direct page actions through the same commands. | Reconnect by URL while work is active. Retry, edit, restore, link an application, and export through the UI. Verify navigation to existing Analyzer, Master CV, and Application Workspace pages. Check OpenAI, Gemini, and Ollama adapter behavior with deterministic fixtures and provider-specific integration checks when configured. |
| 5 — Release review | Review compatibility and diagnostics, rehearse deployment and rollback, and prepare the pull request against the Resume V2 branch while that baseline is separate. | Build and tests pass, migration and rollback results are recorded, compatibility exceptions are documented, and the PR is ready for review. Merging requires explicit approval. |

The V2 baseline built with zero warnings or errors and passed 167 tests. Existing coverage includes checkpoint retry and replay, editing and versioning, evidence and summary validation, and DOCX output. The concurrency, migration, reconnect, and rollout checks above are future acceptance criteria. [Assistant workflow tests](../../JobPilot.Tests/AgentWorkflowTests.cs) · [Analyzer workflow tests](../../JobPilot.Tests/JobResumeWorkflowTests.cs) · [Resume V2 tests](../../JobPilot.Tests/ResumeGenerationV2Tests.cs)

Before each implementation commit, run `dotnet build JobPilot.slnx` and `dotnet test JobPilot.slnx`, review `.gitignore` and staged files, and report the commit, verification results, push status, and remaining changes. Keep the work on `feature/agent-first-architecture`.
