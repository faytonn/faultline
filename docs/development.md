# Development

## Requirements

- Docker (Docker Desktop on Windows and macOS)
- .NET 10 SDK, only to build and test outside Docker
- bash and curl for `scripts/demo.sh`. On Windows use Git Bash. In PowerShell, plain `bash` starts WSL instead, so run `& "C:\Program Files\Git\bin\bash.exe" scripts/demo.sh`

## Run everything with Docker Compose

```bash
scripts/demo.sh            # builds images, starts the stack, creates a run, calls tools, shows audit log and trace
scripts/demo.sh --down     # same, then stops the stack and deletes its volume
```

Or step by step:

```bash
docker compose -f deploy/docker-compose.yml up -d --build sandbox     # Postgres, `faultline db init`, sandbox
docker compose -f deploy/docker-compose.yml run --rm runner run create --scenario S01-price-clean --seed 42
```

`run create` prints what an agent needs:

```
FAULTLINE_RUN_ID=01a27b6e-...
FAULTLINE_MCP_URL=http://127.0.0.1:8480/mcp
FAULTLINE_RUN_TOKEN=flr_...
FAULTLINE_TASK="Ebner Kabel & Stecker GmbH sent us a new price list. Please update our purchase prices in the ERP accordingly."
```

Point any MCP client at the URL with the header `Authorization: Bearer <token>`. With curl:

```bash
curl -s http://127.0.0.1:8480/mcp \
  -H "Authorization: Bearer $FAULTLINE_RUN_TOKEN" \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mail_list_messages","arguments":{"limit":3}}}'
```

| Service | Address | Notes |
|---|---|---|
| Postgres 18 | `127.0.0.1:5440` | user `faultline_admin`, password `faultline_dev` by default |
| Sandbox (MCP) | `http://127.0.0.1:8480/mcp` | health check at `/healthz` |

Ports and passwords can be changed in `deploy/.env` (`FAULTLINE_DB_PORT`, `FAULTLINE_SANDBOX_PORT`, `FAULTLINE_ADMIN_PASSWORD`, `FAULTLINE_SANDBOX_DB_PASSWORD`, `FAULTLINE_VERIFIER_DB_PASSWORD`). The defaults are for local development only. Use `127.0.0.1`, not `localhost`: on some Windows setups `localhost` resolves to `::1` first, and Docker's port forwarding does not answer there.

## Runner commands

```
faultline db init                                    # roles, control database, migrations (idempotent)
faultline scenarios                                  # list scenarios
faultline world summary --scenario <id> --seed <n>   # generate a world in memory and print its size and hash
faultline run create --scenario <id> --seed <n> [--lease-minutes <m>]
faultline run list [--all]
faultline run drop <run-id>
faultline sweep                                      # expire leases, drop finished and orphan run databases
```

Outside Docker: `dotnet run --project src/Faultline.Runner -- <command>` (it connects to `127.0.0.1:5440` by default; see `FAULTLINE_ADMIN_CONNECTION`), and `dotnet run --project src/Faultline.Sandbox` for the sandbox on port 8480.

## Tests

```bash
dotnet test
```

The suite starts its own Postgres 18 container with Testcontainers, so Docker must be running; it does not touch the Compose database. It takes about 15 seconds (55 tests) and calls no paid API.

| Test class | What it proves |
|---|---|
| `WorldGenerationTests` | The PRNG matches reference vectors; the same seed gives the same world; a golden hash pins generator output; 200 seeds per scenario all generate; worlds are internally consistent and contain the planned edge cases |
| `ProvisioningTests` | Parallel clones, per-database limits and privileges, the capacity limit under concurrent requests, cleanup when provisioning fails, crash recovery by the sweeper, rebuilding a half-built template, identical data from independently built templates |
| `PermissionTests` | Everything the sandbox role must not do (read or change the audit log, disable triggers, delete data, read run bookkeeping, verifier or fault data), the verifier role's read-only access, and that other roles cannot connect |
| `SandboxToolTests` | Over real MCP: schemas, argument validation without side effects, atomic batches, audit completeness and correlation ids, rollback of a write that fails halfway, idempotency keys under concurrent duplicates, deadlock-free overlapping batches, run isolation, exact 401/403 responses, no write committing after the report, unstorable input traced as a validation error |

## Logs

Both programs log JSON to the console, one object per line. Every line written while handling a request carries `RequestId`; inside a run, `RunId`; inside a tool call, `CallId` and `Tool`. The same `CallId` is stored in the tool trace (`trace.tool_calls`) and in every audit row the call caused (`audit.log.correlation_id`), so a single id links a log line, a trace entry and a database change.
