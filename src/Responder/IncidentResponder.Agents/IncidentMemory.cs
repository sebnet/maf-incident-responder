using System.Globalization;
using System.Text;
using System.Text.Json;
using CommunityToolkit.VectorData.InMemory;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;

namespace IncidentResponder.Agents;

/// <summary>One past incident found by a search.</summary>
/// <param name="Score">Similarity to the query (higher is closer). Null if the store does not report one.</param>
public sealed record IncidentHit(IncidentRecord Record, double? Score);

/// <summary>What the vector store keeps per incident: the text that is embedded. The record itself stays in the JSON file.</summary>
public sealed class IncidentChunk
{
    [VectorStoreKey]
    public string Key { get; set; } = string.Empty;

    [VectorStoreData]
    public string Text { get; set; } = string.Empty;

    /// <summary>Same model and size as the runbooks, so one embedding deployment serves both.</summary>
    [VectorStoreVector(RunbookChunk.EmbeddingDimensions)]
    public string Embedding => Text;
}

/// <summary>
/// The team's memory of confirmed past incidents (Phase 2). A JSON file holds the records, so they survive restarts. An
/// in-memory vector index over their symptoms and root cause, rebuilt at start-up like the runbooks, finds similar ones.
/// Nothing is written unless <see cref="AddAsync"/> is called, and the CLI calls it only when a person confirms.
/// The eval runner never gets one: runs must not learn from each other, and the scenarios' answers must not leak into it.
/// </summary>
public sealed partial class IncidentMemory : IDisposable
{
    /// <summary>Name of the search tool the model sees.</summary>
    public const string ToolName = "search_past_incidents";

    private const string CollectionName = "incidents";
    private const string StateKey = "IncidentMemory";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly VectorStoreCollection<string, IncidentChunk> _collection;
    private readonly List<IncidentRecord> _records;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private IncidentMemory(string path, VectorStoreCollection<string, IncidentChunk> collection, List<IncidentRecord> records)
    {
        _path = path;
        _collection = collection;
        _records = records;
    }

    /// <summary>The incidents in memory, oldest first.</summary>
    public IReadOnlyList<IncidentRecord> Records => _records;

    /// <summary>
    /// Reads <paramref name="path"/> and indexes its records. A file that does not exist yet, or is empty, is an empty memory
    /// (the first run, or a file created by hand), but one that has content and cannot be read is an error: silently starting
    /// empty would then overwrite it. A path that cannot be a file (a folder, or a name with an invalid character such as a
    /// stray quote) is an error too, and it is raised here, at start-up: without this check the first sign was a failed save
    /// after a whole diagnosis had been confirmed.
    /// </summary>
    /// <exception cref="InvalidDataException">The path is not usable as a file, or the file exists but is not valid.</exception>
    public static async Task<IncidentMemory> LoadAsync(
        IEmbeddingGenerator<string, Embedding<float>> embeddings, string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        EnsureUsableAsFile(path);

        List<IncidentRecord> records = [];
        if (File.Exists(path))
        {
            try
            {
                var text = await File.ReadAllTextAsync(path, cancellationToken);
                records = string.IsNullOrWhiteSpace(text) ? [] : JsonSerializer.Deserialize<List<IncidentRecord>>(text, Json) ?? [];
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"The incident memory file is not valid: {path}. Fix or move it; it was not overwritten.", ex);
            }
        }

        var store = new InMemoryVectorStore(new() { EmbeddingGenerator = embeddings });
        var collection = store.GetCollection<string, IncidentChunk>(CollectionName);
        await collection.EnsureCollectionExistsAsync(cancellationToken);
        if (records.Count > 0)
        {
            await collection.UpsertAsync(records.Select(ToChunk), cancellationToken);
        }

