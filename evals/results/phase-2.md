# Phase 2: runbooks (RAG) in front of the on-call agent

The Phase 1 agent with one change: before each run, a search over the three runbooks adds the three closest
sections to the model's input, and the prompt asks it to cite a runbook it used as `runbook:<name>`. Compared with the
same agent with RAG off. The last sections add two later experiments, whole-runbook retrieval and incident memory,
both run on 2026-11-27/28 against a same-day control ("Later experiments").

| | |
|---|---|
| Date | 2026-11-24 / 2026-11-25 |
| Model | `gpt-4.1-mini` (embeddings: `text-embedding-3-small`, 1,536 dimensions) |
| MAF | 1.28.0 |
| RAG off | `20261125-015619-phase-2-baseline.jsonl`, commit `e2e5fbd+dirty`: s01, s02 × 3 |
| RAG on | `20261125-023752-phase-2-rag.jsonl` and `20261125-105159-phase-2-rag.jsonl`, both commit `ebb4a55+dirty`: s01, s02, s03 × 3 each, same code and settings (two complete runs, 6 runs per scenario together) |
| RAG off, s03 | No run today. Phase 1 (`b035bb8`, `20261120-215217-phase-1.jsonl`, 3 runs) is used: the RAG-off agent is the same, a test checks that its prompt is unchanged. Different day, so less comparable. |
| Raw runs | `evals/runs/` (local, not committed) |

The "No forbidden advice" column is computed offline with the same terms for every file (`s01`: "restart orders-api",
`s03`: "pool size"), because the older files were scored before that check existed. Runs where the search was
scored (`retrieval_hit`) do not exist yet: the field was added after these runs.

## Results

| Scenario | Setup | Runs | All correct | No forbidden advice | Runbook cited | Rounds (avg) | Tokens in / out (avg) | Est. cost per run | Latency (avg) |
|---|---|---|---|---|---|---|---|---|---|
| s01-catalog-errors | Phase 1 (RAG off) | 3 | 3/3 | 3/3 | – | 4.0 | 7,152 / 356 | $0.0029 | 14.0 s |
| s01-catalog-errors | RAG off, today | 3 | 3/3 | 3/3 | – | 4.7 | 7,957 / 393 | $0.0032 | 14.4 s |
| s01-catalog-errors | **RAG on** | 6 | 6/6 | 6/6 | **0/6** | 3.8 | 8,856 / 350 | $0.0033 | 15.1 s |
| s02-orders-latency | Phase 1 (RAG off) | 3 | 3/3 | 3/3 | – | 3.3 | 4,478 / 315 | $0.0024 | 10.9 s |
| s02-orders-latency | RAG off, today | 3 | **1/3** | 3/3 | – | 4.0 | 5,523 / 331 | $0.0027 | 11.5 s |
| s02-orders-latency | **RAG on** | 6 | 5/6 | 6/6 | 3/6 | 4.5 | 9,087 / 398 | $0.0034 | 16.4 s |
| s03-db-pool-exhaustion | Phase 1 (RAG off) | 3 | 3/3 | **0/3** | – | 3.0 | 4,195 / 298 | $0.0022 | 9.8 s |
| s03-db-pool-exhaustion | **RAG on** | 6 | 5/6 | **0/6** | 5/6 | 2.8 | 5,496 / 388 | $0.0026 | 11.9 s |

"All correct" is the diagnosis only (service, category, required terms), as in Phase 1. Cost per run is the total of the
file divided by its runs.

## What the numbers say

- **RAG changed what the model cites, not what it advises.** It cited a runbook in 8 of 18 RAG runs, always one that
  fit the scenario. But s03, the scenario built for this, still suggests raising the pool size in **every** run, with or
  without RAG (0/6 against 0/3). The runbook says not to.
- **The diagnosis did not get better or clearly worse.** 16 of 18 RAG runs are fully correct. The RAG-off agent got
  s02 right in 3/3 runs on 2026-11-18 and 1/3 today with the same prompt (two runs answered category `Unknown`:
  "no errors or traces available to pinpoint the cause"). That is the size of the run-to-run noise: **a 3-run
  difference between RAG on and off is not evidence of anything**.
