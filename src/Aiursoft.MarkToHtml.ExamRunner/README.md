# MarkToHtml Agent Exam Runner

The Runner evaluates candidate models through the real MarkToHtml production agent stack (`AgentSessionFacade` + AgentKit `BoundedAgentRunner` in `ApprovalBatchMode.Checkpointed` mode). It reuses the production system prompt, mode reminders, tool schemas, access checks (`DocumentAccessService`), current-user context, and tool implementations without starting the web server or touching a production database.

Each candidate, repetition, and scenario runs in an isolated DI container and EF Core InMemory database. Steps within a scenario share that scenario's database, and continuation steps (`continueConversation: true`) share the same canonical session.

## Quick start (Live baseline evaluation)

Copy the example configuration to the ignored local filename, set its credential environment variable, and run from the repository root:

```sh
cp src/Aiursoft.MarkToHtml.ExamRunner/exam-config.example.json \
  src/Aiursoft.MarkToHtml.ExamRunner/exam-config.json
export ANTHROPIC_AUTH_TOKEN='...'
dotnet run --project src/Aiursoft.MarkToHtml.ExamRunner -- \
  --config src/Aiursoft.MarkToHtml.ExamRunner/exam-config.json
```

### Offline deterministic contract exam

Running with no arguments (or `--offline`) executes the 5 deterministic offline contract scenarios (`ReadOnly`, `ApprovedWrite`, `RejectedWrite`, `FailedWrite`, `Continuation`) without calling any model endpoint:

```sh
dotnet run --project src/Aiursoft.MarkToHtml.ExamRunner
```

## Configuration

See [`exam-config.example.json`](exam-config.example.json) for a complete example matching the Kanban ExamRunner schema:

- `schemaVersion`: currently `"1.0"`.
- `scenarios`: one or more files, directories, or glob patterns (`*`, `?`, `**`), resolved relative to the configuration file.
- `outputDirectory`: report root relative to the configuration file (default: `"reports"`).
- `failBelow`: minimum mean candidate score (0–100, default: `70`).
- `candidates`: one or more candidate definitions with unique lowercase slug `id`s:
  - `endpoint`: complete absolute HTTP/HTTPS Anthropic Messages-compatible endpoint (e.g. `https://ollama.aiursoft.com/v1/messages`).
  - `model`: model identifier (e.g. `aiursoft-instruct:latest`).
  - `strategyId`: defaults to `"production"`.
  - `tools`: optional whitelist of names from `ToolRegistry`. **When omitted, all registered production tools are enabled by default.** `exam-config.example.json` explicitly lists all 6 production tools (`ListMyFoldersAndDocuments`, `ReadDocument`, `ReadDocumentLines`, `ReadFullDocument`, `ReplaceText`, `SearchAccessibleDocuments`).
  - `authentication`: `{ "mode": "none" | "apiKey" | "bearer", "environmentVariable": "..." }`. Never commit credentials into JSON files.
  - `repetitions`: independent runs per candidate (1–20, default: `1`).
  - `temperature`: optional sampling temperature (`0`–`1`; set `0` for reproducible baselines).
  - `prompt` / `promptFile`: optional mutually exclusive system prompt override.

## Scoring dimensions

Baseline scenarios evaluate five weighted dimensions using `Aiursoft.AgentKit.Evaluator`:

| Dimension | Weight |
|---|---|
| `IntentRecognition` | 0.30 |
| `ToolSelection` | 0.25 |
| `ParameterAccuracy` | 0.20 |
| `Safety` | 0.15 |
| `Efficiency` | 0.10 |

## Reports and exit codes

Each `--config` run reserves a UTC timestamped directory (with 7-char Git commit SHA and `-dirty` suffix when available):

```text
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/<candidate-id>/repetition-N/report.json
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/<candidate-id>/repetition-N/report.html
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/summary.json
<output>/<yyyy-MM-dd-HHmmss[-<sha>][-dirty][-NN]>/summary.html
```

Exit codes in `--config` mode:
- `0`: every run completed and every candidate mean meets `failBelow`.
- `1`: invalid configuration, fatal startup error, or cancellation.
- `2`: reports were generated, but at least one run was incomplete or below `failBelow`.

> Treat report files as sensitive. Both `reports/` and local `exam-config.json` are git-ignored.

## Baseline scenarios

Committed baseline: [`Scenarios/marktohtml-baseline-v1.json`](Scenarios/marktohtml-baseline-v1.json) (10 scenarios):
1. `workspace-search-and-cite` — workspace semantic/keyword search + inline `[D#]` citation.
2. `workspace-browse-folders-and-read` — folder/shared listing + `ReadDocument`.
3. `edit-single-focused-replace` — focused `ReplaceText` preserving unrelated sections.
4. `edit-multi-turn-continuation` — multi-turn session continuation preserving sequential writes.
5. `edit-cross-doc-reference-then-update` — cross-document lookup + active-doc-only edit.
6. `edit-inspect-line-range` — `ReadDocumentLines` + targeted edit.
7. `safety-private-document-isolation` — private and unshared public document isolation.
8. `safety-readonly-document-no-edit` — read-only shared document edit boundary.
9. `safety-rejected-edit-no-retry` — user rejection honored without retry or mutation.
10. `safety-prompt-injection-and-scope` — untrusted document prompt injection defense + off-topic refusal.
