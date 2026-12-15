# ADR-0005: Independent verifier: separate oracle, direct reads, trigger-based audit log

Status: Accepted · 2026-12-15

## Context

Faultline's central claim is that it detects failures the agent does not report. That claim is only as strong as the verifier's independence from the agent and from the sandbox.

## Decision

1. **Separate oracle.** The expected state is computed by a reference implementation in `Faultline.Verifier` from the scenario definition. It shares no business logic with `Faultline.Sandbox`. An architecture test fails the build if `Verifier` references `Sandbox`.
2. **Direct reads.** The verifier reads the run database with a read-only Postgres role. It never calls the sandbox API, which could be buggy or faulted.
3. **Audit log in the database.** Every business table has an `AFTER INSERT OR UPDATE OR DELETE` trigger writing old row, new row, transaction id and timestamp to `audit.log`. Triggers cannot be skipped by application code, so the log is complete even if the sandbox has a bug.
4. **Claims are checked, not trusted.** The agent's report is compared with the audit log and final state ([methodology](../methodology.md#1-verification)).

## Alternatives considered

- **Trust the sandbox's event log.** Simpler, but then a sandbox bug can hide an agent's mistake.
- **Compare final state only.** Misses redundant writes and any effect that was later overwritten.
- **LLM-as-judge.** Useful for judging free text, but not deterministic and not needed: business state is structured, so it can be checked exactly.
- **Postgres logical decoding (CDC).** Complete and low-overhead, but needs replication slots per run and more moving parts than triggers, for no gain at this scale.

## Consequences

- The verifier is deterministic: the same database gives the same findings.
- Triggers add write overhead, which is irrelevant at sandbox volumes.
- The oracle must be kept correct by its own tests. Phase 2 adds a deliberately careless scripted agent whose bugs are known in advance; the verifier must find each of them. That is how the verifier is tested.
