# ADR-0002: Docker Compose and a Postgres run queue; no workflow engine or Kubernetes yet

Status: Accepted · 2026-12-15

## Context

The runner must run many agent runs in parallel, survive its own restart, and never lose track of a run. Durable workflow engines (Temporal) and Kubernetes are common answers at scale.

## Decision

- Runs are rows in the control database. Workers claim them with `SELECT ... FOR UPDATE SKIP LOCKED`, so several workers can pull from one queue without double-claiming.
- A run is a small state machine (see [architecture](../architecture.md#run-lifecycle)) whose state is updated in the same transaction as the work it describes.
- On startup, the runner marks runs that were in flight under a dead worker as `harness_error`. Faultline does not resume a run after its own crash: a run whose harness failed is not a clean sample.
- Everything runs with Docker Compose.

## Alternatives considered

- **Temporal.** Durable execution would let interrupted runs continue, but Faultline does not want that ([see above](#decision)), and it adds a cluster to operate and a programming model to learn, for a workflow that has five states.
- **Kubernetes Jobs.** Useful once campaigns need many machines. Today one machine runs dozens of parallel runs; the bottleneck is model API rate limits, not compute.
- **A message broker.** A second system to keep consistent with the database. The database already holds the run state, so it can hold the queue.

## Consequences

- One stateful dependency: Postgres.
- Scaling past one machine later means more runner workers on the same queue, which `SKIP LOCKED` already supports, before it means Kubernetes.
- The decision is revisited if campaigns need more than one machine or runs need hours.
