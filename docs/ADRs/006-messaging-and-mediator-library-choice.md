# ADR-006: Messaging & Mediator Library Choice

## Status
Accepted, implemented. Wolverine is the bus behind [ADR-0003](ADR-0003-outbox-inbox.md) and [ADR-0008](ADR-0008-rabbitmq-sem-kafka.md).

## Context
RetailFlow needs in-process command/query dispatch, a RabbitMQ transport, saga
orchestration and a transactional outbox/inbox. The usual pair for this in .NET is
MediatR + MassTransit, and both are now commercial:

- **MediatR** (14.x): requires a paid license key for production use
  (`MEDIATR_LICENSE_KEY`, registration at MediatR.io).
- **MassTransit** (9.x): *"MassTransit is a commercial product that must be
  licensed."* Only 8.x remains under the permissive open-source license, and it
  receives no further updates.

RetailFlow is meant as a lasting reference implementation built on free software, so
the core messaging story cannot rest on two commercial libraries, one of them
end-of-life on its last free version.

## Decision
Use **Wolverine** (MIT license, `WolverineFx.*` packages, actively maintained)
for all of it: in-process command/query dispatch, the RabbitMQ transport, saga
orchestration (when needed), and the transactional outbox/inbox
([ADR-0003](ADR-0003-outbox-inbox.md)).

Wolverine has **no `IRequestHandler<TRequest, TResponse>` interface to
implement**. A handler is a plain class Wolverine discovers by naming
convention - a class ending in `Handler` with a public `Handle`/`HandleAsync`
method:

```csharp
public static class CreateSaleHandler
{
    public static SaleDto Handle(CreateSaleCommand command, RetailFlowDbContext db)
    {
        // ...
    }
}
```

The modules therefore have **zero package dependency on Wolverine** - enforced by
`Modules_DoNotDependOnPersistenceOrMessagingDirectly` in
`tests/RetailFlow.ArchitectureTests/ModuleDependencyTests.cs`. Only
`RetailFlow.Platform` (the shared wiring, in `DependencyInjection.cs`) references it,
and each host decides which assemblies Wolverine scans.

The lightweight `ICommand`/`ICommand<TResponse>`/`IQuery<TResponse>`/`IIntegrationEvent`
marker interfaces in `RetailFlow.Contracts/Messages.cs` are purely
documentation/discoverability - Wolverine ignores them entirely.

## Consequences
- **Positive**: zero licensing risk, actively maintained, one dependency instead
  of two.
- **Positive**: modules are framework-agnostic for messaging, not just for
  persistence.
- **Positive**: transactional outbox/inbox and EF Core integration come from the
  same vendor/package family, rather than gluing MediatR + MassTransit + a
  hand-rolled outbox together.
- **Negative**: convention-based handler discovery is less explicit at the call
  site than an interface you can "go to definition" on - mitigated by the marker
  interfaces above and by keeping handler classes co-located and consistently
  named.
- **Negative**: smaller community/ecosystem than MediatR+MassTransit had at their
  peak, though Wolverine is the actively-developed successor built by much of the
  same team behind the earlier Jasper project and MassTransit's own alumni.
- **Neutral**: dev-time runtime code generation needs the
  `WolverineFx.RuntimeCompilation` package (core Wolverine no longer bundles a
  Roslyn compiler); production deployments should switch to pre-generated static
  code (`dotnet run -- codegen write` + `TypeLoadMode.Static`) to drop that
  dependency and the associated startup cost. Not done yet.

## Alternatives Considered
- **MediatR + MassTransit**: rejected - both commercial, and MassTransit's last
  free version (8.x) is a dead end.
- **Custom mediator + `MassTransit` pinned to 8.x**: ships something explicitly
  unmaintained on day one - a bad foundation for a reference project meant to last.
- **Custom mediator + `DotNetCore.CAP`** (MIT, purpose-built for the
  outbox+RabbitMQ+EF Core combination): a reasonable middle ground that would have
  kept a hand-rolled, DB-visible `OutboxMessage` table, but Saga orchestration
  would still need to be built by hand on top of it. Wolverine covers the same
  ground plus Saga support in one package.
- **Fully hand-rolled** (custom mediator + raw `RabbitMQ.Client` + hand-written
  outbox poller + hand-written saga orchestrator): maximum control and zero
  dependencies, but reimplements at-least-once delivery, idempotency, and
  poison-message handling from scratch — real distributed-systems correctness
  work that a mature library already gets right. Not worth it for this project's
  goals.
