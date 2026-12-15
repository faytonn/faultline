# ADR-0008: Direct provider adapters; no fallback in benchmarks; served-model guard

Status: Accepted · 2026-12-15

## Context

The agent runtime needs several model providers to compare models. A result is only meaningful if it is known which model produced it.

## Decision

- The Python runtime has a small `ModelClient` interface with one adapter per provider (Anthropic and OpenAI first). Adapters support tool calling and return token usage and the **served** model id.
- In benchmark mode, retries are allowed only against the same provider and model. **Fallback to another model is disabled.** If a provider fails past the retry budget, the run ends as `harness_error`, not as an agent failure.
- The runner compares the served model id with the requested one. A mismatch marks the run invalid.
- An external LLM gateway can be added later as another adapter, provided it supports tool calling, can pin a model with fallback disabled, and reports the served model.

## Alternatives considered

- **A gateway with automatic fallback from day one.** Good for production availability, harmful for measurement: a run silently served by a different model would be attributed to the wrong one.
- **One multi-provider SDK.** Convenient, but it hides provider differences in tool-call formats and usage reporting that Faultline needs to record exactly.

## Consequences

- Every result is attributable to one model version.
- Provider outages show up as harness errors, so they do not pollute agent statistics.
- Development uses inexpensive models; stronger models are reserved for published campaigns.
