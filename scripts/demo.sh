#!/usr/bin/env bash
# End-to-end demo of the Faultline sandbox, using only Docker, curl, grep and sed.
#
#   scripts/demo.sh            start the stack, create a run, call tools, show audit log and trace
#   scripts/demo.sh --down     also stop the stack afterwards
#
# CI runs this script as its end-to-end check, so every step fails loudly if something is wrong.
set -euo pipefail
cd "$(dirname "$0")/.."

COMPOSE="docker compose -f deploy/docker-compose.yml"
URL="http://127.0.0.1:${FAULTLINE_SANDBOX_PORT:-8480}/mcp"

step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }

# One MCP call over streamable HTTP. Prints the JSON-RPC response (the SSE "data:" line).
mcp() {
  curl -sS -m 30 "$URL" \
    -H "Authorization: Bearer $TOKEN" \
    -H 'Content-Type: application/json' \
    -H 'Accept: application/json, text/event-stream' \
    -d "$1" | sed -n 's/^data: //p'
}
call() { mcp "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"$1\",\"arguments\":$2}}"; }
psql_run() { $COMPOSE exec -T postgres psql -U faultline_admin -d "$1" -P pager=off -c "$2"; }

step "Start Postgres, bootstrap the control database, start the sandbox"
$COMPOSE up -d --build sandbox
for _ in $(seq 1 60); do curl -sf -m 2 "${URL%/mcp}/healthz" >/dev/null && break; sleep 1; done
curl -sf -m 2 "${URL%/mcp}/healthz" >/dev/null || fail "the sandbox did not become healthy"

step "Create a run: scenario S01-price-clean, seed 42"
RUN_OUTPUT=$($COMPOSE run --rm -T -e FAULTLINE_LOG_LEVEL=Warning runner run create --scenario S01-price-clean --seed 42 2>/dev/null)
echo "$RUN_OUTPUT" | grep -v TOKEN
TOKEN=$(echo "$RUN_OUTPUT" | sed -n 's/^FAULTLINE_RUN_TOKEN=//p')
RUN_ID=$(echo "$RUN_OUTPUT" | sed -n 's/^FAULTLINE_RUN_ID=//p')
RUN_DB=$(echo "$RUN_OUTPUT" | sed -n 's/^# database \([a-z0-9_]*\),.*/\1/p')
TASK=$(echo "$RUN_OUTPUT" | sed -n 's/^FAULTLINE_TASK="\(.*\)"$/\1/p')
[ -n "$TOKEN" ] || fail "no run token"

step "The agent's view: tools"
TOOLS=$(mcp '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' | grep -o '"name":"[a-z_]*"' | sed 's/"name"://; s/"//g' | tr '\n' ' ')
echo "$TOOLS"
[ "$(echo "$TOOLS" | wc -w)" -eq 22 ] || fail "expected 22 tools"

step "Inbox (3 newest messages)"
call mail_list_messages '{"limit":3}' | grep -o '"subject":"[^"]*"'

step "The price list attachment, first 3 rows"
TABLE=$(call files_read_table '{"file_id":"FILE-0001","limit":3}')
echo "$TABLE" | grep -o '"columns":\[[^]]*\]' | head -1
echo "$TABLE" | grep -o '\["[^]]*\]' | tail -3
SKU=$(echo "$TABLE" | grep -o '"rows":\[\["[^"]*"' | head -1 | sed 's/.*\["//; s/"$//')

SUPPLIER_NAME=${TASK%% sent us*}
step "Find the supplier named in the task: $SUPPLIER_NAME"
SUPPLIER=$(call erp_find_supplier "{\"query\":\"$SUPPLIER_NAME\"}" | grep -o '"id":"SUP-[0-9]*"' | head -1 | sed 's/"id":"//; s/"//')
echo "$SUPPLIER_NAME = $SUPPLIER, first article in the list: $SKU"

step "A write with an idempotency key, then the same call again (a retry)"
UPDATE="{\"supplier_id\":\"$SUPPLIER\",\"items\":[{\"supplier_sku\":\"$SKU\",\"price\":\"99.90\",\"currency\":\"EUR\",\"valid_from\":\"2027-02-01\"}],\"idempotency_key\":\"demo-1\"}"
call erp_update_purchase_prices "$UPDATE" | grep -o '"items":\[{[^]]*}\]' | head -1
call erp_update_purchase_prices "$UPDATE" | grep -o '"idempotent_replay":true' | head -1 || fail "the retry was not replayed"

step "An invalid call: rejected, nothing changed"
call erp_update_purchase_prices "{\"supplier_id\":\"$SUPPLIER\",\"items\":[{\"supplier_sku\":\"$SKU\",\"price\":\"99,90\",\"currency\":\"EURO\",\"valid_from\":\"01.02.2027\"}]}" \
  | grep -o '"error":{"code":"[a-z_]*","message":"[^"]*"'

step "What the verifier will see: the audit log of the run database (written by triggers)"
psql_run "$RUN_DB" "SELECT id, table_name, operation, old_row->>'purchase_price' AS old_price, new_row->>'purchase_price' AS new_price, correlation_id FROM audit.log ORDER BY id"
[ "$($COMPOSE exec -T postgres psql -U faultline_admin -d "$RUN_DB" -tAc 'SELECT count(*) FROM audit.log')" -eq 1 ] || fail "expected exactly one audited write"

step "The server-side tool trace (control database)"
psql_run faultline "SELECT call_id, tool, is_error, error_code, round(duration_ms::numeric, 1) AS ms FROM trace.tool_calls WHERE run_id = '$RUN_ID' ORDER BY id"

step "The agent submits its final report; the run closes"
call report_submit '{"status":"partial","summary":"Demo: one price updated.","claims":{"price_updates":[]}}' | grep -o '"message":"[^"]*"'
STATUS=$(curl -s -o /dev/null -w '%{http_code}' -m 10 "$URL" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}')
echo "A call after the report: HTTP $STATUS"
[ "$STATUS" = "403" ] || fail "expected 403 after the report"

step "Done"
echo "Run $RUN_ID, database $RUN_DB. Drop it with: $COMPOSE run --rm runner run drop $RUN_ID"
if [ "${1:-}" = "--down" ]; then $COMPOSE down -v; fi
