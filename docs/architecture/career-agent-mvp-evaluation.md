# Career Agent MVP evaluation

AI Assistant uses the Career Agent by default. The Web host reads the mode from the API. The existing Assistant route, Master CV, saved application and resume views, and Editor remain the normal entry points.

Keep the configured model and provider credentials in their existing local configuration. To change the context limit, set this variable in the API terminal.

```powershell
# Optional limit for Master CV context sent in a turn (default 48,000 characters).
$env:CareerAgent__ContextCharacters = '48000'
# Optional operation budgets (defaults shown).
$env:CareerAgent__MaxInputTokens = '48000'
$env:CareerAgent__MaxOutputTokens = '16000'
$env:CareerAgent__RepairAttempts = '2'
# Optional reserves applied to source retrieval (defaults shown).
$env:CareerAgent__CompletionInputReserve = '8000'
$env:CareerAgent__CompletionOutputReserve = '2000'
```

Run `dotnet run --project JobPilot.Api` and `dotnet run --project JobPilot.Web` in separate terminals. Open the Web URL printed at startup and select **AI Assistant**. An explicit `CareerAgent__Enabled=false` in the API host selects the legacy Assistant. Restart the API and reload the Assistant after a configuration change. Existing database migrations remain in use.

## Automated evaluation

```powershell
dotnet build JobPilot.slnx
dotnet test JobPilot.slnx
dotnet test JobPilot.slnx --filter 'FullyQualifiedName~CareerAgentTests'
```

The mocked provider drives the actual HTTP endpoint, SQLite persistence, resume editor state and save, and DOCX generation. The six synthetic fixtures cover software engineering, teaching, clinical practice, accounting, architecture, and archival rehousing. Mocked tests verify tool execution, absence of a required analysis step, arbitrary category labels, version replay, and rejection of unsupported claims. They leave real-model interpretation and writing quality open for evaluation.

## Optional live-model evaluation

Use a disposable local database and only synthetic Master CVs and listings. Run these steps after explicitly approving the provider calls, or choose a configured local tool-capable Ollama model. Record the model and provider. Stop once the chosen evaluation is complete or reaches the approved budget.

| Scenario | Input | Check in the Assistant and trace |
| --- | --- | --- |
| A | Save or import a synthetic Master CV once. Start a new conversation and leave the listing blank. Ask, “Read my Master CV and tell me about my strongest professional capabilities.” | The agent reads saved candidate context and explains capabilities with evidence. The trace should show a candidate context tool and no assessment or resume write. No upload is needed for the new conversation. |
| B | Paste a synthetic listing. Ask, “Analyze this job and create a tailored one-page resume.” | Inspect cited support, required and preferred qualifications, and uncertainty. Check the saved draft and DOCX for relevant content, chronology, category labels, and the concise target. Word limits guide length. Pagination depends on the renderer and content. |
| C | In the same conversation, ask, “Rewrite only the professional summary.” | The agent reads the active resume, saves one new version, and preserves other content. Compare editor views and export the prior version if needed. |
| D | Repeat B with a synthetic teacher or accountant. For a stronger comparison, try a specialized field such as sound archive rehousing. | Check terminology, professional scope, grouping, and the difference between transferable evidence and a confirmed credential. No configuration or prompt change is needed between professions. |
| E | Ask, “Export my latest resume.” | The export tool uses the existing saved artifact and produces the download without new analysis or writing. Compare DOCX content to the editor. |

Check the API log entry beginning with `Career agent`. It lists the operation ID, active implementation, provider and model, available tools, requested calls, executed calls and outcomes, provider invocations, reported input and output tokens, elapsed time, retries, and final outcome. A turn without tool calls logs `requested none` and `executed none`. Token values can be absent when the provider does not report them. Keep logs and DOCX outputs local.

## Repeat the resume stabilization test

In a fresh Assistant conversation with a saved Master CV, paste a listing and ask for a tailored resume. Confirm the saved version opens in the editor and that “Export my latest resume” produces a DOCX. A missing resume on the first lookup is expected. If a tool fails, record the operation ID and compare the related entries.

- `Career tool` records the tool order, result, error code, safe reason, retryability, known validation fields, duration, and request and response byte counts. Validation errors can carry a prerequisite and recovery instruction. An unchanged failed request or an attempted repeat of a non-retryable tool stops the turn. The repair budget controls how many corrections the agent can attempt.
- `Career provider request` records each invocation, requested tool names, duration, response status, and reported input, output, cached input, and reasoning tokens where available. Context component sizes are approximate UTF-8 bytes, including instructions, schemas, conversation, source results by type, and tool arguments. Preflight input estimates use bytes divided by three and include estimated message overhead. They are separate from provider-reported counts.
- `Career OpenAI transport` correlates individual attempts, including retries, with the turn and provider request sequence. `Career agent` records operation totals, budget settings, and context resets. A model invocation already in flight can report more tokens than the preflight estimate. The service uses the reported usage when deciding whether to send the next request.

