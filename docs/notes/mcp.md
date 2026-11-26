# MCP (tools behind a server) — notes

- Phase: 2
- Samples studied: `../agent-framework/dotnet/samples/02-agents/ModelContextProtocol/Agent_MCP_Server` (an agent that
  consumes an MCP server). Listed in `PLAN.md` but **not read**: `Agent_Step07_AsMcpTool` (an agent exposed *as* a tool)
  and `Agent_MCP_PerRun_AuthHeaders`. Also in the clone, not read: `Agent_MCP_Server_Auth`.
- MAF version: 1.28.0. MCP C# SDK: `ModelContextProtocol` 2.2.0 (the version the MAF clone pins; nuget has 2.4.0)

## The problem it solves

The telemetry tools lived inside the agent's process. Any other client that wanted them (another agent, an editor, a
second program) would have to copy the code or reference the project. MCP (Model Context Protocol) puts the tools
behind a small standard protocol: a client asks "which tools do you have?", gets names, descriptions and parameter
schemas, and calls them. One server then serves every client that speaks MCP, whatever language it is written in.

## How it works

```
agent / CLI / eval runner / OpenCode  ──(client: McpClient, stdio)──►  IncidentResponder.McpServer  ──► Loki / Prometheus / Tempo
   ListToolsAsync() → AITool[]                                           tools/list, tools/call
```

- **Server** (`IncidentResponder.McpServer`, about 40 lines in `Program.cs`): a host with
  `AddMcpServer(...).WithStdioServerTransport().WithTools(McpToolSet.From(tools))`.
- **`McpToolSet.From`** wraps the same `AIFunction`s the agent has in-process (`TelemetryTools.AsAITools()`) with
  `McpServerTool.Create(f)`. Names, descriptions and parameter schemas are the same objects, so they cannot drift apart: what
  the model reads does not depend on where a tool runs. It lives in its own class so the tests exercise the real wiring.
- **Client side** is what the MAF sample shows: `McpClient.CreateAsync(new StdioClientTransport(...))`, `ListToolsAsync()`,
  then `tools: [.. mcpTools.Cast<AITool>()]` on the agent. The agent does not know a tool is remote. `OnCallAssistant.Create`
  takes `IList<AITool>`, so the in-process and the MCP agent are the same code.
- **Stdio transport:** the client starts the server as a child process and talks over stdin and stdout. Nothing is
  exposed on a network.
- **Settings** come from environment variables or the command line (`Lgtm__Loki` or `--Lgtm:Loki`). `--NotBefore <ISO time>`
  puts a floor under every look-back window: the eval runner starts **one server per run** with that run's time, so a run
  never sees the previous run's telemetry.

Who uses it today: the CLI (`Mcp:ServerPath`), the eval runner (`Evals:McpServerPath`), and OpenCode (`opencode.json`,
where the tools show up as the `incident-responder` server). All start it as `dotnet <path to the dll>`.

## When NOT to use it

- **When only one agent uses the tools.** In-process is simpler, faster and easier to debug. The per-run server in the eval
  takes about a second to start (a comment in `DiagnosisRun`; not measured here), and a tool error has one more hop to cross.
  This repo keeps in-process as the default.
- **When the tools change who they act as.** Over stdio the server runs with the caller's rights and environment. There is
  no identity on the connection.
- **For tools that change the system.** Read-only tools can be shared freely. A tool that restarts something needs approval
  (principle 4), and that is better decided where the workflow is, not in a shared server.

## Gotchas

- **Stdout belongs to the protocol.** Anything else written there corrupts the stream. Logs go to stderr
  (`LogToStandardErrorThreshold = Trace`). That is also why clients run `dotnet <dll>` and not `dotnet run`: build output
  goes to stdout.
- **Close stdin and the server stops before it answers.** A quick manual test that pipes three requests and ends the input
  shows nothing on stdout, although the stderr log says every request was handled. Keep stdin open and read the answers.
- **A running server locks its own `bin/`.** OpenCode started `dotnet run --project ...McpServer`, and from then on every
  solution build failed to copy DLLs ("file locked by IncidentResponder.McpServer"). Fix: run a build copy outside the build
  output, `dotnet build src/Responder/IncidentResponder.McpServer -o artifacts/mcp-server`, and point `opencode.json` at
  that dll. The cost: rebuild the copy and restart the server after changing the tools.
- **Each client reads its own config file.** `.mcp.json` is Claude Code's format. OpenCode ignores it and reads the `mcp` section of
  `opencode.json` (`"type": "local"`, `command` as an array, `environment`). The server was "not connecting" because it was
  never registered there.
- **Relative paths** in a client config resolve from the client's working directory, not from the config file.
- **Our namespace hides an SDK type.** `IncidentResponder.McpServer` makes `McpServer` mean our namespace, so the tests
  alias the SDK type (`using SdkMcpServer = ModelContextProtocol.Server.McpServer`).
- **A failing tool must not look like a result.** A test checks that an error comes back as an MCP error and never as a
  normal answer.

## Tests

`McpToolsTests` run a real MCP server and a real client in one process, connected by pipes (no child process):
the same tools as in-process, a call reaches the telemetry query with the client's arguments, and a failing tool is an error.
The whole CLI path (starting the child process) is not covered by an automated test.

## Not built: using it beyond the lab

Stdio has no authentication: the only trust is that you started the process yourself. A remote server would need the HTTP
transport, bearer-token validation (JWT) and a role check, and the client would send a token on every request. I sketched it
in conversation and **did not build or verify any of it**: check the SDK's current HTTP and auth APIs and the clone's
`Agent_MCP_Server_Auth` and `Agent_MCP_PerRun_AuthHeaders` samples before writing code. The risks worth a line in the blog:
real logs can hold personal data that would then go to the model provider (redact in the telemetry layer, not in the
prompt), and log text can contain instructions aimed at the model, which is one more reason for tools to stay read-only.

## Numbers

None. No eval has been run over MCP: the Phase 2 comparison used in-process tools.
