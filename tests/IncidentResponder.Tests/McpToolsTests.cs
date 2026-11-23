using System.IO.Pipes;
using System.Text.Json.Nodes;
using IncidentResponder.Agents;
using IncidentResponder.McpServer;
using IncidentResponder.Tests.Fakes;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SdkMcpServer = ModelContextProtocol.Server.McpServer; // our namespace IncidentResponder.McpServer hides the type name

namespace IncidentResponder.Tests;

/// <summary>
/// The telemetry tools over MCP. A real MCP server and a real MCP client run in this process, connected by pipes
/// (no child process), so the tests check the same wiring the server project uses (McpToolSet).
/// </summary>
public sealed class McpToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class InProcessMcp(McpClient client, SdkMcpServer server, IDisposable[] streams) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await server.DisposeAsync();
            foreach (var s in streams)
            {
                s.Dispose();
            }
        }
    }

    private static async Task<InProcessMcp> StartAsync(TelemetryTools tools)
    {
        var toServer = new AnonymousPipeServerStream(PipeDirection.Out);   // the client writes here...
        var serverIn = new AnonymousPipeClientStream(PipeDirection.In, toServer.ClientSafePipeHandle); // ...the server reads here
        var fromServer = new AnonymousPipeServerStream(PipeDirection.Out); // the server writes here...
        var clientIn = new AnonymousPipeClientStream(PipeDirection.In, fromServer.ClientSafePipeHandle); // ...the client reads here

        var options = new McpServerOptions { ToolCollection = new McpServerPrimitiveCollection<McpServerTool>() };
        foreach (var tool in McpToolSet.From(tools))
        {
            options.ToolCollection.Add(tool);
        }

        var server = SdkMcpServer.Create(new StreamServerTransport(serverIn, fromServer, "test"), options);
        _ = server.RunAsync(Ct);
        var client = await McpClient.CreateAsync(new StreamClientTransport(toServer, clientIn), cancellationToken: Ct);
        return new InProcessMcp(client, server, [toServer, serverIn, fromServer, clientIn]);
    }

    [Fact]
    public async Task Lists_the_same_tools_the_agent_has_in_process()
    {
        // Same names, descriptions and parameter schemas: what the model reads must not depend on where a tool runs.
        var tools = new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System);
        await using var mcp = await StartAsync(tools);

        var listed = await mcp.Client.ListToolsAsync(cancellationToken: Ct);

        var local = tools.AsAITools().OfType<AIFunction>().ToList();
        Assert.Equal(local.Select(f => f.Name).Order(), listed.Select(t => t.Name).Order());
        foreach (var function in local)
        {
            var remote = listed.Single(t => t.Name == function.Name);
            Assert.Equal(function.Description, remote.Description);
            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(function.JsonSchema.GetRawText()), JsonNode.Parse(remote.JsonSchema.GetRawText())),
                $"Parameter schema of {function.Name} differs.\nin-process: {function.JsonSchema.GetRawText()}\nover MCP:   {remote.JsonSchema.GetRawText()}");
        }
    }

    [Fact]
    public async Task A_call_over_mcp_reaches_the_telemetry_query_with_the_arguments_the_client_sent()
    {
        var telemetry = new StubTelemetryQuery();
        await using var mcp = await StartAsync(new TelemetryTools(telemetry, TimeProvider.System));

        var result = await mcp.Client.CallToolAsync(
            TelemetryTools.GetErrorLogsName,
            new Dictionary<string, object?> { ["service"] = "catalog-api", ["minutes"] = 30 },
            cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        var query = Assert.Single(telemetry.LogQueries);
        Assert.Equal("catalog-api", query.Service);
        Assert.Equal(TimeSpan.FromMinutes(30), query.Window.To - query.Window.From);
        Assert.Contains("catalog-api", result.Content.OfType<TextContentBlock>().Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tool_that_fails_is_reported_as_an_error_and_never_as_a_normal_result()
    {
        // Unknown metric: the tool throws. Over MCP that must arrive flagged as an error. (What the model gets to read
        // is generic on both paths, "Function failed" in-process and "An error occurred invoking ..." over MCP:
        // the hint inside the exception message does not reach it. Not changed here.)
        var telemetry = new StubTelemetryQuery();
        await using var mcp = await StartAsync(new TelemetryTools(telemetry, TimeProvider.System));

        var result = await mcp.Client.CallToolAsync(
            TelemetryTools.GetMetricName,
            new Dictionary<string, object?> { ["service"] = "orders-api", ["metric"] = "cpu" },
            cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Empty(telemetry.MetricQueries); // rejected before any query was made
    }
}
