using System.ClientModel.Primitives;
using Azure.AI.Projects;
using Azure.Identity;
using Microsoft.Extensions.AI;
using OpenAI;

// The Responses API is marked experimental in the OpenAI SDK. Same suppression as the MAF sample this follows.
#pragma warning disable OPENAI001

namespace IncidentResponder.Agents;

/// <summary>
/// The ONLY place that knows which model provider is used. Everything else depends on IChatClient,
/// so tests can swap in a fake and a later phase can swap providers. See docs/adr/0003.
/// </summary>
public static class ChatClientFactory
{
    /// <summary>
    /// Foundry project → OpenAI Responses API → IChatClient.
    /// Same chain as agent-framework/dotnet/samples/02-agents/Harness/Harness_Step01_Research.
    /// Auth: DefaultAzureCredential (run `az login` first). Fine for a dev box; not for production.
    /// </summary>
    public static IChatClient CreateFoundry(Uri projectEndpoint, string deploymentName) =>
        new AIProjectClient(projectEndpoint, new DefaultAzureCredential())
            .GetProjectOpenAIClient()
            .GetResponsesClient()
            .AsIChatClient(deploymentName);

    /// <summary>
    /// Embedding model for the runbook search. Embeddings are served from the resource's Azure OpenAI endpoint
    /// (https://&lt;resource&gt;.openai.azure.com/openai/v1), not from the project route: the MAF sample
    /// AgentWithRAG_Step01_BasicTextRAG says the project route returns 404 for embeddings on some Foundry projects.
    /// The resource name is the first label of the project endpoint's host. Same auth caveat as above.
    /// </summary>
    public static IEmbeddingGenerator<string, Embedding<float>> CreateFoundryEmbeddings(Uri projectEndpoint, string deploymentName)
    {
        ArgumentNullException.ThrowIfNull(projectEndpoint);
        var resourceName = projectEndpoint.Host.Split('.')[0];
        OpenAIClient client = new(
            new BearerTokenPolicy(new DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default"),
            new OpenAIClientOptions { Endpoint = new Uri($"https://{resourceName}.openai.azure.com/openai/v1") });
        return client.GetEmbeddingClient(deploymentName).AsIEmbeddingGenerator();
    }
}
