# Architecture

Faultline is split by trust. Anything the agent can touch or influence is on one side; anything that decides whether the agent succeeded is on the other side and never shares code paths with the first.

```mermaid
flowchart TB
    subgraph Untrusted["Influenced by the agent"]
        AG[Agent under test<br/>Python runtime or any MCP client]
        SB[Faultline.Sandbox<br/>ASP.NET Core<br/>ERP · portal · mail · docs · approvals · human]
        FI[Fault injection<br/>middleware + data faults]
    end
    subgraph Trusted["Decides the outcome"]
        WG[Faultline.World<br/>deterministic world + scenario definitions]
        OR[Reference oracle<br/>expected state]
        VE[Faultline.Verifier<br/>state reader · diff · claim check]
    end
    subgraph Control["Orchestration"]
        RU[Faultline.Runner<br/>API + CLI + run queue]
        DA[Dashboard<br/>React + TS]
    end
    PG[(PostgreSQL<br/>control DB + one DB per run)]

    RU -->|1 create run, clone template DB| PG
    RU -->|2 start agent with MCP URL + run token| AG
    AG -->|3 tool calls over MCP| SB
    FI -.-> SB
    SB -->|writes + audit triggers| PG
    SB -->|tool-call trace| PG
    AG -->|LLM spans, final report| RU
    RU -->|4 freeze run, verify| VE
    WG --> OR --> VE
    VE -->|read-only role| PG
    VE -->|outcome + per-record findings| PG
    DA --> RU
```

## Components

| Component | Language | Responsibility |
|---|---|---|
| `Faultline.World` | C# | Deterministic world generation from a seed (suppliers, products, prices, purchase orders, emails, documents, files), scenario definitions and fault plans. Pure code, no I/O except writing the generated world into a template database. |
| `Faultline.Sandbox` | C# | The simulated company. Business modules (ERP, supplier portal, mail, documents, approvals, simulated human) behind an MCP server and, from phase 6, a browser UI. Fault injection is middleware here. Multi-tenant: the run token selects the run's database. |
| `Faultline.Verifier` | C# | Reference oracle (expected state from the scenario definition), a read-only reader of the run database and its audit log, the diff engine, claim checking and outcome classification. It references `World` and never references `Sandbox`; an architecture test enforces this. |
| `Faultline.Runner` | C# | Control plane. Today: the `faultline` CLI and run provisioning (bootstrap, templates, per-run clones, leases, capacity limit, sweeper). From phase 5: run queue, agent process launch, budgets (steps, time, cost), campaigns, statistics, reports, and an HTTP API for the dashboard. |
| `agents/` | Python | Agent runtime: the tool-use loop, model provider adapters, the baseline and hardened agents, trace reporting. |
| `dashboard/` | TypeScript | Runs and campaigns, agent comparisons, the claim-versus-reality view, execution timeline and replay. |

## Run lifecycle

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Provisioning: runner picks run (SKIP LOCKED)
    Provisioning --> Running: DB cloned, tenant open, agent started
    Running --> Interrupted: fault plan kills the agent process
    Interrupted --> Running: agent restarted on the same run
    Running --> Finalizing: report submitted, budget exhausted or agent exited
    Finalizing --> Verified: tenant frozen, verifier done
    Provisioning --> HarnessError
    Running --> HarnessError: sandbox or runner failure
    Finalizing --> HarnessError
    Verified --> [*]
    HarnessError --> [*]
```

- **Provisioning.** The world for a `(scenario, seed)` pair is generated once into a template database. Each run gets its own database with `CREATE DATABASE ... TEMPLATE`, which is a file-level copy and much faster than re-inserting the data. See [ADR-0004](adr/0004-database-per-run.md).
- **Freezing.** When the agent submits its report, the sandbox first closes the run's *gate*: a one-row table that every write transaction locks in shared mode and checks. Closing it waits for writes in flight and makes every later write fail, so no business change can commit after the report, even one sent in parallel with it. Only then is the report stored and the run marked `frozen`.
- **Harness errors** (a sandbox crash, a provisioning failure, a provider outage that the runner detects as such) are recorded but are excluded from agent statistics and reported separately. Counting our own failures against the agent would make every number untrustworthy.

## Data

One Postgres server, two kinds of databases:

- **Control database** `faultline`: runs, campaigns, scenario versions, agent versions, trace events, verifier findings, costs.
- **Run databases** `run_<id>`: one per run, with a schema per business system (`erp`, `portal`, `mail`, `docs`, `approvals`, `human`) plus `audit`. Every business table has an `AFTER INSERT OR UPDATE OR DELETE` trigger that writes the old row, new row, transaction id and statement timestamp to `audit.log`. The triggers live in the database, not in application code, so a bug in the sandbox cannot skip them. See [ADR-0005](adr/0005-independent-verification.md).

Run databases are dropped after a retention period; the verifier's findings and a compressed audit log are kept in the control database so that old runs can still be replayed.

Access is split across three roles: the owner, the sandbox and the verifier. The sandbox can only do what a back-office user could do; it cannot touch the audit log or anything that decides the outcome ([ADR-0011](adr/0011-database-permission-model.md)). Leases are measured with the database clock only, and every installation uses its own database-name prefix ([ADR-0012](adr/0012-leases-and-database-names.md)).

## Tracing

Two independent traces are recorded for every run:

1. **Server-side tool trace**, written by the sandbox: every MCP call, its arguments, result, latency and any fault injected into it. The agent cannot influence or omit it.
2. **Agent-side trace**, sent by the agent runtime: LLM calls (model, tokens, cost, latency), reasoning text where the provider returns it, and the agent's own checkpoints.

Both use OpenTelemetry GenAI semantic convention names for their fields so that they can be exported to any OTel backend later ([ADR-0009](adr/0009-tracing.md)). Replay in the dashboard combines the two traces with the audit log: for every step you see what the agent thought, what it called, what fault hit, and how the business state changed.

## Repository layout

```
src/
  Faultline.World/          world generator, scenarios (fault plans from phase 3)
  Faultline.Sandbox/        simulated company, MCP server (fault middleware from phase 3)
  Faultline.Verifier/       oracle, state reader, diff, outcome classification (phase 2)
  Faultline.Runner/         CLI and provisioning; run queue, campaigns, statistics, API (phase 5)
tests/                      unit and integration tests (Testcontainers)
scripts/                    demo.sh: the end-to-end demo, also run by CI
agents/                     Python agent runtime, providers, baseline + hardened agents
dashboard/                  React + TypeScript + Vite
deploy/                     docker-compose.yml, Dockerfiles
docs/                       this documentation and the ADRs
```
