using IncidentResponder.Agents;
using IncidentResponder.Tests.Fakes;

namespace IncidentResponder.Tests;

public sealed class RunbookSearchTests : IDisposable
{
    private const string LatencyRunbook = """
        # orders-api slow, no errors

        Owner: orders team.

        ## Signals

        - Alert: p95 latency above 1500 ms. Error rate flat.

        ## Mitigation

        - Roll back the latest deploy. Restart instances one at a time.
        """;

    private const string PoolRunbook = """
        # orders-api cannot get database connections

        ## Signals

        - Npgsql timeouts waiting for a connection. Pool usage at its maximum.

        ## Mitigation

        - Find the long transactions holding connections and terminate them.
        """;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "runbooks-" + Guid.NewGuid().ToString("N"));

    public RunbookSearchTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Split_makes_one_chunk_per_section_and_prefixes_each_with_the_runbook_title()
    {
        var chunks = RunbookParser.Split("orders-api-high-latency", LatencyRunbook);

        Assert.Equal(["Overview", "Signals", "Mitigation"], chunks.Select(c => c.Section));
        Assert.All(chunks, c => Assert.StartsWith("# orders-api slow, no errors\n## ", c.Text, StringComparison.Ordinal));
        Assert.All(chunks, c => Assert.Equal("orders-api-high-latency", c.RunbookName));
        Assert.Equal(chunks.Count, chunks.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public void Split_does_not_treat_a_hash_line_inside_a_code_block_as_a_heading()
    {
        const string markdown = """
            # Title

            ## How to confirm

            ```bash
            ## not a heading, a comment
            kubectl get pods
            ```
            """;

        var chunk = Assert.Single(RunbookParser.Split("r", markdown));

        Assert.Equal("How to confirm", chunk.Section);
        Assert.Contains("kubectl get pods", chunk.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Split_returns_nothing_for_a_file_without_content()
    {
        Assert.Empty(RunbookParser.Split("empty", "# Title only\n"));
    }

    [Fact]
    public async Task Search_returns_the_section_closest_to_the_query_and_ignores_the_readme()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-high-latency.md"), LatencyRunbook, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-postgres-pool.md"), PoolRunbook, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "README.md"), "# Runbooks\n\n## Index\n\nnpgsql npgsql npgsql", TestContext.Current.CancellationToken);
        var embeddings = new HashingEmbeddingGenerator();
        using var search = await RunbookSearch.LoadAsync(embeddings, _directory, TestContext.Current.CancellationToken);

        var hits = await search.SearchAsync("Npgsql timeouts, connection pool at maximum", 2, TestContext.Current.CancellationToken);

        Assert.Equal(2, hits.Count);
        Assert.Equal("orders-api-postgres-pool", hits[0].RunbookName);
        Assert.Equal("Signals", hits[0].Section);
        Assert.DoesNotContain(hits, h => h.RunbookName == "README");
        Assert.DoesNotContain(embeddings.Inputs, i => i.Contains("Index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpandToWholeRunbooks_adds_the_sections_the_search_did_not_match_and_keeps_the_scores_of_the_ones_it_did()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-high-latency.md"), LatencyRunbook, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-postgres-pool.md"), PoolRunbook, TestContext.Current.CancellationToken);
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken);
        var matched = new RunbookHit("orders-api-postgres-pool", "Signals", "text", 0.9);

        var whole = search.ExpandToWholeRunbooks([matched]);

        Assert.Equal(["Signals", "Mitigation"], whole.Select(h => h.Section));
        Assert.All(whole, h => Assert.Equal("orders-api-postgres-pool", h.RunbookName));
        Assert.Equal(0.9, whole.Single(h => h.Section == "Signals").Score);
        Assert.Null(whole.Single(h => h.Section == "Mitigation").Score);
    }

    [Fact]
    public async Task ExpandToWholeRunbooks_lists_each_runbook_once_in_the_order_of_its_best_hit()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-high-latency.md"), LatencyRunbook, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-postgres-pool.md"), PoolRunbook, TestContext.Current.CancellationToken);
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken);

        var whole = search.ExpandToWholeRunbooks(
        [
            new("orders-api-high-latency", "Signals", "t", 0.9),
            new("orders-api-postgres-pool", "Signals", "t", 0.8),
            new("orders-api-high-latency", "Mitigation", "t", 0.7),
        ]);

        Assert.Equal(["orders-api-high-latency", "orders-api-postgres-pool"], whole.Select(h => h.RunbookName).Distinct());
        Assert.Equal(5, whole.Count); // latency: Overview, Signals, Mitigation; pool: Signals, Mitigation
        Assert.Empty(search.ExpandToWholeRunbooks([]));
    }

    [Fact]
    public async Task Search_with_a_blank_query_returns_nothing_without_calling_the_embedding_model()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "r.md"), LatencyRunbook, TestContext.Current.CancellationToken);
        var embeddings = new HashingEmbeddingGenerator();
        using var search = await RunbookSearch.LoadAsync(embeddings, _directory, TestContext.Current.CancellationToken);
        var callsAfterIndexing = embeddings.Inputs.Count;

        var hits = await search.SearchAsync("   ", 3, TestContext.Current.CancellationToken);

        Assert.Empty(hits);
        Assert.Equal(callsAfterIndexing, embeddings.Inputs.Count);
    }

    [Fact]
    public async Task Load_fails_loudly_when_the_directory_has_no_runbooks()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "README.md"), "# Runbooks\n\n## Index\n\nnothing here", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Load_fails_loudly_when_the_directory_does_not_exist()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), Path.Combine(_directory, "missing"), TestContext.Current.CancellationToken));
    }
}
