# Incident memory — notes

- Phase: 2
- Samples studied: `../agent-framework/dotnet/samples/02-agents/AgentWithMemory/AgentWithMemory_Step01_ChatHistoryMemory`,
  `.../AgentWithMemory_Step07_FileMemoryProvider`, `../agent-framework/dotnet/samples/02-agents/Agents/Agent_Step17_AdditionalAIContext`
- MAF version: 1.28.0
- Status: **built, tested (170 tests) and evaluated once on a fixed set of 3 incidents** (see "Numbers" at the end).
  Nothing here claims that memory helps: it was used and cited, and did not move the objective scores.

## The problem it solves

Runbooks are what people wrote in advance. Memory is what the incidents themselves taught: "last time the pool
errors were the nightly export job, and stopping it fixed it". Phase 1 showed the gap: for s03 every run found the
right mechanism (the connection pool is exhausted) and none found *what was holding the connections*. A runbook can
only say "a background job, usually". A memory can say which one.

## The three ways MAF offers (and why not the first two)

| Option | What it does | Why not for this |
|---|---|---|
| `ChatHistoryMemoryProvider` | Stores chat messages in a vector store, brings back similar ones across sessions | Stores raw conversation, not a reviewed summary. Nothing says "a human confirmed this". Built for preferences ("I like pirate jokes") |
| `FileMemoryProvider` (experimental) | Gives the **model** tools to write, read and search memory files | The model decides what to remember, unreviewed. A wrong diagnosis would be saved and shape later runs |
| **A record and a search we control** (chosen) | We decide what is stored, when, and how it is labelled | More code, but the confirmation rule is ours |

## How it works

```
/diagnose orders-api ──► diagnosis ──► a person reads it ──► /confirm [what fixed it]   (or /reject)
                                                                   │ only then
                                                                   ▼
                              IncidentRecord ──► JSON file (survives restarts) + vector index (rebuilt at start)

later incident: the model reads the logs ──► calls search_past_incidents("NpgsqlException pool exhausted")
                                         ──► gets the matching incidents, with date and what fixed them
                                         ──► checks with its tools that the symptoms match, then suggests (or not)
```

- **The record** (`IncidentRecord`, in Core) separates two things on purpose. `Symptoms` are the model's own words (its
  evidence summaries) and are what gets searched. `Signals` are what the tools **actually returned** (tool, arguments,
  shortened result), built by code in `IncidentRecords.From`, not searched. The model's retelling can be wrong (Phase 1
  found a run citing a source it never queried), the tool results cannot. They are also the raw material for the Phase 5
  postmortem.
- **A person confirms.** `/confirm` saves the last diagnosis, optionally with what really fixed it. `/reject` discards
  it. Nothing else writes. A diagnosis nobody confirmed is a guess, and a saved wrong guess makes the next one worse.
- **The agent searches on demand, with a tool.** `TextSearchProvider` has a second mode,
  `OnDemandFunctionCalling`: instead of searching before the run, it gives the model one tool,
  `search_past_incidents`. We chose it because of the runbook results: searching *before* the run can only use the alert
  text, and the alert says nothing about the cause (the s01 and s03 alerts are identical). By the time the model calls
  the tool it has read the logs, so it can search with the symptoms it found.
- **The prompt says it is a hint.** `OnCallAssistant.MemoryInstructions` is added only when memory exists, so every
  other agent keeps its exact prompt: search with symptoms, not the alert; check that they match before suggesting the
  same fix; cite as `incident:<id>`.
- **The eval runner gets no memory.** It cannot read or write one. Otherwise runs would learn from each other, and the
  scenarios' answers would leak into the memory. The evaluation will use a **fixed, hand-written set** of past incidents.

## Memory is not the postmortem

Same source (a finished incident), different job. Memory is a short record the *agent searches* to diagnose the next
incident, written when a person confirms. A postmortem is a full document *people read* afterwards (timeline, impact,
what went well and badly, action items). Both can be built from the same incident record. In many teams the memory
*is* the searchable postmortems, so this store is the light early version, and it should stay small so the two can
merge later.

