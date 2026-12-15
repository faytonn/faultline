# ADR-0004: One Postgres database per run, cloned from a seeded template

Status: Accepted · 2026-12-15

## Context

Runs must not see each other's writes, the verifier needs a stable state to inspect after the run, and campaigns run many runs in parallel.

## Decision

The world for each (scenario version, seed) is generated once into a **template database**. Each run gets its own database created with `CREATE DATABASE run_<id> TEMPLATE world_<hash>`. The sandbox picks the connection by run token. After verification, findings and a compressed audit log are copied to the control database and the run database is dropped after a retention period.

## Alternatives considered

- **One schema per run in a shared database.** Works, but every query and migration must carry the schema, and a bug that forgets it leaks across runs.
- **Shared tables with a `run_id` column.** The cheapest, and the most dangerous: one missing `WHERE run_id = ...` corrupts other runs, which is exactly the kind of silent failure Faultline exists to catch.
- **Transactions rolled back after each run.** Impossible here: agents commit many transactions, and the verifier needs the committed state.

## Consequences

- Isolation is enforced by Postgres, not by application discipline.
- Cloning a template is a file copy: fast for worlds of this size, and much faster than inserting the world again.
- `CREATE DATABASE ... TEMPLATE` requires that nothing is connected to the template. Only the provisioner ever connects to templates.
- Many databases on one server need housekeeping: the runner drops expired run databases.
