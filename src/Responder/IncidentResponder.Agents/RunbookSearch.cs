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

    // Each TextSearchProvider needs its own state key; the default is the type name, shared by the memory's provider.
    private const string StateKey = "RunbookSearch";

    private readonly VectorStoreCollection<string, RunbookChunk> _collection;
    private readonly IReadOnlyList<RunbookChunk> _chunks;

    private RunbookSearch(VectorStoreCollection<string, RunbookChunk> collection, IReadOnlyList<RunbookChunk> chunks)
    {
        _collection = collection;
        _chunks = chunks;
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
    /// <param name="wholeRunbooks">
    /// Give the model every section of each runbook the search touched, instead of only the sections it matched. The
    /// oracle runs showed that a section handed over without its neighbours misleads: s03 got the advice (Mitigation)
    /// without the section that names the problem (Signals), or the other way round. Costs more input tokens.
    /// </param>
    public TextSearchProvider CreateContextProvider(
        int top = 3, ILoggerFactory? loggerFactory = null, Action<IReadOnlyList<RunbookHit>>? onSearch = null, bool wholeRunbooks = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);
        var logger = loggerFactory?.CreateLogger<RunbookSearch>();
        return new TextSearchProvider(
            async (text, cancellationToken) =>
            {
                var hits = await SearchAsync(text, top, cancellationToken).ConfigureAwait(false);
                if (wholeRunbooks)
                {
                    hits = ExpandToWholeRunbooks(hits);
                }

                onSearch?.Invoke(hits);
                if (logger is not null && logger.IsEnabled(LogLevel.Information))
                {
                    // CA1873 false positive: the IsEnabled guard above is not recognised for [LoggerMessage] methods.
#pragma warning disable CA1873
                    LogSearch(logger, text.Length, DescribeHits(hits));
#pragma warning restore CA1873
                }

                return ToResults(hits);
            },
            new TextSearchProviderOptions { SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke, StateKey = StateKey },
            loggerFactory);
    }

    /// <summary>
    /// The sections named by <paramref name="sectionKeys"/>, each written <c>"runbook-name / Section heading"</c> (the form
    /// used by <c>relevantSections</c> in the eval scenarios), in the order given. Throws when a name matches nothing: a
    /// typo must not silently turn into "no context".
    /// </summary>
    public IReadOnlyList<RunbookHit> GetSections(IEnumerable<string> sectionKeys)
    {
        ArgumentNullException.ThrowIfNull(sectionKeys);
        return
        [
            .. sectionKeys.Select(key =>
            {
                var chunk = _chunks.FirstOrDefault(c => string.Equals($"{c.RunbookName} / {c.Section}", key.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No runbook section '{key}'. Known: {string.Join("; ", _chunks.Select(c => $"{c.RunbookName} / {c.Section}"))}.", nameof(sectionKeys));
                return new RunbookHit(chunk.RunbookName, chunk.Section, chunk.Text, null);
            }),
        ];
    }

    /// <summary>
    /// <b>Measurement only, never a real mode.</b> A context provider that skips the search and always gives the agent the
    /// sections named by <paramref name="sectionKeys"/>, whatever the question. The eval runner uses it ("oracle" mode)
    /// to give the agent perfect retrieval by construction, to tell whether a bad answer comes from the search or from the
    /// model: the sections are the scenario's answer key, so the result is not a valid score for the agent.
    /// Same message format as <see cref="CreateContextProvider"/>, so the model sees the same kind of input.
    /// </summary>
    public TextSearchProvider CreateOracleContextProvider(
        IReadOnlyList<string> sectionKeys, ILoggerFactory? loggerFactory = null, Action<IReadOnlyList<RunbookHit>>? onSearch = null)
    {
        ArgumentNullException.ThrowIfNull(sectionKeys);
        var sections = GetSections(sectionKeys); // fails now, not in the middle of a run
        return new TextSearchProvider(
            (_, _) =>
            {
                onSearch?.Invoke(sections);
                return Task.FromResult(ToResults(sections));
            },
            new TextSearchProviderOptions { SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke, StateKey = StateKey },
            loggerFactory);
    }

    private static IEnumerable<TextSearchProvider.TextSearchResult> ToResults(IEnumerable<RunbookHit> hits) =>
        hits.Select(h => new TextSearchProvider.TextSearchResult
        {
            SourceName = h.RunbookName,
            SourceLink = $"docs/runbooks/{h.RunbookName}.md",
            Text = h.Text,
            RawRepresentation = h,
        });

    /// <summary>
    /// Every section of every runbook that appears in <paramref name="hits"/>: runbooks in the order of their best hit, the
    /// sections of each in document order. A section that was a hit keeps its score, the others have none.
    /// </summary>
    public IReadOnlyList<RunbookHit> ExpandToWholeRunbooks(IReadOnlyList<RunbookHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);
        return
        [
            .. hits.Select(h => h.RunbookName).Distinct(StringComparer.Ordinal).SelectMany(name =>
                _chunks.Where(c => c.RunbookName == name).Select(c =>
                    new RunbookHit(c.RunbookName, c.Section, c.Text,
                        hits.FirstOrDefault(h => h.RunbookName == c.RunbookName && h.Section == c.Section)?.Score))),
        ];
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
