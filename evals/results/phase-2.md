# Phase 2: runbooks (RAG) in front of the on-call agent

The Phase 1 agent with one change: before each run, a search over the three runbooks adds the three closest
sections to the model's input, and the prompt asks it to cite a runbook it used as `runbook:<name>`. Compared with the
same agent with RAG off. **This is a partial result:** the incident memory task of Phase 2 is not done, and the
retrieval problem found here has not been fixed yet (see "What to try next").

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

## What to try next (not done)

Each is its own commit, then an eval run with RAG on and off for s01 to s03, now with `retrieval_hit`:

1. **On-demand search** (`OnDemandFunctionCalling`): the model searches after it has seen the logs, with the words it
   found. Targets cause 1.
2. **Return the whole runbook of the best hit**, so Mitigation arrives with Signals. Targets cause 2.
3. Only then: more results, a relevance cutoff, hybrid search, a reranker.

## Exit criteria (PLAN.md, Phase 2)

- *Same or better accuracy than Phase 1:* not shown to be different (16/18 correct with RAG, 9/9 in Phase 1, 1/3 vs
  3/3 for the same RAG-off agent on s02 in two weeks).
- *Runbooks cited in evidence:* yes, in 8 of 18 runs, always a fitting one. Never in s01.
- *Tools work over MCP:* not part of this comparison. The MCP server has its own tests; no eval was run over it for
  this report.

**Not met yet in full.** The incident memory task of Phase 2 is not done.