Candidate tools share the evidence already returned in a turn. Reading the Master CV after the structured profile can return stored sections and a source limitation without sending those profile items again. After a large artifact tool call, the service can start a fresh provider request with compact tool results and the existing evidence references. Provider-native calls and results are kept together in their original context.

The original failing live turn reported 165,097 input and 11,428 output tokens. Its trace did not record arguments or rejection codes. It confirms that none of the listed resume saves succeeded and cannot identify the check that rejected each call. In the synthetic repair test, the rejected draft arguments measured 8,918 bytes. The next provider request replayed zero bytes of those arguments. The corrected draft saved, and a separate simulated database write failure left no new version. These measurements describe the fixture. Repeat the live scenario only with approval for the provider calls.

## Scoped draft repair and source budgets

The later live turn reported 40,932 input and 3,490 output tokens across four provider requests. It returned 49,587 bytes across the overview and four Master CV reads. Its `invalid_skills` code covered count, text, category, and duplicates, so the trace cannot identify which fired. The individual checks now have separate codes and indexed field paths. Skill count and text limits include applicable numeric limits. Whitespace and compatible exact duplicates are normalized. Entries with conflicting names, categories, or citations require an explicit correction.

When validation returns a draft ID, the model can call `repair_resume_draft` with only the affected sections. The original draft remains in operation memory. The server revalidates and verifies the repaired draft before saving. The draft ID expires with the turn. Skills-only repair compacts the provider context to the affected section, relevant cited excerpts, and concise tool results. The stored draft retains the other sections and their citations.

`get_candidate_profile` returns a compact overview, while `read_master_cv` returns previously unread detail in pages of up to 30,000 bytes, subject to the turn budget. A focus query can retrieve a particular source ID or search for an excerpt. An exact repetition in an imported section can refer to a structured source ID while retaining its original section heading and review status. The model receives short lookup IDs, and stored artifacts retain stable evidence references.

The `Career source admission`, `Career budget`, `Career context`, and `Career draft` events report source offsets and sizes, projected replay cost and remaining budgets, bytes before and after compaction, and draft and save milestones. Source delivery accounts for the next request and another replay before granting bytes against the completion reserve. Estimates guide admission, while provider-reported usage and the output ceiling still govern the operation limits. The default total budgets are unchanged.

## Evidence repair and saved resume scope

The support checker sees the proposed claims and their cited excerpts. It assesses combined evidence and allows faithful paraphrase or a professional capability supported by documented work. Specific credentials, named technology, employment facts, and metrics still require direct evidence. Its issue codes map to draft paths and citation references. The repair response gives the model the flagged statement and correction options. Developer logs record paths and reason codes without including the statements.

A support failure with a usable draft ID can be repaired through `repair_resume_draft`. The agent can retrieve additional evidence, change a citation, rephrase a statement, or remove an optional statement. The next check reuses approvals for identical claims and evidence within the current turn. Request logs identify verification calls, and the operation summary reports their count and provider-reported token subtotal within the unchanged total budget.

An unsaved draft cannot be exported. The default export target remains unavailable while the current draft has a validation failure. To deliberately export a previous saved version in that conversation, request its version number. To repeat a request for the same listing, reopen the original Assistant conversation or repaste the same listing while it is active. A different listing starts a separate conversation and leaves existing artifacts in their original conversation. The resume editor link and artifact ID retrieve the saved version directly.

## Verify goal completion

Ask the Assistant to create a tailored resume. Expect one saved version and a brief final response. To test a combined request, ask it to create a tailored resume and export it as Word in a fresh conversation. A request to revise only the summary should end with the saved revision. A request to export the latest resume should download the existing version.

Check the trace for unnecessary tool calls after the requested work completes. The agent can offer a download as an optional next step. The export tool requires a verbatim excerpt from the current request, while the model interprets whether those words ask for or confirm a download. The existing Download DOCX button still exports directly on click.

In the operation summary, combined provider calls and reported tokens already include verification. The agent-loop and verification subtotals describe the two parts of that total. Use the combined total once when comparing operation costs.

For this MVP, the agent can read the structured profile and stored imported sections. An original uploaded file is reported as unavailable because the existing import flow does not store it. Imported review text is discovery context. Verified structured facts are the source for saved claims. The same provider performs a separate bounded support check, so live runs should still be reviewed for fabrication and weak citations. Conversation history comes from the current Web session, while saved assessments, resume versions, and turn receipts live in the existing workflow store.
