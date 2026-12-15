# Faultline

**Chaos engineering and evaluation for AI agents that do real business work.**

Faultline runs an AI agent inside a small simulated company (an ERP, a supplier portal, an email inbox, a document store and an approval system) and gives it ordinary back-office tasks: apply a supplier's new price list, process this week's invoices. While the agent works, Faultline breaks things on purpose. A spreadsheet changes its column names, an API times out *after* it saved, an invoice arrives twice, a supplier silently switches from EUR to CZK.

Then Faultline ignores what the agent *says* it did and checks what it *actually* did, by reading the business state directly and comparing it with an independently computed expected state.

> **Status: pre-alpha, design phase.** The specification is in [`docs/`](docs/). No benchmark results exist yet. Every number Faultline publishes will come from real, reproducible runs.

## The problem: silent failures

Traditional software has unit tests, integration tests and chaos engineering. An agent that reads email, interprets spreadsheets and writes to an ERP has none of that by default. Its own final message is not evidence. For example, an agent can report:

> *"Successfully updated all 500 product prices."*

while the database shows that some prices were converted with the wrong currency, a few products were updated twice because a retry followed a timeout, and a few were never touched. The agent believes it succeeded. We call that a **silent failure**, and finding silent failures is what Faultline is built around.

## How it works

```mermaid
flowchart LR
    S[Scenario<br/>workflow + seed + fault plan] --> W[World generator]
    W --> DB[(Per-run Postgres<br/>business state)]
    S --> O[Reference oracle<br/>expected state]
    A[Agent under test<br/>any model, any framework] -- MCP tools --> SB[Sandbox<br/>ERP · portal · mail · docs · approvals]
    F[Fault injector] -. faults .-> SB
    SB --> DB
    DB -- audit log --> V[Verifier]
    O --> V
    A -- final report<br/>claims --> V
    V --> R[Outcome per run<br/>verified · silent failure · honest failure · escalation]
    R --> B[Benchmark report<br/>confidence intervals · paired comparisons]
```

1. A **scenario** is a business workflow, a seed and a fault plan. The same scenario always produces the same world and the same faults.
2. The **agent under test** works only through the sandbox's tools (exposed over [MCP](https://modelcontextprotocol.io)). Faultline does not care which model or framework is behind it.
3. The **fault injector** triggers faults on deterministic events ("the 3rd price write times out after commit"), not on wall-clock randomness.
4. The **verifier** never trusts the sandbox's API or the agent. It reads the run's database directly, including a trigger-based audit log of every write, and compares it with an expected state computed by a separate reference implementation.
5. Each run gets an **outcome**, and a benchmark repeats every scenario many times so that results come with confidence intervals, not anecdotes.

## Documentation

| Document | What it covers |
|---|---|
| [Architecture](docs/architecture.md) | Components, data flow, run lifecycle, repository layout |
| [Methodology](docs/methodology.md) | Verification, outcome classes, metrics, statistics, reproducibility |
| [Scenarios](docs/scenarios.md) | Workflows, the fault catalogue, MVP scenarios and their expected behaviour |
| [Agent contract](docs/agent-contract.md) | How any agent connects, the tools it gets, and the final report it must submit |
| [Roadmap](docs/roadmap.md) | MVP scope and the phases after it |
| [Glossary](docs/glossary.md) | The terms used across the project |
| [Decisions](docs/adr/) | Architecture decision records |

## Planned stack

C# / ASP.NET Core (.NET 10) for the sandbox, fault injection, verifier and runner; Python for the agent runtime; PostgreSQL for business and trace state; React + TypeScript for the dashboard; Docker Compose to run it; GitHub Actions for CI and agent regression gates. The reasons are in [ADR-0001](docs/adr/0001-language-split.md).

## License

[Apache-2.0](LICENSE)
