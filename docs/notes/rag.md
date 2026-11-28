# RAG over runbooks — notes

- Phase: 2
- Samples studied: `../agent-framework/dotnet/samples/02-agents/AgentWithRAG/AgentWithRAG_Step01_BasicTextRAG` (run
  unchanged), `.../AgentWithRAG_Step02_CustomVectorStoreRAG` (read; it needs a Qdrant container, not run)
- MAF version: 1.28.0 (Microsoft.Extensions.AI 10.11.0, `CommunityToolkit.VectorData.InMemory` 1.0.1,
  `Microsoft.Extensions.VectorData.Abstractions` 10.10.0)

This note is about the retrieval half: turning the runbooks into something searchable by meaning. How the results
reach the model is in `context-providers.md`.

## The problem it solves

The team's knowledge lives in `docs/runbooks/`, and the model has never seen it. Without RAG there are two options:
paste every runbook into every prompt (cost grows with the corpus, and most of it is irrelevant to any one incident),
or hope the model's general knowledge matches how *this* team does things. It doesn't: in the Phase 1 baseline all
three s03 runs suggested "increase Max Pool Size", which the team's runbook says not to do. RAG searches the
runbooks at run time and gives the model only the few sections closest to the question.

## How it works

```
docs/runbooks/*.md ──RunbookParser──> sections ──embedding model──> vectors ──> InMemoryVectorStore
                                                                                      ▲
question / alert text ──embedding model──> vector ──cosine similarity, top N──────────┘
```

1. **Chunking.** `RunbookParser` splits each file on `##` headings, one chunk per section, and puts the runbook's
   title in front of every chunk. A "Mitigation" section read alone still says which runbook it belongs to. A `##`
   inside a code block is not a heading.
2. **Schema.** `RunbookChunk` is a plain class whose attributes are the schema: `[VectorStoreKey]`,
   `[VectorStoreData]`, and `[VectorStoreVector(1536)]` on a property that just returns `Text`. The store calls the
   embedding generator on that text, on upsert and on search.
3. **Index.** `RunbookSearch.LoadAsync` creates an `InMemoryVectorStore` with the embedding generator, upserts all
   chunks, and `SearchAsync(query, top)` returns the closest sections with a similarity score.
4. **Embeddings.** `ChatClientFactory.CreateFoundryEmbeddings` builds the client against the resource's Azure OpenAI
   endpoint (`https://<resource>.openai.azure.com/openai/v1`), not the project route. The MAF Step01 sample says the
   project route returns 404 for embeddings on some Foundry projects; I followed it without testing the other route.

I used the Step02 style (a typed record on the vector store, about 60 lines) and not Step01's `TextSearchStore`. That
helper lives in the sample folder, not in a package (about 390 lines in four files, with hybrid search, namespaces
and source retrieval), and none of it is needed for three small files.

## When NOT to use it

- **When the corpus fits in the prompt.** Three runbooks of about four sections each are small. Pasting them all in
  would cost a fixed number of tokens, retrieve nothing wrong, and need no embedding model. RAG earns its place when
  the corpus stops fitting. Here it is mostly a way to learn the mechanism, and the evals have to show it also helps.
  The middle path (search by section, return the whole runbook of each hit) is built and measured: see Numbers.
- **When exact terms matter more than meaning.** An error code or a metric name is better found by keyword search.
  Embeddings blur them. (The sample's `TextSearchStore` does hybrid search when the store supports it; the in-memory
  store here is vector-only.)
- **When the content changes constantly.** This index is built at start-up and never refreshed.

## Gotchas

- **The index is rebuilt on every process start.** Each CLI launch or eval run calls the embedding model for all
  15 sections again. Cheap here, but real. Persist the vectors if the corpus grows.
- **The dimension is hard-coded.** `RunbookChunk.EmbeddingDimensions = 1536` fits `text-embedding-3-small`. A model
  with another size (`text-embedding-3-large` has 3072) needs the constant changed. It's an attribute argument, so it
  can't come from configuration without switching to a runtime `VectorStoreCollectionDefinition`.
- **The embedding deployment is a second model.** `Foundry:EmbeddingModel` is separate from `Foundry:Model`, and the
  endpoint route differs (above).
- **The store always returns N results.** There is no relevance cutoff: a question unrelated to every runbook still
  gets its three "closest" sections. Seen once in the CLI: scores of 0.60, 0.59 and 0.58 for the top three, a spread
  too small to separate good hits from bad. A similarity threshold would not have helped there.
- **The query decides everything, and `/diagnose` makes a poor one.** For `/diagnose orders-api` the search text is
  "Manual diagnosis requested for orders-api" plus boilerplate: no symptom. Two CLI runs retrieved the right
  runbook's *Overview* but not its *Mitigation*, and the other two hits were from the latency runbook. The eval alerts
  carry a real description, so they may do better. Not measured yet.
- **The README of `docs/runbooks/` is not a runbook.** It is skipped by name. Without that it would be indexed.
- **A wrong path or an empty folder fails loudly.** An index over nothing would silently turn RAG into "no runbooks".
- **The tests prove the plumbing, not the quality.** The fake embedding generator hashes words into dimensions, so
  texts that share words end up close. That shows chunking, ranking order, filtering and error handling work. It says
  nothing about how well `text-embedding-3-small` ranks these sections.

## Numbers

- Corpus: 3 runbooks, 15 sections.
- One CLI `/diagnose orders-api` on s01 with RAG on: input 11,003 tokens (4 tool calls plus one on catalog-api),
  against 7,212 in an earlier run without it. **Not a valid comparison**: different tool calls and result sizes, one
  run each.
- The eval comparison is in `evals/results/phase-2.md`. Short version, 3 to 6 runs per cell (small sample):
  - The search returned the wrong sections: for s01 never the 5xx runbook, for s03 the right runbook's Signals but not its
    Mitigation (the "don't raise Max Pool Size" advice). The query is the alert, and the s01 and s03 alerts are identical.
  - **Returning the whole runbook of each hit** (`wholeRunbooks`, the "middle path" above) fixed s03: retrieval 3/3 and the
    forbidden advice 3/3 clean, against 1/3 in a same-day control. It costs about 3.5x the input tokens in s03. It does
    nothing for s01, because no section of that runbook is hit to widen.
  - What is left is the query. The model searches better than the alert does, which is why incident memory uses an
    on-demand tool (see `incident-memory.md`). The same on-demand mode for the runbooks is the next experiment.
  - A side finding: the pool runbook asks for connection metrics that the metric tool does not provide, so the model
    tried them and got an error each time. Runbooks and tools need to agree.
