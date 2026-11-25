using System.Globalization;
using CommunityToolkit.VectorData.InMemory;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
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
public sealed partial class RunbookSearch : IDisposable
{
    private const string CollectionName = "runbooks";

    private readonly VectorStoreCollection<string, RunbookChunk> _collection;

    private RunbookSearch(VectorStoreCollection<string, RunbookChunk> collection, IReadOnlyList<RunbookChunk> chunks)
    {
        _collection = collection;
        SectionCount = chunks.Count;
        RunbookNames = [.. chunks.Select(c => c.RunbookName).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>How many runbook sections are indexed.</summary>
    public int SectionCount { get; }

    /// <summary>Names of the indexed runbooks (file names without extension): what the model can cite as <c>runbook:&lt;name&gt;</c>.</summary>
    public IReadOnlyCollection<string> RunbookNames { get; }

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
        return new RunbookSearch(collection, chunks);
    }

    /// <summary>
    /// The agent-side half of RAG: a context provider that, before each agent run, searches with the user's request
    /// and adds the top sections to the model's input as an "Additional Context" message, each with its runbook name
    /// (<c>SourceDocName</c>) so the model can cite it. By default the search text is the current request only: with
    /// <c>RecentMessageMemoryLimit</c> at 0, a follow-up like "and the second one?" is searched as exactly that.
    /// </summary>
    /// <param name="top">How many sections to add per run.</param>
    /// <param name="loggerFactory">
    /// Strongly recommended. <see cref="TextSearchProvider"/> catches every exception of the search (a failing embedding
    /// call, say) and carries on without context: without a logger that failure is invisible and RAG silently turns
    /// into "no runbooks". With one, the failure is logged as an error and each search logs what it retrieved.
    /// </param>
    /// <param name="onSearch">
    /// Called with the hits of every search, right after it. The eval runner uses it to record which sections each
    /// run was given, so retrieval can be scored apart from the answer.
    /// </param>
    public TextSearchProvider CreateContextProvider(
        int top = 3, ILoggerFactory? loggerFactory = null, Action<IReadOnlyList<RunbookHit>>? onSearch = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);
        var logger = loggerFactory?.CreateLogger<RunbookSearch>();
        return new TextSearchProvider(
            async (text, cancellationToken) =>
            {
                var hits = await SearchAsync(text, top, cancellationToken).ConfigureAwait(false);
                onSearch?.Invoke(hits);
                if (logger is not null && logger.IsEnabled(LogLevel.Information))
                {
                    // CA1873 false positive: the IsEnabled guard above is not recognised for [LoggerMessage] methods.
#pragma warning disable CA1873
                    LogSearch(logger, text.Length, DescribeHits(hits));
#pragma warning restore CA1873
                }

                return hits.Select(h => new TextSearchProvider.TextSearchResult
                {
                    SourceName = h.RunbookName,
                    SourceLink = $"docs/runbooks/{h.RunbookName}.md",
                    Text = h.Text,
                    RawRepresentation = h,
                });
            },
            new TextSearchProviderOptions { SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke },
            loggerFactory);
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

    private static string DescribeHits(IReadOnlyList<RunbookHit> hits) =>
        hits.Count == 0
            ? "no hits"
            : string.Join(", ", hits.Select(h => string.Create(CultureInfo.InvariantCulture, $"{h.RunbookName} / {h.Section} ({h.Score:0.00})")));

    [LoggerMessage(Level = LogLevel.Information, Message = "Runbook search ({QueryChars} chars): {Hits}")]
    private static partial void LogSearch(ILogger logger, int queryChars, string hits);
}
