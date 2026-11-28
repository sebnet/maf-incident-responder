# Giving the agent a team memory: MCP tools, runbook RAG and incident memory

In [Phase 1](https://incident-responder-1.hashnode.dev/an-on-call-assistant-with-microsoft-agent-framework-tools-that-don-t-drown-the-model) the agent got 9/9 on three synthetic incidents, and I ended with a loose thread: in the database
scenario (s03), two of three runs suggested "increase Max Pool Size", and the team's runbook says, in bold, **don't**.

Phase 2 was supposed to fix that by giving the agent the team's knowledge: the runbooks, and a memory of past incidents.
Along the way I also moved the tools behind an MCP server.

The short version: **the knowledge reached the model less often than I assumed, and when it did reach it, it worked.**
Most of this post is about finding out why, and about two moments where my own metrics fooled me.

Everything below uses `gpt-4.1-mini`, 3 runs per cell unless I say otherwise. That is a small sample: the same agent
got s02 right in 3 of 3 runs one week and 1 of 3 the next, with the same prompt. Read differences of one run as noise.

## The tools move out: MCP

The telemetry tools lived inside the agent's process. MCP (Model Context Protocol) puts them behind a small standard
protocol: a client asks "which tools do you have?", gets names, descriptions and parameter schemas, and calls them.

The server is about 40 lines. The important part is that it wraps **the same `AIFunction` objects** the agent already
had, so what the model reads doesn't depend on where a tool runs. On the client side the agent doesn't know a tool is
remote: `OnCallAssistant.Create` takes a list of tools either way.

I'd say no to it in most cases. With one agent, in-process is simpler, faster and easier to debug, and that is still the
default here. I did it to learn the protocol, and because it let me use the same tools from my editor. Two gotchas
worth the price of admission: stdout belongs to the protocol (any other output corrupts it, so logs go to stderr), and a
running server locks its own `bin/` folder, so every solution build failed until I ran a copy from another folder.

I never ran an eval over MCP. The comparisons below use in-process tools.

## Runbooks: RAG that found the wrong sections

The runbooks are three short files, 15 sections. Each section is embedded once at start-up, and before each run a search
adds the three closest sections to the model's input. The prompt says runbooks are guidance, not evidence, and asks
the model to cite one as `runbook:<name>` if it used it.

First eval, RAG on, 18 runs: the model cited a runbook in 8 of them, always a fitting one. 16 of 18 diagnoses were
correct. **And s03 still suggested raising the pool size in every run**, with RAG or without.

I could have stopped there and written "RAG doesn't change behaviour". Instead I noticed something odd: s01 never cited a
runbook. The agent's traces already go to Tempo with the prompts, so I read what the model had been given. For s01 it
was handed the *latency* and *pool* runbooks. The runbook written for that incident was never retrieved.

Why? The search text is the alert, and the alerts for s01 and s03 are word for word the same ("orders-api error rate
above 5% for 2 minutes"). The search runs **before the model has read any telemetry**, so it can't tell a catalog
failure from a pool failure. For s03 it returned the right runbook by luck, but only its *Signals* section. The
*Mitigation* section, the one that says "don't just raise Max Pool Size", was in no prompt I read.

### Is it the search or the model?

Two explanations fit the numbers: the sentence never reached the model, or `gpt-4.1-mini` isn't capable enough to follow
a runbook against what the error message says. To tell them apart I built an **oracle** run: skip the search and hand
the agent the section a human marked as relevant. Retrieval becomes perfect by construction, so any remaining failure
isn't the search. (It uses the answer key, so it's not a valid score for the agent, and the runner refuses to start
unless the phase name says `oracle`.)

Result: the model cited the runbook in 9 of 9 runs, and the s03 advice moved from "increase Max Pool Size" (12 of 12
earlier runs) to "avoid increasing Max Pool Size as a permanent fix". **The model follows a runbook it receives. The
search was the problem.**

### Two metrics that fooled me

1. **"No forbidden advice" was 6/6 on s01 with RAG on, and also with RAG off.** I asked why it passed when the model
   hadn't used the mitigation. The check looks for one forbidden phrase, so it passes with no advice at all. A metric
   that can't fail tells you nothing. It's now named "No forbidden advice" and read next to a separate `retrieval_hit`
   score that says whether the section arrived.
2. **In the oracle run the same check went to 0/3.** The model now repeated the phrase *in the negative* ("Do not
   restart orders-api"), and a plain text match flagged correct behaviour. I added negation handling and re-scored: 3/3.
   It's a heuristic with known limits (a comma doesn't end a clause), documented in the eval README.

And one more surprise: when I handed over only the *Mitigation* section, all three s03 runs got the **category** wrong
(`ResourceSaturation`). With *Signals* and *Mitigation* together, `DatabaseConnectivity` in 3 of 3. **A search that
returns the advice without the section that names the problem can make the diagnosis worse.**

## The fix I tried: the whole runbook

So I built an option that expands each hit to the whole runbook, and compared it with a same-day control (s01 and s03, 3
runs each, same code):

| | s03 forbidden advice avoided | s03 retrieval hit | s03 input tokens | s01 retrieval hit |
|---|---|---|---|---|
| Control (3 sections) | 1/3 | 0/3 | 6,004 | 0/3 |
| Whole runbooks | **3/3** | **3/3** | 20,950 | 0/3 |

For s03 it does what the oracle predicted: the mitigation arrives and the bad advice disappears. The price is about
3.5x the input tokens (partly more round trips). For s01 it does nothing, because the search never hits that
runbook, so there is nothing to widen. That one needs a better query, not a bigger chunk.

A side finding from those runs: the pool runbook tells the model to check connection metrics that my metric tool doesn't
have. All three runs tried and got an "unknown metric" error. Runbooks and tools have to agree.

## Past incidents: a memory the model has to choose to use

Runbooks are what people wrote in advance. Memory is what incidents taught: "last time the pool errors were the nightly
export job". In Phase 1 every s03 run found the mechanism and none found *what* held the connections.

MAF offers memory providers, and I chose not to use them. `ChatHistoryMemoryProvider` stores raw chat, and
`FileMemoryProvider` lets the **model** decide what to remember. I wanted a rule I control: **only a confirmed diagnosis is
saved.** A person types `/confirm` after reading a diagnosis, and a wrong guess never becomes knowledge. The record keeps
two things apart on purpose: the symptoms in the model's words (searched), and the tool results as the code recorded
them (not searched; they're raw material for the Phase 5 postmortem).

Because the alert has no symptoms, I made the search a **tool the model calls after reading the logs**, so it can search
with what it found. That's the same `TextSearchProvider` as the runbooks, in its on-demand mode.

### It never called it

In manual runs the model **never** called the search tool. The code was right: the tool was in the request, and the
function and prompt names matched. The prompt said "you can search the past incidents", and a model that already has
logs, metrics and a trace has no reason to. I rewrote one paragraph so the search became a step of the investigation
("once you have the main symptoms, and before you answer, call it once with them"). After that it called it every time.

An optional tool is one the model will skip when it can finish without it. If you need it called, say so as a step.

### Does it help?

The eval runner can't use the real memory file (runs would learn from each other, and the answers would leak in). So it
gets a **fixed, read-only set of three incidents I wrote by hand**: the same incident seen before for s01, the same
for s03 (with the cause the telemetry never says: the export job), and a lookalike with a different cause.

s01 and s03, 3 runs each:

- The model searched in **6 of 6** runs, once each, with queries built from the symptoms it had found.
- It cited the right past incident in all 6, and never the lookalike.
- **The objective scores didn't move**: the diagnosis was already right, and s03 still suggested raising the pool size
  in two of three runs, although the memory record says it "only delayed the failure". Those runs had no runbook
  Mitigation either, so the only warning was inside the memory result, and the model ignored it.
- It cost more: about +40% input tokens in s01 and +97% in s03.
- My check for "a word only the past incident knew" ("import", "export") passed 2 of 3 in s01 and 0 of 3 in s03. But it
  only reads the root cause and the evidence, and the s03 answers *did* talk about long-running jobs and a separate
  connection pool in their actions, which is the fix in the memory. So memory probably shaped the advice in a way my
  score doesn't see. I didn't compare with the control's actions, so that is a reading of three answers, not a result.

**So: memory was used and cited, and I can't show that it helped.** Three limits: it's the easiest case (the same
incident recurring), three records and a top-3 search means "the search returned the right incident" is always true, and
three runs per cell.

## Things that went wrong in the process

- **Two eval attempts stalled for hours**, and I killed and restarted them. The laptop had gone to sleep, which freezes
  the runner's timers. I treated a sleeping machine as a stuck process, and later cleared the lab's faults while the
  run had actually resumed, which may have affected that run. I discarded that attempt. The fix was boring: keep the
  computer awake.
- **A crash in the attempt that finished 4 runs:** the lab went down mid-run, and the runner's clear-faults call isn't inside
  its error handling, so it crashed instead of recording an error. The 4 finished runs were kept and the rest re-run.

## What I'd tell myself at the start of Phase 2

- **Evaluate retrieval and generation separately.** A bad answer can come from either, and one number hides which.
- **Read the prompts, not only the scores.** One trace showed in minutes what the table couldn't.
- **A metric that can't fail measures nothing.** Ask what answer would make it fail.
- **A search made before the model reads any telemetry can't use what the telemetry shows.** That's a design limit of
  "search once, before the run", not a bug.
- **An optional tool is skipped when the model can finish without it.** Make it a step, then measure.
- **Pass a logger to the framework.** `TextSearchProvider` swallows search failures and carries on without context.

## What's still open

- On-demand search for the **runbooks** too: it targets the real cause of s01's miss (the query is the alert).
- A memory set with near misses and a stale entry, and a score that also reads the suggested actions.
- No eval over MCP yet.

Next: **Phase 3, the workflow**: triage, parallel investigation, human approval and checkpoints. The question this phase
leaves open is when to search and what to hand over, and a workflow lets code make that choice instead of the model.

The code is at the [`phase-2` tag](https://github.com/sebnet/maf-incident-responder/tree/phase-2) (once pushed). The raw numbers, with their caveats, are in `evals/results/phase-2.md`.
