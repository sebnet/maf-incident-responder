---
title: "An on-call assistant with Microsoft Agent Framework: tools that don't drown the model"
subtitle: "Phase 1: one agent, three read-only tools, a structured diagnosis, and the first eval numbers"
tags: dotnet, ai, agents, microsoft-agent-framework, opentelemetry
---

In the [introduction](https://incident-responder-1.hashnode.dev/i-m-learning-microsoft-agent-framework-by-building-an-on-call-agent-in-public)
I promised numbers instead of vibes. This is the first phase with numbers.

The goal of Phase 1 was small on purpose: **one agent, in a terminal, that answers "what's wrong with orders-api?"
with a structured diagnosis backed by evidence**, and an eval runner that scores it against incidents whose root cause
I know because I injected them.

The result: on the first run, the agent got two of the three scenarios right every time, at about a quarter of a
cent per diagnosis. The third found the right problem every time and still scored zero, because of one sentence in my
output type. Fixing it took two phrases, and I'll show why the resulting 9/9 comes with an asterisk.

## The lab in one minute

The agent investigates a small lab system I built to break on purpose: two .NET APIs (`orders-api` calls `catalog-api`),
Postgres, a load generator (without traffic there is no error rate to alert on) and Grafana LGTM for logs, metrics and
traces. A control endpoint lets me inject a fault on demand. The errors it produces read like production errors, and
nothing in the telemetry says "injected", so the agent can't read the answer off the screen.

Three scenarios, each with a root cause I know because I caused it:

- **s01:** `catalog-api` fails on corrupt data. The alert fires on `orders-api`, which only sees the 500s.
- **s02:** `orders-api` gets slow. No errors, just p95 climbing.
- **s03:** a background export job in `orders-api` holds every connection of the Postgres pool, and normal requests fail.

## The agent is the easy part

In Microsoft Agent Framework (MAF), the agent itself is a few lines:

```csharp
return chatClient
    .AsAIAgent(instructions: Instructions, name: "OnCallAssistant",
               description: "Investigates production symptoms using read-only logs, metrics and traces.",
               tools: tools.AsAITools())
    .AsBuilder()
    .UseOpenTelemetry(TelemetrySourceName, configure: a => a.EnableSensitiveData = sensitiveTelemetry)
    .Use(toolMiddleware.InvokeAsync)
    .Build();
```

`AsAIAgent` turns any `IChatClient` (here, a Foundry deployment of `gpt-4.1-mini`) into a `ChatClientAgent`. You give
it instructions and tools, and it runs the loop: send the conversation, run the tools the model asks for, send the
results back, repeat until the model answers. One `RunAsync` is **not one model call**. In this phase a diagnosis
took 3–4 round trips.

That loop is the whole value of an agent and also its price: **the model decides the steps.** Same incident, same
prompt: one run took 3 round trips, another took 4 with a different tool. When you already know the steps, you
don't want an agent. You want code, or a workflow with agents only in the steps that need judgment. That's Phase 3.
Investigating an incident you've never seen is exactly where you don't know the steps.

The interesting work was everywhere around those few lines.

## Tools: the model only sees what you give it

The model can't open Grafana. Everything it knows about the incident comes from three tools:

- `get_error_logs(service, minutes)`: *what* is failing
- `get_metric(service, metric, minutes)`: *when* it started and *how bad* it is
- `get_trace(traceId)`: *where* in the call chain it fails

Raw telemetry is the worst possible input for a model: thousands of log lines, a sample per second, traces with
dozens of spans. And a tool's output is the model's next input, re-sent on **every later round trip** of the run. So
each tool does in code what code does better than a model:

- **Logs** are grouped by message template, exception and request, ids are normalized (`/items/3` → `/items/{n}`),
  counted, top-N, one sample trace id per group.
- **Metrics** become min/max/avg/last plus at most 30 points.
- **Traces** become total duration, the 5 slowest spans and the error spans.
- **Everything is bounded:** a time window of at most 120 minutes, whatever the model asks for.

To get a feel for the gap, take the Loki response I recorded for the test suite: three minutes of s01, 14 error
lines from `orders-api`. Loki returns it as 20 KB of JSON, because every line carries its full set of labels. The
tool turns the same 14 lines into 2 groups (the unhandled exception and Polly giving up, 7 occurrences each) in 951
characters, about 20 times less. And that is only three minutes of traffic: the raw response grows with every line,
the summary only with every *distinct* error.

A full investigation reads 3–4 tool results of 160–1,960 characters each. The whole diagnosis, prompt and tool
definitions included, is ~4,000–5,600 input tokens.

### The circuit breaker that wasn't (or was)

The lab's HTTP clients use .NET's standard resilience handler (Polly): 4 attempts per call, plus a circuit breaker.
When `catalog-api` fails in s01, Polly logs every attempt, and the line looks like this:

```
Execution attempt. Source: '-standard//Standard-Retry', Operation Key: '', Result: '500', Handled: 'True', Attempt: '3', ...
```

That is a line about a **retry**, but in 2 of 2 runs the model reported "the circuit breaker opened". I took it for a
hallucination and rewrote the line in plain words, built in code from the log entry's structured fields (the log level
decides between "retries exhausted" and "will retry"):

