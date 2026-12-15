# Glossary

| Term | Meaning |
|---|---|
| **Agent under test** | The program being evaluated. It only talks to Faultline through the [agent contract](agent-contract.md). |
| **Workflow** | A business task type, for example *apply a supplier price list* (W1). |
| **Variant** | A version of a workflow's data, for example a price list with renamed columns. |
| **Fault** | Something that goes wrong on purpose. *Data faults* are planted in the world; *environment faults* are injected into tool calls by the sandbox. |
| **Fault plan** | The faults of a scenario, with their triggers and parameter ranges. |
| **Scenario** | Workflow + variant + fault plan, with a version number. |
| **Seed** | The number that makes a scenario concrete: which products, which prices, which row is broken, which call times out. |
| **World** | All business data generated for a (scenario, seed) pair. |
| **Run** | One execution of one agent on one (scenario, seed), in its own database. |
| **Trial** | A run as one sample of a campaign cell. |
| **Campaign** | A set of runs: agents × scenarios × seeds, with a manifest. |
| **Cell** | All trials of one agent on one scenario. |
| **Sandbox** | The simulated company the agent works in. |
| **Template** | A database holding one generated world, never used directly; every run database is a copy of one. |
| **Lease** | How long a run may stay open. Measured with the database clock; an expired run is treated as abandoned. |
| **Sweeper** | `faultline sweep`: expires leases and removes the databases of failed, finished and orphaned runs. |
| **Call id** | The id of one tool call. It appears in the logs, the tool trace and every audit row the call caused. |
| **Tenant** | The sandbox's view of one run: its database and its fault state, selected by the run token. |
| **Oracle** | The reference implementation that computes the expected state of a run from the scenario definition. |
| **Claim** | Something the agent's final report says it did. |
| **Finding** | The verifier's verdict on one record: `correct`, `wrong_value`, `skipped`, and so on. |
| **Outcome** | The verifier's verdict on a whole run: `verified_success`, `silent_failure`, `honest_failure`, and so on. |
| **Silent failure** | The agent reports success, but the state or its own claims show otherwise. |
| **Corruption** | An effect that should not exist: a duplicated payment, a write outside the task's scope. |
| **Harness error** | A failure of Faultline itself. Never counted against an agent. |
| **Redundant write** | A correct value written more than once. Visible only in the audit log. |
| **pass^k** | The probability that k independent trials of the same scenario all succeed. |
