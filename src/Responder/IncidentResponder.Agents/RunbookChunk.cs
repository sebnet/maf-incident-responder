using Microsoft.Extensions.VectorData;

namespace IncidentResponder.Agents;

/// <summary>
/// One section of a runbook, as stored in the vector store. The attributes are the schema: which property is the key,
/// which are plain data, and which text gets embedded (<see cref="Embedding"/>).
/// Same shape as DocumentationChunk in agent-framework/dotnet/samples/02-agents/AgentWithRAG/AgentWithRAG_Step02_CustomVectorStoreRAG.
/// </summary>
public sealed class RunbookChunk
{
    /// <summary>
    /// Output size of text-embedding-3-small. The store needs it up front, so changing the embedding model to one with
    /// another size (e.g. text-embedding-3-large has 3072) means changing this number.
    /// </summary>
    public const int EmbeddingDimensions = 1536;

    [VectorStoreKey]
    public string Key { get; set; } = string.Empty;

    /// <summary>File name without extension, e.g. "orders-api-high-latency". This is what the model cites.</summary>
    [VectorStoreData]
    public string RunbookName { get; set; } = string.Empty;

    /// <summary>The "##" heading the chunk came from, e.g. "Mitigation".</summary>
    [VectorStoreData]
    public string Section { get; set; } = string.Empty;

    /// <summary>Runbook title + section heading + body: a chunk read alone still says which runbook it belongs to.</summary>
    [VectorStoreData]
    public string Text { get; set; } = string.Empty;

    /// <summary>The store calls the embedding generator on this text, on upsert and on search.</summary>
    [VectorStoreVector(EmbeddingDimensions)]
    public string Embedding => Text;
}