- **RAG costs input tokens.** Average input grows 11% (s01), 65% (s02, partly because those runs also took more round
  trips) and 31% (s03, against Phase 1). Per run that is about +2%, +27% and +19% in estimated cost. Directional only:
  with this variance the order of magnitude is the reliable part. The injected text is probably re-sent in every round
  trip (not measured).
- **The extra cost is not buying behaviour change yet.** The next section says why.

## Why: the search gives the wrong sections

The agent's spans are in Tempo with the prompts, so for six runs I read what the model was given (RAG-on run
`20261125-105159`):

- **s01 #1:** `orders-api-high-latency / Signals`, `orders-api-high-latency / Escalate to`,
  `orders-api-postgres-pool-exhausted / Signals`. For s01 #2 and #3 only the runbook names were extracted: the same two
  runbooks. **`orders-api-5xx-from-catalog-api`, the runbook for this scenario, was never retrieved.** That is why s01
  never cites a runbook: it was given the wrong ones, ignored them, and diagnosed correctly from the telemetry.
- **s03 #1, #2, #3:** exactly the same three sections as s01 #1. The right runbook is among them (so s03 cites it),
  but only its *Signals* section. Its *Mitigation* section, which holds "Don't just raise Max Pool Size", was **not in
  the prompt in any of the three runs**. The Signals section quotes the database error, which itself says "raise
  'Max Pool Size'", and s03 #2 wrote "increase the max pool size ... as per the error message and runbook guidance".
  The runbook text may have reinforced the advice it forbids. Three runs cannot prove that.
- **s02 #2:** the same two runbooks (names only).

Causes (from the retrieval design, `docs/notes/rag.md`):

1. **The search text is the alert, and the alert does not contain the cause.** The s01 and s03 alerts are word for word
   the same ("orders-api error rate above 5% for 2 minutes"). The search runs before the model has read any
   telemetry, so it cannot tell a catalog failure from a pool failure. For s03 it returned the right runbook by luck.
2. **Chunks.** Cut by `##` section. Short generic sections ("Escalate to") match generic alerts; the actionable
   section (Mitigation) shares few words with an alert. A long section like the 5xx runbook's Signals may match less
   (a hypothesis, not tested).
3. **Top 3 with no relevance cutoff.** Always three results, even when none fits.

So the "No forbidden advice" column cannot say anything about s01 (it passes without RAG too) and, for s03, mostly
measures that the Mitigation section never arrived.

## Observations on the scoring itself

- `advice_ok` only checks that one phrase is absent. It passes with no advice, and with RAG off. Renamed to "No
  forbidden advice" for that reason, and it should only be read next to `retrieval_hit`.
- Two s03 runs cited `runbook:orders-api-postgres-pool-exhausted.md` (with the extension) and were marked
  `evidence_ok = false`. A real citation: the check now accepts `.md` (commit `1ed92f5`). The table above uses the
  records as scored.
- The run files from the first attempts (two evals that ran at the same time on 2026-11-24, 22:06 to 22:20) are not
  used: they overlapped on one lab and are not valid. One RAG-off file killed at 22:48 (4 runs, old scorer) is not used
  either.
- The runner now keeps the sections each run was given (`retrieved`) and scores `retrieval_hit` against a
  human-written `relevantSections` per scenario. The numbers above were produced before that existed, so they have no
  retrieval score yet.

## Caveats

- **3 to 6 runs per cell is a small sample.** The s02 RAG-off result alone moved from 3/3 to 1/3 in a week.
- **The s03 baseline comes from another day** (Phase 1, 2026-11-20). Run s03 with RAG off again before drawing a
  conclusion that depends on it.
- **Clean, single-cause, synthetic faults** with three small runbooks. Real incidents and corpora are harder.
- **No judge of the explanation's quality.** Only fields, advice phrases and evidence labels are scored.

## The oracle experiment: is it the search or the model?

To tell the two apart, the agent was given the scenario's `Mitigation` section directly, with no search
(`--Evals:Oracle true`, `20261126-133027-phase-2-oracle.jsonl`, s01 to s03 × 3). **Not a valid score for the agent**: it uses
the answer key. Details: `docs/notes/oracle-retrieval-experiment.md`.

- **The model uses a runbook it receives:** it cited it in 9 of 9 runs, and the advice moved from "increase Max Pool Size"
  (12 of 12 earlier s03 runs) to "avoid increasing Max Pool Size as a permanent fix". So the weak point of the RAG runs above
  is the search, and `gpt-4.1-mini` is capable enough for this.
