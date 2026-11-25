# Context providers (`TextSearchProvider`) — notes

- Phase: 2
- Samples studied: `../agent-framework/dotnet/samples/02-agents/AgentWithRAG/AgentWithRAG_Step01_BasicTextRAG`
  (run unchanged) and `Step02_CustomVectorStoreRAG` (read). Source read in the clone:
  `dotnet/src/Microsoft.Agents.AI/TextSearchProvider.cs`, `TextSearchProviderOptions.cs`,
  `ChatClient/ChatClientExtensions.cs`
- MAF version: 1.28.0

## The problem it solves

`rag.md` is about finding the right runbook sections. This is about getting them to the model. Without a context
provider you would build the prompt yourself at every call site: search, format, prepend, and remember to do it for
the CLI, for the eval runner and later for the workflow. An `AIContextProvider` is a hook the agent calls before
each run (and after it); the provider can add messages, instructions or tools to what the model receives, with no
change to the agent's code or its tools.

## How it works

`TextSearchProvider` is the ready-made provider for search. You give it one delegate, `(string query, ct) → results`,
and it does the rest:

```csharp
// RunbookSearch.CreateContextProvider: the whole integration is this delegate plus options
new TextSearchProvider(
    async (text, ct) => (await SearchAsync(text, top, ct))
        .Select(h => new TextSearchProvider.TextSearchResult { SourceName = h.RunbookName, Text = h.Text, ... }),
    new TextSearchProviderOptions { SearchTime = TextSearchBehavior.BeforeAIInvoke },
    loggerFactory);
```

With `BeforeAIInvoke` (verified in `TextSearchProvider.cs`):

1. Before the run, the provider takes the text of the request messages. By default only the *external* ones (what
   the caller sent), so injected messages don't feed the next search. With `RecentMessageMemoryLimit` at its default
   of 0, **only the current request is used**: a follow-up like "and the second one?" is searched as exactly that.
2. It calls your delegate with that text and formats the results as one user message: a context prompt ("## Additional
   Context ..."), each result with `SourceDocName` / `SourceDocLink`, and a citations prompt asking the model to cite.
3. That message is added to the input of the run. The model sees it before its first answer or tool call.

The provider goes in `ChatClientAgentOptions.AIContextProviders`. The shortcut `chatClient.AsAIAgent(instructions,
name, description, tools)` has no parameter for it, so `OnCallAssistant.Create` builds the agent from
`ChatClientAgentOptions` when a provider is given, and keeps the shortcut when not (so "RAG off" is the Phase 1 agent).

The other mode, `OnDemandFunctionCalling`, exposes the same search as a tool the model calls itself (name and
description from `FunctionToolName` / `FunctionToolDescription`). Used for the incident memory (`incident-memory.md`),
not yet for the runbooks. Two things to know about it: the tool returns the formatted results, and **an empty result
is an empty string** unless you supply a `ContextFormatter`; and several `TextSearchProvider`s on one agent each need
their own `StateKey`, or MAF throws at construction.

**The prompt.** With a provider, `OnCallAssistant.RunbookInstructions` is appended to the instructions: runbooks are
"guidance, not evidence"; confirm with the tools; cite a runbook that shapes the answer as an evidence item with source
`runbook:<SourceDocName>`. It is added only when a provider exists, so the no-RAG prompt stays identical to Phase 1
(a test compares it character for character) and an eval difference can be attributed to RAG.

## When NOT to use it

- **When the model should decide what to search for.** `BeforeAIInvoke` searches once, before the model has looked
  at anything. For an incident the useful query is often what the *tools* find (the exception name in the logs).
  That's the case for `OnDemandFunctionCalling`, at the cost of the model having to decide to search.
- **When the extra context would stay in a long chat.** Injected messages are part of the conversation the model
  re-reads. See the history gotcha below.
- **When nothing needs to be fresh per run.** Static guidance belongs in the instructions, not in a search.

## Gotchas

- **A failing search is swallowed.** `TextSearchProvider` catches every exception from your delegate (an embedding
  call that returns 404, a revoked credential) and carries on with no context. It logs the error only if you gave it
  a logger, and I first did not: RAG would have turned into "no runbooks" with no sign of it. Now
  `CreateContextProvider` takes an `ILoggerFactory`, logs each search (`Runbook search (170 chars): runbook / section
  (score), ...`) and a test checks that a failing search is logged and the run still answers. Pass a logger factory
  to any provider you build.
- **The search text is the request, not the situation.** See `rag.md`: a generic `/diagnose` makes a generic query.
- **Retrieved messages end up in chat history by default.** The samples add `StorageInputRequestMessageFilter` to the
  history provider to keep them out; otherwise each turn re-stores the retrieved text and the history grows. Not
  applied here (evals and `/diagnose` are single-turn). Unverified for the multi-turn CLI chat.
- **Step01 builds its chat client with `AsIChatClientWithStoredOutputDisabled()`** (experimental), because the
  Responses API stores conversations on the server by default and that conflicts with local chat history. This repo's
  `ChatClientFactory` uses the plain `AsIChatClient`. Single-turn runs don't care. A second question in the CLI
  with a provider is **not verified** against the real API.
- **Cost per round trip is probably multiplied.** The injected message is part of the input, and each tool round
  trip re-sends the conversation. I expect the retrieved text to be paid for once per round trip, not once per run.
  Not measured: the eval's token counts will show it.
- **Logging the query is off by default.** The provider redacts search input and results in its own logs unless
  `EnableSensitiveTelemetryData` is set. Our own log line shows runbook names and scores, not the text.
- **Citations are a request, not a guarantee.** In the one run where it mattered the model cited the right runbook
  (`runbook:orders-api-5xx-from-catalog-api`) and ignored the two irrelevant sections it was given, but its suggested
  actions did not use the runbook's mitigation steps. The eval scorer therefore checks the advice and the evidence
  labels (`mustNotSuggest`, `evidence_ok` in `evals/README.md`).

## Numbers

Pending the eval comparison, `evals/results/phase-2.md`. What exists so far is one CLI run (see `rag.md`), which is
an observation, not a measurement.
