# Architecture decision records

Each record states the context, the decision, the alternatives considered and the consequences. Records are not edited after they are accepted; a changed decision gets a new record that supersedes the old one.

| ADR | Decision | Status |
|---|---|---|
| [0001](0001-language-split.md) | C# harness, Python agents, TypeScript dashboard | Accepted |
| [0002](0002-runtime-and-orchestration.md) | Docker Compose and a Postgres run queue; no workflow engine or Kubernetes yet | Accepted |
| [0003](0003-mcp-agent-interface.md) | Agents connect through MCP | Accepted |
| [0004](0004-database-per-run.md) | One Postgres database per run, cloned from a seeded template | Accepted |
| [0005](0005-independent-verification.md) | Independent verifier: separate oracle, direct reads, trigger-based audit log | Accepted |
| [0006](0006-determinism.md) | Deterministic worlds and event-triggered faults | Accepted |
| [0007](0007-statistics.md) | Repeated trials, paired seeds, Wilson intervals, McNemar, pass^k | Accepted |
| [0008](0008-model-access.md) | Direct provider adapters; no fallback in benchmarks; served-model guard | Accepted |
| [0009](0009-tracing.md) | Trace store in Postgres with OpenTelemetry GenAI names | Accepted |
| [0010](0010-license.md) | Apache-2.0 | Accepted |
| [0011](0011-database-permission-model.md) | Database permission model: least-privilege roles for sandbox and verifier | Accepted |
| [0012](0012-leases-and-database-names.md) | Leases on the database clock; database names per installation | Accepted |
