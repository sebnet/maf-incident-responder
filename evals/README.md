# Evals

The responder is measured against **scenarios with a known root cause**. We inject the fault, so we know the
answer. That is what makes this project's evaluation objective.

## Scenario file (`scenarios/*.json`)

| Field | Meaning |
|---|---|
| `status` | `ready` or `planned` (the runner skips `planned`) |
| `inject.target` / `inject.fault` | Body sent to `POST /_ops/runtime` on the target service |
| `warmupSeconds` | How long to let traffic flow with the fault before asking the agent |
| `alert` | What the agent is told (it is NOT told the target) |
| `expected` | Ground truth: `rootCauseService`, `category`, `mustMention`, and optionally `mustNotSuggest` (advice the team's runbook explicitly forbids, e.g. `"pool size"`) and `relevantSections` (the runbook sections a good search must find, e.g. `"orders-api-postgres-pool-exhausted / Mitigation"`) |

**Rule: ground truth is written by a human, from the injected fault. Never by a model.**

## Runner

`evals/IncidentResponder.Evals` does, per scenario and per repetition:

1. `DELETE /_ops/runtime` on every service, then **settle** `Evals:SettleMinutes` (5) with no fault anywhere.
2. `POST /_ops/runtime` on `inject.target` with `inject.fault`.
3. Wait `warmupSeconds` (the LoadGen keeps traffic flowing).
4. Build a **fresh agent** whose tools never look before *injection − `Evals:BaselineMinutes`* (5), and run
   `DiagnoseAsync` with the `alert`. The bound keeps a run from seeing the previous run's telemetry; the clean
   minutes before the injection are the "normal" the model compares with.
5. `DELETE /_ops/runtime` (always, also on Ctrl+C).
6. Score and write a JSON line to `evals/runs/<date>-<phase>.jsonl` (git-ignored), with the model, the git commit
   (prompts are code) and the MAF version.

Run each scenario **at least 3 times**: the model is not deterministic, so a single run says little.

```bash
# needs the lab running and the same Foundry settings as the CLI (user-secrets are shared)
dotnet run --project evals/IncidentResponder.Evals -- --Evals:Scenarios s01,s02 --Evals:Repetitions 3
```

A run takes about settle + warmup + diagnosis (~7–8 min); the runner prints an estimate before starting.

**Tools in-process or over MCP (Phase 2).** By default the tools run inside the runner. To take them from the MCP
server instead, build `IncidentResponder.McpServer` and set the full path to its `.dll` (use a different `Evals:Phase`
so the two result files are not mixed up):

```bash
dotnet run --project evals/IncidentResponder.Evals -- --Evals:Phase phase-2-mcp \
  --Evals:McpServerPath C:\path\to\src\Responder\IncidentResponder.McpServer\bin\Debug\net10.0\IncidentResponder.McpServer.dll
```

Each run starts its own server process with that run's not-before (`--NotBefore`), so runs stay isolated. The tools,
their descriptions and the scoring are the same. Rebuilding the server while an eval runs fails (the DLLs are locked).

**Runbooks (Phase 2).** `--Evals:RunbooksPath docs/runbooks` (plus `Foundry:EmbeddingModel`) turns RAG on: each run's
agent is given the three runbook sections closest to the alert, and the runner records which ones (`retrieved`). Use a
different `Evals:Phase` for RAG on and off (e.g. `phase-2-baseline`, `phase-2-rag`).

**Whole runbooks (Phase 2).** `--Evals:WholeRunbooks true` (with `RunbooksPath`) gives the agent every section of each
runbook the search touched, not only the matched sections. The oracle runs showed that a section handed over without its
neighbours can mislead. Costs more input tokens. Use its own `Evals:Phase` (e.g. `phase-2-whole`).

**Incident memory (Phase 2).** `--Evals:MemoryPath evals/memory/past-incidents.json` (plus `Foundry:EmbeddingModel`) gives
every run's agent the `search_past_incidents` tool over a **fixed, hand-written** set of past incidents. The runner loads it
read-only and never saves to it: runs cannot learn from each other, and the real memory of the CLI (`Memory:Path`) is never
used here. The set has three incidents: the same incident seen before for s01 and for s03 (`relevantIncidents`, with a term
only that incident knows, `memoryMustMention`: "import", "export"), and one lookalike with another cause
(`misleadingIncidents`). So this measures the **best case** of memory (the same incident recurs) and whether a lookalike
misleads, not how often a real team's memory would match. The runner refuses to start when a scenario names an incident that
is not in the file. Use its own `Evals:Phase` (e.g. `phase-2-memory`).

**Oracle experiment (not a valid score).** `--Evals:Oracle true` skips the search and gives the agent each scenario's
`expected.relevantSections` instead, so retrieval is perfect by construction. It answers one question: *when the right
section is in the prompt, does the model follow it?* If it still doesn't, the limit is the model or the prompt, not the
search. Because it hands the agent the answer key, the runner refuses to start unless the phase name contains `oracle`,
needs `RunbooksPath` and `relevantSections` in every scenario it runs, prints a banner at the start and the end, and its
numbers must never be compared with RAG on / off:

```bash
dotnet run --project evals/IncidentResponder.Evals -- --Evals:Scenarios s01,s02,s03 --Evals:Repetitions 3 \
  --Evals:Phase phase-2-oracle --Evals:RunbooksPath docs/runbooks --Evals:Oracle true
```

Each diagnosis is traced to LGTM as service `incident-responder-evals` (the agent's spans under one parent span per
run), and its trace id is in the run's JSON line: open it in Grafana to see what the model received and answered.
The parent span carries only the phase and run number, never the scenario id or the expected answer: the agent's
tools read the same Tempo.

Cost: set the deployment's list prices (USD per million tokens) under `Prices`, keyed by deployment name, from the
Azure pricing page. Without them, cost is reported as unknown, never as 0:

```json
"Prices": { "gpt-4.1-mini": { "InputPerMillion": 0, "CachedInputPerMillion": 0, "OutputPerMillion": 0 } }
```

## Scoring

| Metric | How |
|---|---|
| `service_correct` | `Diagnosis.RootCauseService == expected.rootCauseService` |
| `category_correct` | `Diagnosis.Category == expected.category` |
| `mentions_ok` | every `mustMention` term appears in RootCause or Evidence (case-insensitive) |
| `advice_ok` (column "No forbidden advice") | none of `expected.mustNotSuggest` appears in `suggestedActions` (case-insensitive). **A pass does not mean the answer follows the runbook**, only that it avoided that phrase: it passes just as well with no advice, or with RAG off, and it can only fail where the model wants to say the forbidden thing (s03). Compare with the RAG-off runs before reading anything into it. Kept out of `all_correct` so that number stays comparable with Phase 1. **A phrase the agent only warns against does not count** ("Do not restart orders-api", "Avoid increasing Max Pool Size"): it is recorded in `warnedAgainst` instead, which is what the runbook says, so a sign it was taken on board. A phrase counts as warned against when a negation cue (do not, don't, avoid, never, should not, no need to, instead of, rather than, refrain from) comes **before** it in the same clause (a clause ends at `;` `.` `:` or the words "but" / "then"). A heuristic with known limits (`AdviceCheck`): a comma does not end a clause, and a negation worded some other way counts as a suggestion. Read the actions of a flagged run before blaming the model. Before this rule (until 2026-11-26) a plain text match flagged those warnings as the forbidden advice. |
| `retrieval_hit` | RAG on only: did the search put every `expected.relevantSections` entry (`"runbook-name / Section heading"`, written by a human: the section holding the guidance that should change the agent's behaviour) in front of the agent? Judges the **search**, not the answer. It tells whether the advice result can say anything about the runbook: if the section never reached the prompt, a pass or a fail of `advice_ok` is about the model's defaults. Shown as hits/applicable runs, `-` when it does not apply (RAG off). Each run's record keeps the sections it was given (`retrieved`, with scores), and the console prints them after each run. |
| `memory_searched`, `memory_hit`, `memory_terms`, `misleading_cited` | Memory on only (`-` otherwise). `memory_searched`: runs where the agent called `search_past_incidents` at least once (0 searches is a finding, not "unknown"). `memory_hit`: did the search return every `expected.relevantIncidents` entry? Judges the search, like `retrieval_hit`. `memory_terms`: do the root cause or the evidence contain every `expected.memoryMustMention` term, which the telemetry cannot supply (the name of the job that held the connections): the one check that can tell memory from no memory, and it is not part of `all_correct`. `misleading_cited`: the answer cites an incident listed in `expected.misleadingIncidents`. Each run also records which incidents the search returned (`retrievedIncidents`). Unlike `runbook:`, `incident:<id>` counts as supported (`evidence_ok`) only when the search returned that id in the same run. |
| `evidence_ok` | every cited `evidence.source` matches something the agent did: `logs:<service>` needs a `get_error_logs` call for that service, `metric(s):<service>` a `get_metric` call, `trace:<id>` a `get_trace` call for that id (a prefix of 8+ characters is accepted), `runbook:<name>` an existing runbook, with or without a trailing `.md` (never true when RAG is off). Any other form counts as unsupported: a model citing the alert text, say, is flagged too. It compares labels with recorded calls; it does not read the evidence summary. |
| `round_trips`, `tool_calls`, `tools_used` | from the run's messages (`AgentResponse.Messages`) |
| `budget_hits`, `failed_tool_calls` | tool results that are the budget message, or carry an exception |
| `tokens_in/out`, `cost_usd` | `AgentResponse.Usage` (all round trips) × the configured price; cached input priced apart |
| `latency_s` | wall clock of the diagnosis |

A run that fails (no answer, an answer that doesn't fit `Diagnosis`) is recorded with its error and **counts as
wrong**: it is not skipped.

Later (Phase 4): add an LLM-as-judge score for the *quality* of the explanation, kept separate from the objective
metrics above, and compare with the Foundry evaluators.

## Results

After each phase, a short summary goes to `evals/results/phase-N.md` (committed). It shows accuracy and cost per
scenario, so progress across phases is visible and can be charted in the blog.
