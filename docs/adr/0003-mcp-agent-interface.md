# ADR-0003: Agents connect through MCP

Status: Accepted · 2026-12-15

## Context

Faultline must evaluate agents it did not write, in any language or framework. The sandbox needs one interface that real agents already speak.

## Decision

The sandbox exposes its tools through a **Model Context Protocol** server over streamable HTTP. A run token in the `Authorization` header selects the run. The full interface is the [agent contract](../agent-contract.md). A browser UI over the same business modules is added in phase 6 for browser-based agents and the UI-drift fault.

## Alternatives considered

- **Plain REST + OpenAPI.** Every agent framework can call it, but each agent then needs its own tool wrappers, and those wrappers become part of what is being measured.
- **A Python SDK that agents import.** Ties agents to Python and to Faultline's code, and moves the trust boundary into the agent's process.
- **Browser only.** Realistic for some products, but slow and expensive per step, and most enterprise agent work goes through APIs and documents.

## Consequences

- Any MCP client can be evaluated, including off-the-shelf assistants, with no adapter code.
- The tool descriptions are part of the environment and are versioned with the scenario, because changing a description can change agent behaviour.
- The sandbox controls the transport, so it can inject faults at the protocol level (timeouts, 401s, 503s) exactly as a real service would produce them.
