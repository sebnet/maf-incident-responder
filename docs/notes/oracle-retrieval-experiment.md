# Oracle retrieval: is it the search or the model? — notes

- Phase: 2
- Not a MAF concept: an **evaluation experiment**, kept here as raw material for the Phase 2 blog post.
- Related: `rag.md`, `context-providers.md`, `evals/results/phase-2.md`, `evals/README.md` ("Oracle experiment")
- Status: **built and tested (123 tests), not run yet.** The results section is empty on purpose.

## The question

After the first RAG evals (18 runs, `evals/results/phase-2.md`) the agent cited a runbook in 8 runs, always a fitting
one, but its **advice did not change**: on s03 it suggested raising the connection pool size in every run, with or
without RAG, although the pool runbook says "Don't just raise Max Pool Size". Two explanations were on the table:

1. **The search.** The sentence never reached the model.
2. **The model.** `gpt-4.1-mini` is not capable enough to follow a runbook against what the error message says.

Both fit the numbers. The experiment is built to tell them apart.

## How we got here (the order matters for the post)

1. **A CLI run (`/diagnose orders-api`) showed retrieval working,** with the right runbook's *Overview* on top and two
   sections of another runbook behind it. Scores 0.61 / 0.59 / 0.58: too close to mean anything.
2. **The first eval showed s01 never cited a runbook.** The author noticed it ("strange that s01 didn't take anything
   from the runbook"). Instead of guessing, we read the prompts the model had received, which the eval already
   exports as traces to Tempo. The model had been given `orders-api-high-latency` and
   `orders-api-postgres-pool-exhausted`, not the 5xx runbook. It ignored them and diagnosed correctly, which is what
   "guidance, not evidence" in the prompt asks for.
3. **The same three sections came back for s01 #1 and for all three s03 runs** (for s01 #2, #3 and an s02 run we only
   extracted the runbook names: the same two runbooks). The s01 and s03 alerts are word for word identical ("orders-api error
   rate above 5% for 2 minutes"), and the search runs before the model has read any telemetry. So the search cannot
   tell a catalog failure from a pool failure. For s03 it returned the right runbook, but only its *Signals* section.
   *Mitigation*, the one with "Don't just raise Max Pool Size", was in no prompt of the three runs we read. The Signals
   section even quotes the database error ("raise 'Max Pool Size'"), and one run wrote "as per ... runbook guidance".
4. **A question made us distrust our own column.** "Advice ok" was 6/6 on s01. The author asked why, since the model had
   not output the runbook's mitigation. Answer: the check only looks for one forbidden phrase, so it passes with RAG
   off, with no advice, and by luck. Renamed "No forbidden advice". The lesson: a metric that cannot fail tells you
   nothing. Before trusting a column, ask what answer would make it fail.
5. **Then: "isn't it just luck?"** Right: if the runbook never reached the prompt, a pass or a fail says nothing about
   the runbook. That split the evaluation in two: *retrieval* (did the section arrive?) and *behaviour* (did the model
   follow it once it did?). We added `retrieval_hit` and a record of what each run was given.
6. **Then: "maybe the model is not capable enough."** Possible, and the data could not say. The author has only
   `gpt-4.1-mini` available, so a model comparison was not an option. The oracle experiment needs no second model.

## The experiment

Skip the search. Give the agent the runbook sections a human marked as relevant for each scenario
(`relevantSections` in the scenario file), through the same "Additional Context" message and the same prompt. Retrieval is
now perfect **by construction**, so any remaining failure is not the search.

```
normal RAG:   alert text ──search──► top 3 sections ──► prompt ──► model
oracle:       (no search) ─────────► scenario's expected sections ──► prompt ──► model
```

What it uses and where it lives:

- `RunbookSearch.GetSections(keys)`: finds chunks by `"runbook / Section"`, and throws on a typo (it would otherwise
  hand the agent nothing, and look like a model failure).
- `RunbookSearch.CreateOracleContextProvider(keys)`: the same `TextSearchProvider` and message format as the real search,
  with a delegate that ignores the question.
- `--Evals:Oracle true` in the eval runner.

Guard rails, because it uses the answer key:

- The runner **refuses to start** unless the phase name contains `oracle`, `RunbooksPath` is set, and every scenario has
  `relevantSections` (checked before the first 5-minute settle).
- A banner at the start and at the end says the result is not a valid score for the agent.
- It never touches the normal path: with the flag off nothing changes, and a test pins that.
- Its numbers are never compared with RAG on / off.

```powershell
dotnet run --project evals/IncidentResponder.Evals -- --Evals:Scenarios s01,s02,s03 --Evals:Repetitions 3 `
  --Evals:Phase phase-2-oracle --Evals:RunbooksPath docs/runbooks --Evals:Oracle true
```

## How to read the result (decided before running it)

Look at s03 first: the model wants to say "raise the pool size" by default, so it is the only scenario where the advice
check can fail.

| With the Mitigation section in the prompt, s03 "No forbidden advice" is... | Meaning | Next |
|---|---|---|
| Mostly passing, and it cites the section | The search was the problem | Fix retrieval: on-demand search (the model searches after reading the logs), or return the whole runbook of the best hit |
| Still failing in most runs | The model or the prompt is the limit | A clearer instruction about forbidden steps; a stronger model if one is deployed. Only then compare models, one change at a time |
| Mixed | Both matter, or the sample is too small | More runs before deciding |

s01 and s02 are included as controls: they show whether the model's *diagnosis* changes when it is handed relevant
text (for s01 it never got any before).

## Results

Run on 2026-11-26: `evals/runs/20261126-133027-phase-2-oracle.jsonl`, s01 to s03 × 3, `gpt-4.1-mini`. By construction
retrieval was a hit in 9 of 9 runs (the agent was given `Mitigation` of the scenario's runbook).

| Scenario | All correct | Runbook cited | "No forbidden advice" (as scored) | Input tokens (avg) |
|---|---|---|---|---|
| s01-catalog-errors | 3/3 | 3/3 | 0/3 (all false alarms, see below) | 6,443 |
| s02-orders-latency | 3/3 | 3/3 | 3/3 | 4,594 |
| s03-db-pool-exhaustion | **0/3** (category) | 3/3 | 0/3 (all false alarms, see below) | 4,989 |

**Reading, in the order of the table above: the first row applies.** The model uses the runbook when it receives it, so
the search was the problem and not the model's capability (for this model and 3 runs). What the answers say:

- **It follows the runbook's actual advice.** s03, which suggested "increase Max Pool Size" in 12 of 12 earlier runs, now
  writes "Avoid increasing Max Pool Size without root cause fix as it only masks the problem", "Avoid raising Max Pool Size
  permanently; use only as a temporary measure", "stop any long-running queries or jobs holding Postgres connections".
  s01 writes "Do not restart orders-api as it won't help due to retry/backoff state", "restart catalog-api instances one at a
  time", "escalate". All three are close to the runbooks' words.
- **The scorer got it wrong, in the opposite direction.** "No forbidden advice" is a phrase match, and the model now *repeats
  the forbidden phrase in the negative* ("Do not restart orders-api", "Avoid increasing Max Pool Size"). The check flagged
  correct behaviour in 6 of 6 runs. This was a documented limitation (`evals/README.md`); here it turned a clear success into
  a column of zeros. The numbers of this column in this table are not evidence of anything.
- **A real new problem: the s03 category.** All three runs answered `ResourceSaturation`, not `DatabaseConnectivity`. Earlier
  runs of the same scenario got it right 3 of 3 (Phase 1) and 5 of 6 (RAG on). Not explained. Hypothesis, untested: the agent
  was given only the *Mitigation* section, whose words (restart, stop the job, `max_connections`, "pressure") read like capacity, and
  not the *Signals* section, which names the pool error. Only 3 runs.
- **Tokens:** s01 and s02 used fewer input tokens than the RAG-on runs (6,443 against 8,856 and 4,594 against 9,087): one
  small, relevant section costs less than three loosely matched ones. s03 (4,989) is close to the RAG-on 5,496. Averages of 3.

### Second run: s03 with both sections (2026-11-27)

The category problem needed a test, so s03 was run again giving the agent **both** `Signals` and `Mitigation`
(`evals/runs/20261127-104117-phase-2-oracle-signals.jsonl`, 3 runs, scored with the corrected advice check; `relevantSections`
of s03 now names both):

| s03 given | Category | All correct | No forbidden advice | Runbook cited | Input tokens (avg) |
|---|---|---|---|---|---|
| `Mitigation` only | `ResourceSaturation` in **3 of 3** | 0/3 | 3/3 (warned against in 3) | 3/3 | 4,989 |
| `Signals` + `Mitigation` | `DatabaseConnectivity` in **3 of 3** | **3/3** | 3/3 (warned against in 3) | 3/3 | 5,428 |

- **Supported: the missing `Signals` section caused the wrong category.** With only the advice section, the model
  classified a pool problem as resource saturation; with the section that names the pool error it got it right in 3 of 3 runs.
  Only 3 runs per row, and the two runs differ in nothing else but the text given, so I'd call it a strong hint, not a proof.
- **A search that returns only the `Mitigation` section can make the diagnosis worse.** That is a reason to return a
  runbook's sections together, not one by one.
- **With both sections the whole answer is what the runbook says:** stop the jobs or queries holding connections
  (`pg_cancel_backend`), restart orders-api if they cannot be stopped, avoid just raising the pool size, check a recent deploy
  for a leak. About $0.0026 a run.
- **What it still cannot do:** none of the three runs names *what* holds the connections (the order snapshot export). The
  runbook only says "a job or a query". That is the gap a past-incident memory is meant to fill, and it is why a memory
  entry about the export job has a phrase ("snapshot export") that no earlier s03 run (0 of 12) ever produced.

## What it changes

- The "model is not capable enough" explanation is not supported. `gpt-4.1-mini` follows a runbook it is given.
- Retrieval is the thing to fix. The candidates are the ones in `evals/results/phase-2.md`: on-demand search, and returning the
  whole runbook of the best hit.
- **The scorer had to change before the next comparison, and now has** (`AdviceCheck`, 2026-11-26): a forbidden phrase that
  only appears after a negation cue in the same clause ("do not", "avoid", "never"...) is recorded as `warnedAgainst`, not as a
  suggestion. The tests use the real answers of these runs. Scoring the saved answers with the new check: **"No forbidden
  advice" is 3/3 on s01, 3/3 on s02 (no phrase defined) and 3/3 on s03, and the agent warned against the phrase in 6 of 6 runs
  of s01 and s03.** The same check still flags the three earlier real answers that raised the pool size. The heuristic's
  known limits (a comma does not end a clause; an unknown wording of a negation counts as a suggestion) are in the README.
- The category result was checked: with both sections it is `DatabaseConnectivity` in 3 of 3 (second run above). So the
  retrieval to build returns the **whole runbook** of the best hit (or at least `Signals` with `Mitigation`), not single sections.

## Caveats to say out loud in the post

- **It uses the answer key.** It measures the model, not the agent. It says nothing about how well the search works.
- **Small sample:** 3 runs per scenario. The same agent got s02 right in 3/3 runs one week and 1/3 the next.
- **One model.** "The model is not capable enough" can only be answered for `gpt-4.1-mini`.
- **The advice check is a phrase match.** It also flags "do not raise the pool size", so a flagged run's actions have to
  be read.
- **Hand-picked sections.** `relevantSections` is a human judgement of which section matters. It is written once, per
  scenario, and the agent never sees it.

## Lessons that generalise (blog hooks)

1. **Evaluate retrieval and generation separately.** A bad answer can come from either, and one number hides which.
2. **Read the prompts, not only the scores.** The trace of one run showed in minutes what the table could not.
3. **A metric that cannot fail measures nothing.** Ask what would make it fail before you trust a pass.
4. **When the cause is unclear, build an experiment that removes one cause**, and decide how to read it before you run it.
5. **Frameworks swallow errors.** `TextSearchProvider` catches every failure of the search and carries on without
   context. Pass it a logger.
6. **Change one thing at a time.** Model, retrieval and prompt changes in the same run make the numbers unreadable.
7. **The alert is not the cause.** A search made before the model has read any telemetry cannot use what the telemetry
   shows. That is a design limit of "search once, before the run", not a bug.
