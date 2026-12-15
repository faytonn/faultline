# ADR-0012: Leases on the database clock; database names per installation

Status: Accepted · 2026-12-15

## Context

Two details of run provisioning turned out to matter during phase 1:

1. A run has a lease: a time after which it is treated as abandoned. The runner, the sandbox and Postgres may run on different machines, or, locally, on the host and inside a Docker VM. A test failed because the host clock and the database clock differed: a lease computed on the host looked open to the database.
2. Database names are global on a Postgres server, while the bookkeeping of runs lives in one control database. Two installations (or two test suites) sharing a server would each see the other's run databases as orphans and drop them.

## Decision

1. **The database is the only clock for leases.** A lease is stored as `now() + interval` on insert, and "is this run open" is answered by `control.resolve_run` with `now()`. No component compares a lease with its own clock.
2. **Every installation has a database prefix** (`DatabasePrefix`, default `fl`). Templates are `<prefix>_tpl_*` and runs `<prefix>_run_*`. The sweeper only ever considers databases with its own prefix.

## Alternatives considered

- **Synchronised clocks (NTP) and a tolerance.** Reduces the problem without removing it, and a tolerance makes short leases meaningless.
- **One control database per server, enforced.** Simpler rule, but it forbids running tests or a second installation against a shared development server.

## Consequences

- Lease decisions are consistent everywhere, whatever the clocks of the machines involved.
- Several installations, and the test suite's isolated provisioners, can share one Postgres server safely.
- A prefix is limited to 8 lowercase letters or digits so that generated names stay under Postgres's 63-character limit.
