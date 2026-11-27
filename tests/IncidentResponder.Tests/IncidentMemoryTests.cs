using System.Text.Json;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Tests;

/// <summary>Incident memory: building a record from a diagnosis, and the JSON file plus vector index that keep it.</summary>
public sealed class IncidentMemoryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 14, 32, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "memory-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "nested", "incidents.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IncidentRecord Pool(string id = "inc-1") => new(
        id, Now, "orders-api", RootCauseCategory.DatabaseConnectivity,
        "The Npgsql connection pool is exhausted by a background export job.",
        "Stopped the export job; the pool recovered in seconds.",
        ["logs:orders-api: NpgsqlException the connection pool has been exhausted"], ["get_error_logs(service=orders-api): ..."]);

    private static IncidentRecord Catalog(string id = "inc-2") => new(
        id, Now, "catalog-api", RootCauseCategory.ApplicationError,
        "catalog-api throws InvalidOperationException reading item prices: value NaN.",
        "Rolled back the catalog import.",
        ["logs:catalog-api: InvalidOperationException price NaN"], []);

    // ---------- Building a record ----------

    [Fact]
    public void A_record_keeps_what_the_tools_returned_apart_from_what_the_model_said()
    {
        var diagnosis = new Diagnosis("orders-api", RootCauseCategory.DatabaseConnectivity, "pool exhausted", 0.9,
            [new Evidence("logs:orders-api", "NpgsqlException pool exhausted")], ["Look at background jobs"]);
        var toolResult = JsonSerializer.SerializeToElement(new { groups = new[] { new { message = "pool exhausted", count = 42 } } });
        ChatMessage[] messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "get_error_logs", new Dictionary<string, object?> { ["service"] = "orders-api", ["minutes"] = 15 })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", toolResult)]),
            new(ChatRole.Assistant, "answer"),
        ];

        var record = IncidentRecords.From(diagnosis, messages, "  stopped the export job  ", new FixedTimeProvider(Now));

        Assert.Equal(["logs:orders-api: NpgsqlException pool exhausted"], record.Symptoms);                // the model's words
        Assert.Equal(["get_error_logs(service=orders-api, minutes=15): {\"groups\":[{\"message\":\"pool exhausted\",\"count\":42}]}"], record.Signals); // the tool's
        Assert.Equal("stopped the export job", record.Fix);
        Assert.Matches(@"^inc-20261125-1432-[0-9a-f]{4}$", record.Id);
        Assert.Equal(Now, record.ConfirmedAt);
    }

    [Fact]
    public void A_blank_fix_means_not_recorded_and_long_results_are_shortened()
    {
        var diagnosis = new Diagnosis("orders-api", RootCauseCategory.Latency, "slow", 0.5, [], []);
        ChatMessage[] messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "get_trace", new Dictionary<string, object?> { ["traceId"] = "abc" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', IncidentRecords.MaxSignalChars + 500))]),
        ];

        var record = IncidentRecords.From(diagnosis, messages, "   ", new FixedTimeProvider(Now));

        Assert.Null(record.Fix);
        var signal = Assert.Single(record.Signals);
        Assert.EndsWith("...", signal, StringComparison.Ordinal);
        Assert.True(signal.Length < IncidentRecords.MaxSignalChars + 100);
    }

    [Fact]
    public void A_tool_call_without_a_result_is_still_listed_and_says_so()
    {
        var diagnosis = new Diagnosis("orders-api", RootCauseCategory.Unknown, "?", 0.1, [], []);
        ChatMessage[] messages = [new(ChatRole.Assistant, [new FunctionCallContent("c9", "get_metric", new Dictionary<string, object?> { ["metric"] = "error_rate" })])];

        Assert.Equal(["get_metric(metric=error_rate): (no result)"], IncidentRecords.From(diagnosis, messages, null, new FixedTimeProvider(Now)).Signals);
    }

    // ---------- The file ----------

    [Fact]
    public async Task A_file_that_does_not_exist_yet_is_an_empty_memory_and_nothing_is_written_by_loading()
    {
        using var memory = await IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), FilePath, Ct);

        Assert.Empty(memory.Records);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task A_confirmed_incident_survives_a_restart_and_leaves_no_temporary_file()
    {
        var embeddings = new HashingEmbeddingGenerator();
        using (var first = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct))
        {
            await first.AddAsync(Pool(), Ct);
        }

        using var second = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct); // a new process, in effect

        var record = Assert.Single(second.Records);
        // Field by field: a record compares its lists by reference, so the reloaded record is never equal to the original.
        var original = Pool();
        Assert.Equal(original.Id, record.Id);
        Assert.Equal(original.ConfirmedAt, record.ConfirmedAt);
        Assert.Equal(original.RootCause, record.RootCause);
        Assert.Equal(original.Fix, record.Fix);
        Assert.Equal(original.Symptoms, record.Symptoms);
        Assert.Equal(original.Signals, record.Signals);
        Assert.Equal(RootCauseCategory.DatabaseConnectivity, record.Category);
        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.Contains("\"category\": \"DatabaseConnectivity\"", await File.ReadAllTextAsync(FilePath, Ct), StringComparison.Ordinal); // readable by a person
    }

    [Fact]
    public async Task A_file_that_exists_but_is_not_valid_is_an_error_and_is_left_alone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        await File.WriteAllTextAsync(FilePath, "{ this is not a list", Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), FilePath, Ct));

        Assert.Equal("{ this is not a list", await File.ReadAllTextAsync(FilePath, Ct)); // not replaced by an empty memory
    }

    // ---------- A path that cannot work is refused at start-up, not at the first save ----------

    [Fact]
    public async Task A_path_that_is_an_existing_folder_is_refused_with_a_message_that_says_to_use_a_file()
    {
        // What happened: Memory:Path pointed at ...\docs\memory, a folder. The first save failed, after a whole diagnosis.
        Directory.CreateDirectory(Path.Combine(_directory, "memory"));

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), Path.Combine(_directory, "memory"), Ct));

        Assert.Contains("must be a file", ex.Message, StringComparison.Ordinal);
        Assert.Contains("incidents.json", ex.Message, StringComparison.Ordinal); // the example
    }

    [Fact]
    public async Task A_path_that_ends_with_a_separator_has_no_file_name_and_is_refused()
    {
        await Assert.ThrowsAsync<InvalidDataException>(
            () => IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), _directory + Path.DirectorySeparatorChar, Ct));
    }

    [Fact]
    public async Task A_path_with_an_invalid_character_names_the_character_and_where_it_is()
    {
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), Path.Combine(_directory, "inc\0.json"), Ct));

        Assert.Contains("U+0000", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stray_quote_at_the_end_of_the_path_is_found_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A double quote is only invalid in a file name on Windows.");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), Path.Combine(_directory, "memory.tmp\""), Ct));

        Assert.Contains("stray quote", ex.Message, StringComparison.Ordinal);
        Assert.Contains("U+0022", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    public async Task An_empty_file_made_by_hand_is_an_empty_memory_and_the_first_save_makes_it_valid(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        await File.WriteAllTextAsync(FilePath, content, Ct);
        var embeddings = new HashingEmbeddingGenerator();

        using (var memory = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct))
        {
            Assert.Empty(memory.Records);
            await memory.AddAsync(Pool(), Ct);
        }

        using var reloaded = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct);
        Assert.Equal("inc-1", Assert.Single(reloaded.Records).Id);
    }

    [Fact]
    public async Task The_same_id_twice_is_refused()
    {
        using var memory = await IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), FilePath, Ct);
        await memory.AddAsync(Pool("inc-1"), Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => memory.AddAsync(Catalog("inc-1"), Ct));

        Assert.Single(memory.Records);
    }

    [Fact]
    public async Task A_failing_embedding_call_stores_nothing()
    {
        var embeddings = new HashingEmbeddingGenerator();
        using var memory = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct);
        embeddings.Fail = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => memory.AddAsync(Pool(), Ct));

        Assert.Empty(memory.Records);
        Assert.False(File.Exists(FilePath));
    }

    // ---------- The search ----------

    [Fact]
    public async Task A_search_by_symptoms_finds_the_matching_incident_first()
    {
        using var memory = await IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), FilePath, Ct);
        await memory.AddAsync(Catalog(), Ct);
        await memory.AddAsync(Pool(), Ct);

        var hits = await memory.SearchAsync("NpgsqlException connection pool exhausted", 2, Ct);

        Assert.Equal(["inc-1", "inc-2"], hits.Select(h => h.Record.Id));
    }

    [Fact]
    public async Task An_empty_memory_or_a_blank_query_returns_nothing_without_calling_the_embedding_model()
    {
        var embeddings = new HashingEmbeddingGenerator();
        using var memory = await IncidentMemory.LoadAsync(embeddings, FilePath, Ct);

        Assert.Empty(await memory.SearchAsync("pool exhausted", 3, Ct));
        await memory.AddAsync(Pool(), Ct);
        var callsAfterAdd = embeddings.Inputs.Count;
        Assert.Empty(await memory.SearchAsync("   ", 3, Ct));

        Assert.Equal(callsAfterAdd, embeddings.Inputs.Count);
    }
}