```
outgoing call failed, retries exhausted: GET https+http://catalog-api/items/{n} -> 500 after 4 attempts
```

The breaker claims stopped. Later, looking at Loki for something else, I found that the breaker *does* open
intermittently during s01 (27 times over about 30 hours of runs). One later run mentioned it, and its time window
contained such an event, so it was right. I never checked the windows of the first two runs, so I can't say they were
wrong. Calling them hallucinations was premature.

Two lessons. **Unclear tool output gets "completed" by the model**, so write it in plain words. And **check the data
before calling something a hallucination.**

## Middleware: rules that hold however the model behaves

MAF has middleware at three levels: around the whole run, around each model call, and around each tool call. I used
one, around tool calls, for two things:

1. **A round-trip budget.** `FunctionInvocationContext.Iteration` tells you which round trip of the run you're in.
   Past the limit, the tool doesn't run. The model gets a tool result saying "budget exhausted, answer with what you
   have", so the run still ends with a diagnosis instead of an exception.
2. **Result sizes.** Every tool call logs how many characters the model will read, and warns above 4,000. It never
   cuts: keeping results small is the tool's job, and the middleware just makes it visible.

Cost per run is round trips × what each one re-sends. The budget bounds the first, the size log shows the second.

One gotcha: with Microsoft.Extensions.AI 10.11.0, `Iteration` is 0-based for the first round trip, although the docs
describe the first request as iteration 1. I only know that because a test with a scripted fake model failed.

Honest number: in this phase the budget (10) was **never hit**. Maximum 4 round trips. It's a safety net for now.

## Structured output: the answer is a C# type

To score a diagnosis, I can't parse "the problem seems to be in the catalog service". So the final answer is a
`Diagnosis`:

```csharp
public sealed record Diagnosis(
    [property: Description("Service where the root cause is, which may differ from the alerting service")] string RootCauseService,
    [property: Description("What is wrong in the root-cause service. ApplicationError: ... DatabaseConnectivity: ...")] RootCauseCategory Category, // shortened here: the full text is in the s03 section
    [property: Description("Root cause in one sentence")] string RootCause,
    [property: Description("0..1")] double Confidence,
    IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<string> SuggestedActions);
```

`agent.RunAsync<Diagnosis>(...)` builds a JSON schema from the type, sends it to the model, and deserializes
the final answer. Tools keep working during the run. Only the last answer has to fit the schema.

The `[Description]`s on the record's properties travel in the schema, so **they're part of the prompt.** (The category
text is shortened above; the full version is in the s03 story below.) Remember that, because it comes back there.

## Seeing the agent think: OpenTelemetry

`UseOpenTelemetry` gives each run a trace with three layers: `invoke_agent` for the whole run, one `chat` span per
model round trip, one `execute_tool` span per tool. I send them to the same Grafana LGTM stack as the lab, so the
agent's traces sit next to the traces of the system it's investigating.

