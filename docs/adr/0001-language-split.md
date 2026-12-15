# ADR-0001: C# harness, Python agents, TypeScript dashboard

Status: Accepted · 2026-12-15

## Context

Faultline has two very different halves. The harness (sandbox, fault injection, verifier, runner) must be correct, concurrent and long-running, and its verdicts must be trustworthy. The agents are experiments: they change often, and they depend on LLM SDKs and agent tooling whose newest features appear in Python first.

## Decision

- **C# / ASP.NET Core on .NET 10** for the harness: `World`, `Sandbox`, `Verifier`, `Runner`.
- **Python** for the agent runtime and the agents.
- **TypeScript + React** for the dashboard.
- The halves talk only over network protocols (MCP, HTTP), never through shared libraries.

## Alternatives considered

- **All Python.** Fastest to start, but the harness would share a runtime and libraries with the code it judges, and it gives up a strong type system and mature concurrency for the part that must be most reliable.
- **All C#.** One language, and .NET has Playwright and LLM SDKs, but most agent examples, frameworks and provider features are Python-first. Agents written for Faultline should look like agents people actually build.

## Consequences

- The language boundary *is* the trust boundary: an agent bug cannot reach into verifier code, and the verifier cannot accidentally import agent helpers.
- Agents in any language work, because the interface is a protocol ([ADR-0003](0003-mcp-agent-interface.md)).
- Two toolchains in CI and in local setup; Docker Compose hides most of it.
