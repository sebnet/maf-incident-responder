using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using CommunityToolkit.VectorData.InMemory;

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

    private RunbookSearch(VectorStoreCollection<string, RunbookChunk> collection) => _collection = collection;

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
        return new RunbookSearch(collection);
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
