# ADR-0009: Trace store in Postgres with OpenTelemetry GenAI names

Status: Accepted · 2026-12-15

## Context

The dashboard needs to replay a run step by step: model calls, tool calls, faults and state changes, joined in one timeline. OpenTelemetry is the standard for traces.

## Decision

- Trace events are stored in the control database, keyed by run and ordered by a per-run sequence number.
- Field names follow the OpenTelemetry GenAI semantic conventions (`gen_ai.*`) and span ids follow the OTel model, so an OTLP exporter can be added without reshaping data.
- The sandbox writes the server-side tool trace itself; the agent runtime posts the agent-side trace ([architecture](../architecture.md#tracing)).

## Alternatives considered

- **An OTel collector and a tracing backend (Jaeger, Tempo) from day one.** Two more services, and replay needs joins with verifier findings and the audit log, which are in Postgres anyway.

## Consequences

- Replay is a set of SQL queries over one database.
- Exporting to an OTel backend later is an additive change.