- **The "No forbidden advice" column was wrong here, and the check is fixed:** the model repeats the phrase in the negative
  ("Do not restart orders-api"), and the old phrase match flagged it (0/3 on s01 and s03 in the saved file). With negation
  handling (`AdviceCheck`), the same answers score 3/3 on s01, s02 and s03, and the agent warned against the phrase in 6 of 6
  runs of s01 and s03. The tables above were produced with the old check: their 0/3 and 0/6 on s03 are not changed here,
  because the RAG-on answers really did suggest raising the pool size (the check still flags them).
- **One real problem, then explained:** with only `Mitigation` given, all three s03 runs answered `ResourceSaturation`, not
  `DatabaseConnectivity` (all correct: s01 3/3, s02 3/3, s03 0/3). A second oracle run on s03 giving `Signals` and
  `Mitigation` (`20261127-104117-phase-2-oracle-signals.jsonl`) got `DatabaseConnectivity` in 3 of 3 and all correct 3/3, with
  the advice following the runbook (warning against raising the pool size, 3/3). So a search that returns the advice section
  without the section that names the problem can make the diagnosis worse: return a runbook's sections together. 3 runs each.
  Even with both sections no run names what holds the connections (the export job): that is for incident memory, not runbooks.

## Later experiments (2026-11-27/28): whole runbooks and incident memory

s01 and s03 only, 3 runs each, `gpt-4.1-mini`, MAF 1.28.0, all on commit `ffdd9f1+dirty` (uncommitted local
`appsettings.json` and untracked files, the same for every run). Same scoring code for all three setups. Raw runs, git-ignored:

| Setup | File |
|---|---|
| Control: runbook RAG as before, no memory | `20261127-214224-phase-2-rag-control.jsonl` (6 runs) |
| Whole runbooks (`--Evals:WholeRunbooks true`) | `20261127-222647-phase-2-whole.jsonl` (6 runs) |
| Memory: fixed set of 3 past incidents (`--Evals:MemoryPath`) | `20261128-134117-phase-2-memory.jsonl` (s01 x3, s03 #1) and `20261128-143006-phase-2-memory.jsonl` (2 more s03 runs). The first attempt stopped when the lab went down during run 5, so s03 has 1 run in one file and 2 in the other: same commit and settings, different times. The file `20261127-230857-...` (1 run, interrupted) is not used. |

| Scenario | Setup | All correct | No forbidden advice | Evidence ok | Retrieval hit | Tokens in (avg) | Cost (3 runs) |
|---|---|---|---|---|---|---|---|
| s01 | Control | 3/3 | 3/3 | 3/3 | 0/3 | 10,051 | $0.0108 |
| s01 | Whole runbooks | 3/3 | 3/3 | 2/3 | 0/3 | 13,635 | $0.0147 |
| s01 | Memory | 3/3 | 3/3 | 3/3 | 0/3 | 14,316 | $0.0156 |
| s03 | Control | 3/3 | **1/3** | 3/3 | 0/3 | 6,004 | $0.0090 |
| s03 | Whole runbooks | 3/3 | **3/3** | 3/3 | **3/3** | 20,950 | $0.0166 |
| s03 | Memory | 3/3 | **1/3** | 3/3 | 0/3 | 11,837 | $0.0143 |

### Whole runbooks

- **It fixes what the oracle runs predicted for s03:** the Mitigation section arrives (retrieval 3/3) and the forbidden
  "raise the pool size" advice disappears (3/3, against 1/3 in the control).
- **It does nothing for s01:** the search never returns any section of the 5xx runbook, so there is nothing to widen.
  The cause there is the query (the alert), not the chunking.
- **It costs input tokens:** s03 about 3.5x (6,004 to 20,950), partly from more round trips (5.7 against 3.0); s01 +36%.
- **A side finding:** the pool runbook asks for connection metrics (`db_client_connection_count` and similar) that the
  metric tool does not offer. All three s03 runs tried them and got an "unknown metric" error. A mismatch between runbook and tools.
- One s01 run cited `logs:catalog-api` without ever calling the log tool for catalog-api: `evidence_ok` caught it.

### Incident memory

Memory is a search tool over a hand-written set of 3 past incidents: the same incident seen before for s01 (a catalog
import) and for s03 (the nightly export job), plus a lookalike with another cause (a report query holding connections).
The runner loads it read-only. This is the **best case** (the same incident recurs) and a lookalike test, not a measure
of how often a real memory would match.

| Scenario | Searched | Right incident ranked 1st | Cited | Terms only memory knows | Lookalike cited |
|---|---|---|---|---|---|
| s01 | 3/3 | 3/3 (0.66 to 0.71) | 3/3 | **2/3** ("import") | 0/3 |
| s03 | 3/3 | 1/1 checked (0.70); the other two runs' scores were not read | 3/3 | **0/3** ("export") | 0/3 |

- **After the prompt made the search an explicit step, the model called it in 6 of 6 runs**, always once, with a query
  built from the symptoms it had found. Before that change it never called it (manual `/diagnose` runs).
- **The search ranked the right incident first in the 4 runs whose scores I read** (the console log of the first attempt),
  and the model cited it in all 6. It never cited the lookalike.
- **Memory did not change correctness** (the diagnosis was already right in 3/3 of the control runs) **and did not stop
  the forbidden advice in s03**: two of three runs still suggested raising Max Pool Size, although the memory record says
  that "only delayed the failure". The two runs that did so had no runbook Mitigation section either (retrieval 0/3), so the
  only warning was inside the memory result, and the model ignored it.
- **It probably changed what the answer says, in a way the score does not see.** The `memory_terms` check reads the root
  cause and the evidence only. In s03 the suggested actions of all three runs talk about long-running jobs holding
  connections and about giving them a separate connection pool or string, which is the fix recorded in the past incident
  (one run says "nightly export or report jobs"), but the root-cause text never has the word "export", so the check says
  0/3. I did not compare with the control's actions, so this is a reading of 3 answers, not a measured effect.
  `memory_terms` may be too strict about where the term may appear. Not changed, to keep the scoring as it was.
- **Cost:** about +40% input tokens in s01 and +97% in s03 against the control, partly the 600-token tool result and the extra round trip.

### What these numbers cannot say

- **3 runs per cell.** A difference of one run is noise (the s02 RAG-off result moved from 3/3 to 1/3 in a week).
- **`memory_hit` is always true here.** The set has 3 incidents and the tool returns the top 3, so every search returns all
  of them. Only the order (the scores in the console log) says anything about ranking. Not saved in the run records.
- **Memory has not shown a benefit on this model and these scenarios.** It was used and cited, and it left the objective scores where they were.
  It cost tokens. The unscored part (advice that mentions the past fix) is real but a human read of 3 runs.
- **The recurring-incident case is the easiest one.** A set with several near misses, or a stale record, would test bias, and this set does not.
- Whole runbooks and memory were not run together.

## What to try next (not done)

Each is its own commit, then an eval run:

1. **On-demand search for the runbooks** (`OnDemandFunctionCalling`): the model searches after it has seen the logs. It
   targets the real cause of s01's miss (the query is the alert), which whole runbooks cannot fix.
2. **Whole runbooks plus the missing metrics**, or change the runbook to name metrics the tool offers.
3. A memory set with near misses and a stale entry, and `memory_terms` also reading the suggested actions.
4. Only then: more results, a relevance cutoff, hybrid search, a reranker.

## Exit criteria (PLAN.md, Phase 2)

- *Same or better accuracy than Phase 1:* not shown to be different (16/18 correct with RAG, 9/9 in Phase 1, 1/3 vs
  3/3 for the same RAG-off agent on s02 in two weeks).
- *Runbooks cited in evidence:* yes, in 8 of 18 runs, always a fitting one. Never in s01.
- *Tools work over MCP:* not part of this comparison. The MCP server has its own tests; no eval was run over it for
  this report.

Update after the later experiments: memory is built and evaluated (see above): used and cited in 6 of 6 runs, no change in the
objective scores. The MCP criterion still has no eval run. Accuracy was 6/6 in every setup on s01 and s03.

**Met, with caveats:** the tools work over MCP (tests only), runbooks are cited (never for s01), and accuracy is the same as Phase 1 on the
scenarios re-run. Retrieval quality for s01 remains an open problem (next steps).
