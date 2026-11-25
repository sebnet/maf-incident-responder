using System.Text.RegularExpressions;
using IncidentResponder.Agents;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Tests.Fakes;

/// <summary>
/// Embedding generator with no model: every word is hashed to one of the vector's dimensions, then the vector is
/// normalized. Texts that share words end up close, texts that share none end up far, deterministically.
/// Enough to test that the search plumbing returns the right section; it says nothing about real embedding quality.
/// </summary>
public sealed partial class HashingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Words();

    /// <summary>Every text that was embedded, in order (to assert what was sent to the "model").</summary>
    public List<string> Inputs { get; } = [];

    /// <summary>When true every call throws, like a model deployment that went away after the index was built.</summary>
    public bool Fail { get; set; }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (Fail)
        {
            throw new InvalidOperationException("embedding deployment not found");
        }

        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            Inputs.Add(value);
            result.Add(new Embedding<float>(Embed(value)));
        }

        return Task.FromResult(result);
    }

    private static float[] Embed(string text)
    {
        var vector = new float[RunbookChunk.EmbeddingDimensions];
        foreach (Match word in Words().Matches(text))
        {
            vector[(int)(Fnv1a(word.Value.ToLowerInvariant()) % (uint)vector.Length)] += 1f;
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return vector;
    }

    // string.GetHashCode is randomized per process; a test must be repeatable.
    private static uint Fnv1a(string s)
    {
        var hash = 2166136261;
        foreach (var c in s)
        {
            hash = (hash ^ c) * 16777619;
        }

        return hash;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
