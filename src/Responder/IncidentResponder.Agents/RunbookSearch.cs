using CommunityToolkit.VectorData.InMemory;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

namespace IncidentResponder.Agents;

/// <summary>One retrieved runbook section.</summary>
/// <param name="Score">Similarity to the query (higher is closer). Null if the store does not report one.</param>
public sealed record RunbookHit(string RunbookName, string Section, string Text, double? Score);

/// <summary>
/// Semantic search over the runbooks in <c>docs/runbooks</c>. Embeds every section once at start-up and keeps the
/// vectors in memory: three small files do not need a database. The cost of that choice is that the index is rebuilt
/// (and the embedding model is called) on every process start.
/// </summary>
public sealed class RunbookSearch : IDisposable
{
    private const string CollectionName = "runbooks";

    private readonly VectorStoreCollection<string, RunbookChunk> _collection;

    private RunbookSearch(VectorStoreCollection<string, RunbookChunk> collection, int sectionCount)
    {
        _collection = collection;
        SectionCount = sectionCount;
    }

    /// <summary>How many runbook sections are indexed.</summary>
    public int SectionCount { get; }

    /// <summary>
    /// Reads every <c>*.md</c> in <paramref name="directory"/> except README.md, splits them (see
    /// <see cref="RunbookParser"/>) and indexes the chunks with <paramref name="embeddings"/>.
    /// </summary>
    public static async Task<RunbookSearch> LoadAsync(
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Runbooks directory not found: {directory}");
        }

        var chunks = new List<RunbookChunk>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.md").Order(StringComparer.Ordinal))
        {
            if (string.Equals(Path.GetFileName(file), "README.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var markdown = await File.ReadAllTextAsync(file, cancellationToken);
            chunks.AddRange(RunbookParser.Split(Path.GetFileNameWithoutExtension(file), markdown));
        }

        if (chunks.Count == 0)
        {
            throw new InvalidOperationException($"No runbooks found in {directory}. A search over nothing would silently return nothing.");
        }

        var store = new InMemoryVectorStore(new() { EmbeddingGenerator = embeddings });
        var collection = store.GetCollection<string, RunbookChunk>(CollectionName);
        await collection.EnsureCollectionExistsAsync(cancellationToken);
        await collection.UpsertAsync(chunks, cancellationToken);
        return new RunbookSearch(collection, chunks.Count);
    }

    /// <summary>
    /// The agent-side half of RAG: a context provider that, before each agent run, searches with the user's request
    /// and adds the top sections to the model's input as an "Additional Context" message, each with its runbook name
    /// (<c>SourceDocName</c>) so the model can cite it. By default the search text is the current request only: with
    /// <c>RecentMessageMemoryLimit</c> at 0, a follow-up like "and the second one?" is searched as exactly that.
    /// </summary>
    public TextSearchProvider CreateContextProvider(int top = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);
        return new TextSearchProvider(
            async (text, cancellationToken) =>
            {
                var hits = await SearchAsync(text, top, cancellationToken).ConfigureAwait(false);
                return hits.Select(h => new TextSearchProvider.TextSearchResult
                {
                    SourceName = h.RunbookName,
                    SourceLink = $"docs/runbooks/{h.RunbookName}.md",
                    Text = h.Text,
                    RawRepresentation = h,
                });
            },
            new TextSearchProviderOptions { SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke });
    }

    /// <summary>The <paramref name="top"/> sections closest in meaning to <paramref name="query"/>, best first.</summary>
    public async Task<IReadOnlyList<RunbookHit>> SearchAsync(string query, int top, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var hits = new List<RunbookHit>();
        await foreach (var result in _collection.SearchAsync(query, top, cancellationToken: cancellationToken))
        {
            hits.Add(new RunbookHit(result.Record.RunbookName, result.Record.Section, result.Record.Text, result.Score));
        }

        return hits;
    }

    public void Dispose() => _collection.Dispose();
}
