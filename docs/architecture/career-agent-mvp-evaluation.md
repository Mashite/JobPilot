# Career Agent MVP evaluation

AI Assistant uses the Career Agent by default. The Web host reads the mode from the API. The existing Assistant route, Master CV, saved application and resume views, and Editor remain the normal entry points.

Keep the configured model and provider credentials in their existing local configuration. To change the context limit, set this variable in the API terminal.

```powershell
# Optional limit for Master CV context sent in a turn (default 48,000 characters).
$env:CareerAgent__ContextCharacters = '48000'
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

For this MVP, the agent can read the structured profile and stored imported sections. An original uploaded file is reported as unavailable because the existing import flow does not store it. Imported review text is discovery context. Verified structured facts are the source for saved claims. The same provider performs a separate bounded support check, so live runs should still be reviewed for fabrication and weak citations. Conversation history comes from the current Web session, while saved assessments, resume versions, and turn receipts live in the existing workflow store.
