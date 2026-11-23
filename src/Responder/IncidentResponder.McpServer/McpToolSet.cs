using IncidentResponder.Agents;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

namespace IncidentResponder.McpServer;

/// <summary>
/// The tools this server exposes: exactly the in-process <see cref="TelemetryTools.AsAITools"/>, wrapped for MCP.
/// Names, descriptions and parameter schemas come from the same AIFunctions the agent uses in-process, so they cannot
/// drift apart. Kept here (not inline in Program.cs) so the tests exercise the real wiring.
/// </summary>
public static class McpToolSet
{
    public static IReadOnlyList<McpServerTool> From(TelemetryTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return [.. tools.AsAITools().OfType<AIFunction>().Select(f => McpServerTool.Create(f))];
    }
}
