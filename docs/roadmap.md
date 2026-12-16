# Roadmap

## MVP

The MVP is done when this 90-second demonstration runs end to end on real runs:

1. **(0:00)** A campaign runs two agents built on the same model: a *baseline* (a plain tool-use loop) and a *hardened* one (idempotency keys, read-after-write checks, checkpoints, policy lookup). Eight scenarios, the same seeds for both agents.
2. **(0:15)** One baseline run: the agent's final message says it succeeded.
3. **(0:30)** The claim-versus-reality view of that run: expected and actual state side by side, per-record findings (wrong values, a duplicated payment, skipped rows), and the outcome `silent_failure`.
4. **(0:50)** The timeline of the same run: where the fault fired, what the agent did next, and the write that caused the damage, with the audit log entry.
5. **(1:10)** The campaign comparison: verified correctness, silent failure rate, corruption, cost per run, each with its 95% interval and `n`, and the paired test result.
6. **(1:25)** A pull request where an agent change makes a scenario regress, and the CI check that fails because of it.

MVP scope: scenarios `S01`–`S08` ([scenarios](scenarios.md#mvp-scenario-set)), two scripted reference agents and two LLM agents, one model provider plus one comparison model, the HTML campaign report, a first dashboard with the three views above, and the CI gate.

## Phases

Each phase ends with working, tested software and updated docs.

| Phase | Content | Part of MVP |
|---|---|---|
| 0 | Specification: architecture, methodology, scenarios, agent contract, decisions. **Done** | yes |
| 1 | `Faultline.World` (deterministic generator, W1 and W2 worlds) and `Faultline.Sandbox` (business modules, MCP server, per-run databases from templates, audit triggers, server-side tool trace). **Done** | yes |
| 2 | `Faultline.Verifier` (oracle, state reader, findings, outcomes) and two scripted reference agents: an honest one and a deliberately careless one, used to prove that the verifier catches known bugs | yes |
| 3 | Fault injection: trigger language, data faults and environment faults for `S01`–`S08`, process interruption, simulated approver and business user | yes |
| 4 | Python agent runtime: tool-use loop, provider adapters, budgets, agent-side trace, the baseline and hardened agents, cost pilot | yes |
| 5 | `Faultline.Runner` campaigns: run queue, parallel runs, manifests, statistics, HTML/JSON reports, GitHub Actions regression gate | yes |
| 6 | Dashboard: campaigns, comparison, claim-versus-reality, timeline and replay; browser UI for the ERP and the UI-drift fault with Playwright recordings | first three views only |
| 7 | Scenario backlog, more providers and models, optional model gateway backend, documentation site, demo recording, write-up | no |

## Known limitations after phase 1

Tracked here so they are fixed on purpose, not discovered later:

- Pagination cursors encode an offset. A list that changes between two pages can skip or repeat an item; keyset cursors will replace them.
- If writing the tool trace fails, the call still succeeds and the failure is only logged. Phase 5 will mark such runs as harness errors.
- Runs have a fixed lease with no renewal. Long agent runs will need a heartbeat (phase 5).
- Template databases are never pruned; old worlds stay on the server until removed by hand.
- The sandbox accepts request bodies up to the ASP.NET Core default (about 30 MB). Individual fields have limits, but there is no overall rate or size limit per run.
- The approval system and the business user do not answer yet (phase 3).
- The final report's `claims` are not checked against a schema until the verifier exists (phase 2).

## Out of scope until there is a reason

- Workflow engines (Temporal and similar), Kubernetes, message brokers: see [ADR-0002](adr/0002-runtime-and-orchestration.md).
- Multi-user accounts and hosting a public service.
- Re-executing old runs. Replay means stepping through what was recorded, not running the agent again.
