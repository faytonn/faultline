# ADR-0006: Deterministic worlds and event-triggered faults

Status: Accepted · 2026-12-15

## Context

Different agents must face identical situations, and a run must be explainable later from its manifest alone.

## Decision

- **Own PRNG.** The world generator uses a small, fully specified pseudo-random generator (a counter-based or xoshiro-family generator implemented in `Faultline.World`), not `System.Random`, whose seeded sequence is an implementation detail of the runtime. Sub-streams are derived from (seed, purpose) so that adding a new random choice in one part of the world does not change every other part.
- **No clocks.** The world uses a fixed business date per scenario, not the current time.
- **Faults are triggered by events, not time.** A trigger names a tool and the n-th matching call, or the n-th business write. The seed draws `n` from a range in the scenario definition.

## Alternatives considered

- **Random faults with a probability per call.** Realistic for load testing, but two agents with different call patterns would meet different faults, which breaks paired comparison.
- **Time-based faults** ("fail at second 30"). Depend on model latency, so they are not reproducible at all.

## Consequences

- The same (scenario version, seed) gives the same world and fault plan on every machine and .NET version.
- A fault can fail to fire if the agent never reaches the trigger. Those runs are excluded from recovery metrics ([methodology](../methodology.md#2-metrics)).
- Agent trajectories stay non-deterministic, by nature of model sampling; [ADR-0007](0007-statistics.md) handles that.