        return new IncidentMemory(path, collection, records);
    }

    /// <summary>Adds a confirmed incident: indexed first (so a failing embedding call stores nothing), then written to the file.</summary>
    public async Task AddAsync(IncidentRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_records.Any(r => string.Equals(r.Id, record.Id, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"An incident with id '{record.Id}' is already in memory.", nameof(record));
            }

            await _collection.UpsertAsync(ToChunk(record), cancellationToken);
            _records.Add(record);

            // Written to a temporary file and moved over the old one, so a crash cannot leave half a file.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temporary = _path + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(_records, Json), cancellationToken);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>The <paramref name="top"/> incidents closest in meaning to <paramref name="query"/>, best first.</summary>
    public async Task<IReadOnlyList<IncidentHit>> SearchAsync(string query, int top, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);

        // No records: nothing to find, and no reason to call the embedding model.
        if (_records.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var byId = _records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var hits = new List<IncidentHit>();
        await foreach (var result in _collection.SearchAsync(query, top, cancellationToken: cancellationToken))
        {
            if (byId.TryGetValue(result.Record.Key, out var record))
            {
                hits.Add(new IncidentHit(record, result.Score));
            }
        }

        return hits;
    }

    /// <summary>
    /// Gives the model a tool, <see cref="ToolName"/>, to search the memory itself: <b>on demand</b>, not before the run.
    /// Before the run the only text to search with is the alert, and the alert does not say what is wrong. The model has
    /// read the logs by the time it calls the tool, so it can search with the symptoms it found. Same
    /// <see cref="TextSearchProvider"/> as the runbooks, in its other mode.
    /// </summary>
    /// <param name="loggerFactory">
    /// Recommended: <see cref="TextSearchProvider"/> swallows failures of the search, and each search logs what it found.
    /// </param>
    /// <param name="onSearch">Called with the hits of every search, right after it.</param>
    public TextSearchProvider CreateContextProvider(
        int top = 3, ILoggerFactory? loggerFactory = null, Action<IReadOnlyList<IncidentHit>>? onSearch = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(top, 1);
        var logger = loggerFactory?.CreateLogger<IncidentMemory>();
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
                    SourceName = $"incident:{h.Record.Id}",
                    Text = Describe(h.Record),
                    RawRepresentation = h,
                });
            },
            new TextSearchProviderOptions
            {
                SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling,
                // MAF refuses two providers with the same state key, and the default is the type name: the runbook
                // provider is a TextSearchProvider as well.
                StateKey = StateKey,
                FunctionToolName = ToolName,
                FunctionToolDescription =
                    "Searches the team's confirmed past incidents by meaning. Pass the symptoms you found (error messages, which metric " +
                    "moved), not the alert text. Returns up to " + top.ToString(CultureInfo.InvariantCulture) + " earlier incidents with " +
                    "their root cause and what fixed them: hints from earlier incidents, not evidence about the current one.",
                // Without this an empty result is an empty string, which the model can read as a failure.
                ContextFormatter = Format,
            },
            loggerFactory);
    }

    public void Dispose()
    {
        _collection.Dispose();
        _writeLock.Dispose();
    }

    private static void EnsureUsableAsFile(string path)
    {
        const string Example = @"for example C:\path\to\repo\artifacts\memory\incidents.json";

        var invalid = path.IndexOfAny(Path.GetInvalidPathChars());
        var name = Path.GetFileName(path);
        if (invalid < 0)
        {
            // The file name is the tail of the path, so a bad character in it is at (path length - name length + its index).
            var inName = name.IndexOfAny(Path.GetInvalidFileNameChars());
            if (inName >= 0)
            {
                invalid = path.Length - name.Length + inName;
            }
        }

        if (invalid >= 0)
        {
            var c = path[invalid];
            throw new InvalidDataException(
                $"Memory:Path has a character a file name cannot contain: '{c}' (U+{(int)c:X4}) at position {invalid} of [{path}]. " +
                $"Check for a stray quote or a copy-paste slip. It must be a file, {Example}.");
        }

        if (name.Length == 0 || Directory.Exists(path))
        {
            throw new InvalidDataException(
                $"Memory:Path must be a file, not a folder: [{path}]. Use a file inside it, {Example} (it may be missing or empty: " +
                "the first /confirm creates it).");
        }
    }

    /// <summary>The text that is embedded: what was seen and what it was. The fix is included: a later query may describe it.</summary>
    internal static string EmbeddingText(IncidentRecord record) =>
        $"{record.Service} {record.Category}. {record.RootCause} Fix: {record.Fix ?? "not recorded"}. Symptoms: {string.Join("; ", record.Symptoms)}";

    /// <summary>What the model reads for one incident.</summary>
    internal static string Describe(IncidentRecord record)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"[{record.Id}] {record.ConfirmedAt:yyyy-MM-dd} {record.Service} ({record.Category})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Root cause: {record.RootCause}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  What fixed it: {record.Fix ?? "not recorded"}");
        sb.Append(CultureInfo.InvariantCulture, $"  Symptoms seen: {string.Join("; ", record.Symptoms)}");
        return sb.ToString();
    }

    private static string Format(IList<TextSearchProvider.TextSearchResult> results) =>
        results.Count == 0
            ? "No similar past incidents found."
            : "Past incidents (hints from earlier confirmed incidents, not evidence about the current one):\n" +
              string.Join("\n", results.Select(r => r.Text));

    private static IncidentChunk ToChunk(IncidentRecord record) => new() { Key = record.Id, Text = EmbeddingText(record) };

    private static string DescribeHits(IReadOnlyList<IncidentHit> hits) =>
        hits.Count == 0
            ? "no hits"
            : string.Join(", ", hits.Select(h => string.Create(CultureInfo.InvariantCulture, $"{h.Record.Id} ({h.Score:0.00})")));

    [LoggerMessage(Level = LogLevel.Information, Message = "Incident memory search ({QueryChars} chars): {Hits}")]
    private static partial void LogSearch(ILogger logger, int queryChars, string hits);
}
