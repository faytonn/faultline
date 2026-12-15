# Faultline

**Chaos engineering and evaluation for AI agents that do real business work.**

Faultline runs an AI agent inside a small simulated company (an ERP, a supplier portal, an email inbox, a document store and an approval system) and gives it ordinary back-office tasks: apply a supplier's new price list, process this week's invoices. While the agent works, Faultline breaks things on purpose. A spreadsheet changes its column names, an API times out *after* it saved, an invoice arrives twice, a supplier silently switches from EUR to CZK.

Then Faultline ignores what the agent *says* it did and checks what it *actually* did, by reading the business state directly and comparing it with an independently computed expected state.

[![CI](https://github.com/faytonn/faultline/actions/workflows/ci.yml/badge.svg)](https://github.com/faytonn/faultline/actions/workflows/ci.yml)

## Status

**Phase 1 of 7 is done: the simulated company runs and agents can work in it.** There is no verifier, no fault injection and no LLM agent yet, and therefore **no benchmark results**. Every number Faultline publishes will come from real, reproducible runs. See the [roadmap](docs/roadmap.md).

What works today:

- **Deterministic worlds.** A seed generates the whole company: 20 suppliers, 600 products, about 800 supplier price records, purchase orders with deliveries, invoices, portal submissions, an inbox with relevant mail and noise, policies and contracts. Each world also contains realistic edge cases: leading-zero article numbers, Czech and German number formats, last year's price list next to this year's, and look-alike sender domains. The same seed and generator version give byte-identical data on every machine.
- **One database per run.** Each run gets its own Postgres database, cloned from a template in about 70 ms on a laptop. Runs are leased, capped and cleaned up, and a crashed runner leaves nothing behind that the sweeper cannot remove.
- **A sandbox an agent can use.** 22 MCP tools over streamable HTTP, authenticated per run. Batch writes are all-or-nothing, and idempotency keys are honoured.
- **Evidence for the verifier.** Database triggers record every change to business data, with old and new values, in an audit log the agent cannot read or alter. A server-side trace records every tool call. One correlation id links a log line, a trace entry and the database rows it changed.

## The problem: silent failures

Traditional software has unit tests, integration tests and chaos engineering. An agent that reads email, interprets spreadsheets and writes to an ERP has none of that by default. Its own final message is not evidence. For example, an agent can report:

> *"Successfully updated all 120 product prices."*

The database may still show otherwise: some prices converted with the wrong currency, a few products updated twice because a retry followed a timeout, and a few never touched. The agent believes it succeeded. We call that a **silent failure**, and Faultline is built around finding them.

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
2. The **agent under test** works only through the sandbox's tools, exposed over [MCP](https://modelcontextprotocol.io). Faultline does not care which model or framework is behind it.
3. The **fault injector** (phase 3) triggers faults on deterministic events, for example "the 3rd price write times out after commit", never on wall-clock randomness.
4. The **verifier** (phase 2) never trusts the sandbox's API or the agent. It reads the run's database directly, including the trigger-based audit log, and compares it with an expected state computed by a separate reference implementation.
5. Each run gets an **outcome**, and a benchmark repeats every scenario many times so that results come with confidence intervals, not anecdotes.

## Try it

Requirements: Docker, bash and curl.

```bash
scripts/demo.sh
```

The script starts Postgres and the sandbox with Docker Compose and creates a run. It then calls tools over MCP the way an agent would: read the inbox, open the price list, update a price, retry the same update with an idempotency key, and send an invalid call. Finally it shows the audit log and the tool trace those calls left behind. Excerpt:

```
== What the verifier will see: the audit log of the run database (written by triggers)
 id |     table_name     | operation | old_price | new_price |            correlation_id
----+--------------------+-----------+-----------+-----------+---------------------------------------
  1 | erp.supplier_items | UPDATE    | 0.2296    | 99.9000   | call_01a27b6ef9db72b9b0d51af22481569c

== The server-side tool trace (control database)
                call_id                |            tool            | is_error |    error_code
---------------------------------------+----------------------------+----------+-------------------
 call_01a27b6ef3bb714c9c09289eefcd0368 | mail_list_messages         | f        |
 call_01a27b6ef66279db969dd71a84fec5b0 | files_read_table           | f        |
 call_01a27b6ef99c72aeb4fd9c8c0ea3d282 | erp_find_supplier          | f        |
 call_01a27b6ef9db72b9b0d51af22481569c | erp_update_purchase_prices | f        |
 call_01a27b6efa717ebbab330f9f59938f13 | erp_update_purchase_prices | f        |
 call_01a27b6efaad785fac3ab023fba931f7 | erp_update_purchase_prices | t        | validation_failed
```

There were three update calls but only one audited change. The retry was answered from its idempotency key, and the invalid call changed nothing.

To point your own MCP client at a run, see the [development guide](docs/development.md).

## Documentation

| Document | What it covers |
|---|---|
| [Development](docs/development.md) | Running locally, runner commands, tests, logs |
| [Architecture](docs/architecture.md) | Components, data flow, run lifecycle, repository layout |
| [Methodology](docs/methodology.md) | Verification, outcome classes, metrics, statistics, reproducibility |
| [Scenarios](docs/scenarios.md) | The simulated company, workflows, the fault catalogue, MVP scenarios |
| [Agent contract](docs/agent-contract.md) | How any agent connects, the tools it gets, and the final report it must submit |
| [Roadmap](docs/roadmap.md) | MVP scope and the phases after it |
| [Glossary](docs/glossary.md) | The terms used across the project |
| [Decisions](docs/adr/) | Architecture decision records |

## Stack

- C# / ASP.NET Core on .NET 10: sandbox, world generator, provisioning; later also the verifier and runner. Uses the official MCP C# SDK and Npgsql.
- PostgreSQL 18: business state, audit log, traces.
- Docker Compose: local development.
- GitHub Actions: build, tests (with Testcontainers) and the end-to-end demo.
- Planned: Python for the agent runtime (phase 4) and React with TypeScript for the dashboard (phase 6).

The reasons are in [ADR-0001](docs/adr/0001-language-split.md).

## License

[Apache-2.0](LICENSE)
