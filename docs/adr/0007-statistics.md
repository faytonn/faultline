# ADR-0007: Repeated trials, paired seeds, Wilson intervals, McNemar, pass^k

Status: Accepted · 2026-12-15

## Context

LLM agents give different results on the same input. A single run per scenario produces anecdotes, and comparing two agents on single runs mostly measures luck.

## Decision

The full method is in [methodology §3](../methodology.md#3-statistics). In short:

- `n` trials per (agent, scenario), each with a different seed; the same seed list for every agent.
- Proportions with 95% Wilson score intervals.
- Agent comparisons with the exact McNemar test on paired trials, and the paired difference with a bootstrap interval.
- pass^k for consistency across repeats.
- Holm–Bonferroni when many comparisons appear in one report.
- Dev and test seed splits; published numbers from the test split only.

## Alternatives considered

- **Normal-approximation intervals.** Wrong near 0% and 100%, where reliability metrics are.
- **Unpaired two-proportion tests.** Throw away the pairing, so they need more trials for the same power.
- **Bayesian estimates with priors.** Defensible, but harder to explain in a report, and the choice of prior would need its own justification.

## Consequences

- Reports always show `n` and an interval. Small differences are reported as not distinguishable, not as wins.
- Cost grows with `n`; a pilot measures cost per run before a campaign's `n` is fixed.