![A Tempo trace of one diagnosis: an invoke_agent span containing three chat spans of about two seconds each and four execute_tool spans that take milliseconds](https://raw.githubusercontent.com/sebnet/maf-incident-responder/main/blog/img/01-agent-traces.png)

In this run the whole diagnosis took 7.55 s: three model calls of 1.8–2.9 s each, and four tool calls of 3–30 ms. The
tools are not where the time goes.

Small surprise: the system instructions are **not** on the `invoke_agent` span. The agent adds them later, when it
calls the model, so you find them (and the schema) on the `chat` spans.

## The eval runner

This is the part that makes the rest honest. Per scenario and repetition, the runner:

1. clears every fault and lets the lab settle for 5 minutes,
2. injects the fault,
3. lets traffic flow for a warmup period,
4. builds a fresh agent whose tools can't look further back than 5 minutes before the injection (so a run never sees
   the previous one's telemetry),
5. asks for a diagnosis with nothing but the alert,
6. clears the fault, scores the answer, and records tokens, cost, round trips, tools and latency.

The ground truth (root cause service, category, terms the answer must mention) is written by me, from the fault I
injected. Never by a model.

## The numbers

`gpt-4.1-mini` (set with the `Foundry__Model` environment variable; the repo's default model is a different one), 3 runs
per scenario:

| Scenario | What I broke | Service | Category | All correct | Tokens in / out (avg) | Cost per diagnosis | Latency |
|---|---|---|---|---|---|---|---|
| s01 | catalog-api fails on corrupt data; orders-api alerts | 3/3 | 3/3 | 3/3 | 5,649 / 344 | ~$0.003 | 12.2 s |
| s02 | orders-api is slow, no errors | 3/3 | 3/3 | 3/3 | 3,828 / 314 | ~$0.002 | 10.8 s |
| s03 | a background job holds every Postgres connection | 3/3 | **0/3** | **0/3** | 4,160 / 309 | ~$0.002 | 11.5 s |

**s01** is the one I cared about most: the alert fires on orders-api, but the culprit is catalog-api. In every run the
agent followed the dependency, opened a sample trace, found the `InvalidOperationException` inside catalog-api, and
never blamed the service that alerted.

**s02** was clean: orders-api p95 up, no error logs, catalog-api's latency flat. Conclusion: "the delay is inside
orders-api". It ruled out the dependency with data rather than assuming it.

### s03: right answer, wrong label

In s03 a "background export job" in orders-api grabs all 20 connections of the Postgres pool, and normal requests fail
with Npgsql's real error: "The connection pool has been exhausted".

All three runs found exactly that: orders-api, connection pool exhausted, `NpgsqlException`, max pool size 20, with
confidence 1. And all three labelled it `ResourceSaturation` instead of `DatabaseConnectivity`. Score: 0/3.

The reason is where the words live. There are two places in my code that define what each category means. First, a
`[Description]` on each enum value:

```csharp
public enum RootCauseCategory
{
    [Description("The service cannot get or use database connections: pool exhausted, database down or refusing connections.")]
    DatabaseConnectivity,

    [Description("CPU, memory, threads or queues are exhausted.")]
    ResourceSaturation,
    // ...
}
```

That `DatabaseConnectivity` text *does* say "pool exhausted". But **descriptions on enum values don't reach the JSON
schema** (with Microsoft.Extensions.AI 10.11.0). This is the `category` property of the schema that
`RunAsync<Diagnosis>` generates and sends to the model (captured from the current code, so it already includes the fix
described below):

```json
"category": {
  "description": "What is wrong in the root-cause service. ApplicationError: running but failing requests because of its own code or data. DependencyFailure: down, unreachable or timing out at network level. Latency: slow but not failing. DatabaseConnectivity: cannot get or use database connections, including an exhausted connection pool. BadDeployment: started with a deployment or config change. ResourceSaturation: CPU, memory, threads or queues exhausted (database connection pools are DatabaseConnectivity). Unknown: not enough evidence.",
  "type": "string",
  "enum": ["Unknown", "ApplicationError", "DependencyFailure", "Latency", "DatabaseConnectivity", "BadDeployment", "ResourceSaturation"]
}
```

The `enum` lists only the names. The sentences from the C# attributes appear nowhere in it. So those descriptions are
for humans reading the code, and the model never sees them.

The second place is the `[Description]` on the `Category` property of `Diagnosis`. That one is a property description, so
it travels in the schema, and it is the only definition the model reads. I knew about the enum limitation and even had a
test for it, so I had copied the definitions there. This is what that copy said when s03 scored 0/3:

```csharp
[property: Description(
    "What is wrong in the root-cause service. ApplicationError: running but failing requests because of its own code or data. " +
    "DependencyFailure: down, unreachable or timing out at network level. Latency: slow but not failing. " +
    "DatabaseConnectivity: cannot get or use database connections. BadDeployment: started with a deployment or config change. " +
    "ResourceSaturation: CPU, memory, threads or queues exhausted. Unknown: not enough evidence.")]
RootCauseCategory Category,
```

The copy was shorter than the original and dropped "pool exhausted". So the model saw "exhausted" under
`ResourceSaturation` and nothing about pools under `DatabaseConnectivity`, and picked the obvious one.

Is the model wrong? A connection pool *is* a saturated resource. The taxonomy was ambiguous, and the model resolved it
differently from me. A schema guarantees the shape of the answer, not that you and the model agree on what the words
mean.

The fix was two short phrases on the property, saying where a connection pool belongs:

```diff
-"DatabaseConnectivity: cannot get or use database connections. BadDeployment: started with a deployment or config change. " +
-"ResourceSaturation: CPU, memory, threads or queues exhausted. Unknown: not enough evidence.")]
+"DatabaseConnectivity: cannot get or use database connections, including an exhausted connection pool. " +
+"BadDeployment: started with a deployment or config change. " +
+"ResourceSaturation: CPU, memory, threads or queues exhausted (database connection pools are DatabaseConnectivity). " +
+"Unknown: not enough evidence.")]
```

It's a prompt change, so all three scenarios ran again:

| Scenario | Before | After |
|---|---|---|
| s01 | 3/3 | 3/3 |
| s02 | 3/3 | 3/3 |
| s03 | 0/3 | **3/3** |

Same tools, same investigation, same cost (~$0.002 per diagnosis). Only the words in the schema changed. That
might be the most useful number of the phase: **a wording change in the output type moved one scenario from 0% to
100%.**

An honest asterisk: I changed the prompt after seeing s03's result, then re-ran s03. That makes the 3/3 a *fix*, not
a held-out measurement. It shows that the wording was the cause, but not that the new wording generalizes. And the
taxonomy was ambiguous to begin with: a connection pool really is a saturated resource, so part of what I did was
tell the model which label *I* prefer. To test whether the fix generalizes I need an incident I haven't tuned on.
That's one of the first things I'll add to the eval set.

### When the evidence lies

My scorer checks fields: root-cause service, category, and terms the answer must mention. It doesn't check whether
each piece of evidence came from a tool the agent actually called. In one s01 run, the evidence cited catalog-api's
*logs*, and the agent never called the logs tool on catalog-api. The fact was true (it was in a trace it had opened),
but the source was invented, and the run scored full marks.

This matters for every number in the table above: **an accuracy score tells you the answer was right, not that the
reasoning was grounded.** An on-call engineer who follows a cited source that doesn't exist loses time exactly when
they can't afford it. The Phase 1 scorer had that gap. I closed it afterwards, in Phase 2
([`aa30dda`](https://github.com/sebnet/maf-incident-responder/commit/aa30dda)): every cited source must now match a
tool call that actually happened.

### What no run found

No run found *who* was holding the connections. The export job announces itself in an Information log, and the agent
only reads error logs. Its 20-second queries are in spans the agent never opened. Two of three runs suggested
"increase Max Pool Size" as the first action. The team's runbook for this incident says, in bold, **don't**: it hides
the problem and moves the pressure to Postgres.

That's the setup for Phase 2. The agent gets the runbooks. Does that stop the bad advice? Does it send the agent
looking for the job?

## What I'd tell myself at the start of Phase 1

- **Tool output is prompt.** Design it as carefully as the instructions, and in plain words.
- **Descriptions on your output type are prompt too**, and only the ones that reach the schema count.
- **Score the evidence, not only the answer.** A right answer with an invented source still scored full marks, until I
  added a check for it.
- **Three runs is a small sample, and a fix tested on the scenario it fixed proves less than it seems.** 9/9 on three
  synthetic, single-cause faults says the agent handles these cases, not that it's accurate. Real incidents are messier.

Next: **Giving the agent a team memory**: runbooks through RAG, a memory of past incidents, and the telemetry tools
moved behind an MCP server. With s03 as the first test of whether knowledge helps.

The code for this post is at the [`phase-1` tag](https://github.com/sebnet/maf-incident-responder/tree/phase-1). It
includes the category fix, so it reproduces the 9/9. To see the 0/3, check out commit `24ed108`.
