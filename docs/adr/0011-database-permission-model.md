# ADR-0011: Database permission model

Status: Accepted · 2026-12-15

## Context

The agent is untrusted, and the sandbox acts on its behalf. If the sandbox has a bug, or an agent finds a way to make it do something unintended, the damage must stay inside what a back-office user could do anyway. In particular, the agent must never be able to read or change what decides its score: expected outcomes, verifier results, fault plans and the audit log.

## Decision

Three Postgres roles, each with the least privilege its job needs:

| Role | Run databases | Control database |
|---|---|---|
| owner (`faultline_admin`) | Owns everything; builds templates; creates and drops run databases | Owns everything; runs migrations |
| `faultline_sandbox` | `SELECT` on business data; `INSERT` and column-level `UPDATE` only where a user could change data (prices, invoices, payments, submission status, approval requests, questions, notes). No `DELETE`, no `TRUNCATE`, no DDL, no access to `audit` | `EXECUTE` on `control.resolve_run` and `control.submit_report`; `INSERT` on `trace.tool_calls`. Nothing else: it cannot list runs, read reports, read the `verifier` or `faults` schemas, or change a trace row |
| `faultline_verifier` | `SELECT` on everything, including `audit.log`; read-only by default (`default_transaction_read_only`) | `SELECT` on `control` and `trace`; its own `verifier` schema from phase 2 |

- The agent itself gets no database credentials at all: only a run token for the MCP endpoint.
- The audit log is written by a `SECURITY DEFINER` trigger function owned by the owner, so the sandbox role needs (and has) no privilege on `audit.log`. Disabling a trigger requires table ownership, and `session_replication_role` (which skips triggers) requires superuser; the sandbox has neither.
- `SECURITY DEFINER` functions pin `search_path` to `pg_catalog, pg_temp`, so a caller cannot shadow the objects they use, and `EXECUTE` is revoked from `PUBLIC`.
- Run databases revoke `CONNECT` from `PUBLIC`; only the sandbox and verifier roles may connect. Database-level privileges are not copied from a template, so they are set on every clone.
- Template databases use the builtin `C.UTF-8` locale provider, so sorting and case-insensitive matching behave the same on every server, whatever locales its operating system has.
- Roles have resource limits: connection limits per role and per run database, and `statement_timeout`, `lock_timeout` and `idle_in_transaction_session_timeout` for the sandbox role.

The test suite checks each of these boundaries against a real database (`PermissionTests`).

## Alternatives considered

- **One login role per run.** Would make cross-run access impossible even for a buggy sandbox, but means creating and dropping cluster-wide roles per run and handing their passwords to the sandbox. Cross-run isolation is already enforced by separate databases and token resolution in a single function; the extra roles would add moving parts for a risk that tests already cover.
- **Row-level security in shared tables.** Rejected with shared tables themselves ([ADR-0004](0004-database-per-run.md)).
- **Application-level checks only.** A permission model that lives only in C# is exactly as strong as the C# code; the database refuses regardless of what the code does.

## Consequences

- A sandbox bug cannot delete business data, falsify the audit log, or read anything that decides the outcome.
- Adding a writable table or column to the business schema requires an explicit grant. A forgotten grant fails loudly in tests rather than silently widening access.
- The sandbox role can connect to every run database. Cross-run isolation therefore depends on `control.resolve_run`, which is small and tested.