## When NOT to use it

- **When incidents rarely repeat.** Then it is a cost (tokens, a file to keep) with no benefit.
- **When nobody confirms.** An empty memory does nothing, and an unreviewed one does harm.
- **When the environment changes fast.** A fix from last year may no longer apply. Each record shows its date.
- **Before there are telemetry-based symptoms to search with.** With only an alert to go on, it is the same weak search
  as the runbooks had.

## Gotchas (found while building it)

- **Two `TextSearchProvider`s need two state keys.** MAF throws "Multiple providers use the same state key
  'TextSearchProvider'" when you attach both the runbook provider and this one: the default key is the type name. Found by
  a test, not in the CLI. Fix: `TextSearchProviderOptions.StateKey` (`RunbookSearch`, `IncidentMemory`).
- **An empty result is an empty string.** In on-demand mode the tool returns the formatted results, and with none that
  is `""`, which a model can read as a failed call. A `ContextFormatter` returns "No similar past incidents found."
- **A file that exists but cannot be read must not become an empty memory.** The next save would overwrite it. It throws
  instead (a missing file is fine: the first `/confirm` creates it). Saves go through a temporary file and a move.
- **Index first, then file.** If the embedding call fails, nothing is stored.
- **Records compare their lists by reference.** A reloaded record is never `==` the original: compare fields.
- **`Memory:Path` is a file, and that was learned the hard way.** It was first set to an existing folder (`docs\memory`).
  The CLI started fine, the diagnosis and the `/confirm` went through, and only the save failed (it writes a temporary file
  next to the path, `docs\memory.tmp`, then moves it over the path, which was a folder). Nothing was saved. Now a folder, a path
  with no file name, or an invalid character (a stray quote, say) stops the start-up with a message naming the problem. An
  **empty** file made by hand is an empty memory, but a file with content that is not valid JSON is still an error (it is
  never overwritten). General lesson: validate configuration where it is read, not where it is first used.
- **Relative paths resolve from the working directory,** as with the runbooks. Use an absolute `Memory:Path`.
- **A search is not free.** Each on-demand search embeds the query, and the retrieved text joins the conversation.

## Open questions (to answer with the eval)

- Does it help when a similar incident exists, and does it **mislead** when only a lookalike with another cause exists?
- Does the model call the tool at all, and with good symptoms? A small model may not.
- With a fixed set that includes a phrase the model cannot produce without memory (such as "export job"), a positive
  check finally *can* tell memory from no memory. Not written yet.
- How big should `Signals` be before it hurts the prompt? (Today: 600 characters per tool call, saved but not shown to
  the model, which only sees the symptoms, root cause and fix.)

## Numbers

From `evals/results/phase-2.md` ("Incident memory"). Fixed set of 3 hand-written past incidents, s01 and s03 x 3, `gpt-4.1-mini`:

- **The model calls the tool only if the prompt makes it a step.** With "you can search" it never did (manual `/diagnose` runs).
  With "extra step of the investigation: before you answer, call it once with the symptoms" it did in 6 of 6 runs, with
  good queries.
- It ranked the same incident first in the runs I read, and the answer cited it every time. The lookalike was never cited.
- **No change in the objective scores** (the diagnosis was already right) and it did not stop the forbidden "raise the pool size"
  advice in s03 (1/3 clean, same as the control). Cost +40% to +97% input tokens.
- `memory_terms` (a word only the past incident knows) was 2/3 in s01 and 0/3 in s03, but it only reads the root cause and the
  evidence; the s03 advice does talk about the past fix. Scoring limitation, not changed.
- Limits: 3 runs per cell; the best case (same incident recurs); `memory_hit` is always true with 3 records and top 3.

Status: built, tested, evaluated once. A set with near misses and a stale record is still to do.
