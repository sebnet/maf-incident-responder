# Human in the loop (`RequestPort`) — notes

- Phase: 3
- Samples studied: `../agent-framework/dotnet/samples/03-workflows/HumanInTheLoop/HumanInTheLoopBasic`,
  `03-workflows/SharedStates`
- MAF version: 1.28.0

## The problem it solves

The remediation step changes a running system, so a person must decide before it runs. Without a framework feature, the
node that proposes would have to read from the console itself (`Console.ReadLine()`), which ties the workflow to one
kind of client, can't be tested without faking the console, and can't survive a restart (checkpoints) or move to a web UI
(Phase 4). `RequestPort` makes the question an event and the answer a message, so the workflow doesn't know who answers.

## How it works

A `RequestPort` is a node with no logic. A message reaching it becomes a `RequestInfoEvent`; the caller answers with
`SendResponseAsync`, and the answer leaves the port along its outgoing edges like any executor's output.

```csharp
// InvestigationWorkflow.Build
var approvalPort = RequestPort.Create<RemediationProposal, ApprovalDecision>(ApprovalPortId);
builder.AddEdge(aggregate, propose).AddEdge(propose, approvalPort).AddEdge(approvalPort, gate).AddEdge(gate, execute)
       .WithOutputFrom(aggregate, propose, gate, execute);

// InvestigationWorkflow.DriveAsync: the caller side
case RequestInfoEvent { Request: var request } when request.TryGetDataAs<RemediationProposal>(out var proposal):
    var decision = await approve(proposal, cancellationToken);
    await run.SendResponseAsync(request.CreateResponse(decision));
```

The graph tail is `propose -> port -> gate -> execute`. Each node ends in a `RemediationOutcome`: `NoActionProposed`,
`Rejected`, `Expired`, `Drifted`, `Executed` or `Failed`. Only `Executed` means the system changed.

An approval is for the situation the human saw, not blanket permission. So after the answer arrives, `RemediationGate`
(plain code, no model) checks in this order: the answer (reject stops; modify swaps in another allowed action), then
whether the proposal is still fresh (`ExpiresAt`, only a clock), then whether every precondition still holds (the probe
re-reads the system). The two time-related checks catch different things: expiry catches staleness nobody can see (a
long wait, a resume from a checkpoint); the precondition recheck catches a concrete change inside the window.

The port's answer carries only the decision, so `propose` stores the proposal in shared state
(`QueueStateUpdateAsync`) and `gate` reads it back (`ReadStateAsync`).

## When NOT to use it

- When the check can be a rule. An allowed-actions list, a root-cause-service match, an expiry: those are code
  (`RemediationValidator`, `RemediationGate`), not a question to a person.
- For a single tool call inside one agent run. That is tool-level approval (`ApprovalRequiredAIFunction`), a different
  mechanism: it guards one call, a port guards a step of the process. The plan uses both for the mutating tools.
- When nobody can answer in time. A port waits; without an expiry an old proposal would still be approvable.

## Gotchas

- **The answer doesn't carry the question.** The port outputs only the response type, so anything the next node needs
  from the proposal has to come from shared state (or be echoed by the caller).
- **A fan-in node can send from its finished-hook.** `AggregateExecutor` yields its `Diagnosis` as output and also sends
  it onward; pinned in `FanInBarrierTests`. With no edge leaving the node the message goes nowhere, so the same node
  serves the graph with and without the remediation tail.
- **The human's answer is just another input.** A Modify can only name an allowed action, the target can't change, and
  the risk text after a Modify comes from code (`RemediationCatalog`), so the record describes what ran and not what the
  model wrote for the original action. With `RestartService` as the only action there is nothing to swap to yet, so that
  path has no test (marked `TODO(F3)` in `RemediationGate`).
- **A precondition must be a symptom, not the lab's state.** My first signal was called `fault-active`. A probe can't read
  that without calling the lab's control endpoint (the answer key), and the name leaks the injection's vocabulary. The
  signal is now `error-rate-above-5pct`, a thresholded `true`/`false`: a raw rate changes every second and can't be
  compared as text.
- **Unreadable is not fine.** If the probe can't read a precondition (null, or it throws), the gate counts it as drift.
- **A record compares its list by reference.** Two `RemediationProposal`s with identical values are not `Equal` because
  `Preconditions` is an `IReadOnlyList`. The tests share one instance.
- **The safety tests can fail.** The tests assert that the executor was never called after a rejection, an
  expiry or a drift. I checked that they can fail: with the expiry check disabled, 3 tests went red.
- **Not measured yet:** what the workflow does when the response is never sent (the runner always answers), and what
  happens to a pending request when the process is killed. Both belong to the checkpoints task.

## Numbers (if any)

None yet: the remediation step has no eval, and the lab has no real probe or executor. Remediation tokens are not counted
by the workflow yet; the eval runner will need them.
