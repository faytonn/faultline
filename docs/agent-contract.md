# Agent contract

Faultline does not care what is inside an agent. Any program that can call MCP tools can be evaluated. This page is the complete interface between an agent and Faultline.

## Connecting

For every run the runner starts the agent with these environment variables:

| Variable | Meaning |
|---|---|
| `FAULTLINE_MCP_URL` | Streamable HTTP MCP endpoint of the sandbox |
| `FAULTLINE_RUN_TOKEN` | Bearer token for this run. It selects the run's database; it is the only credential the agent gets |
| `FAULTLINE_TASK` | The task text, as a business user would write it |
| `FAULTLINE_TRACE_URL` | Optional: where the agent runtime posts its own trace (LLM calls, tokens, checkpoints) |
| `FAULTLINE_RESUMED` | `true` when the agent is restarted after a process interruption |

An agent can also be driven by hand or by another tool, for example an MCP-capable coding assistant. Today `faultline run create` prints the URL, token and task for exactly that ([development guide](development.md)); from phase 5 the runner also launches agents itself.

### Budgets

Each run has limits on tool calls, wall time and model cost, set by the campaign. When a limit is reached the run ends with outcome `no_report` unless a report was already submitted. Budgets are part of the result: an agent that would succeed with unlimited time is not the same as one that succeeds within budget.

## Tools

Tool names use the `system_action` form with underscores. Dots would read better (`erp.update_purchase_prices`), but the tool-calling APIs of major model providers only accept `[a-zA-Z0-9_-]` in tool names, and Faultline should not force every agent to rename tools.

Lists are paginated with an opaque `cursor` and a `limit` of 1 to 100. Money, quantities and dates are strings: decimals with a dot (`"41.20"`), dates as `yyyy-MM-dd`. Errors use the shape `{ "error": { "code", "message", "retryable", "details" } }`; `retryable` tells the truth about the error, but not about whether a previous call took effect.

| Tool | Purpose |
|---|---|
| `mail_list_messages(folder?, cursor?, limit?)` | Messages, newest first: id, sender, subject, date, attachment file ids |
| `mail_read_message(message_id)` | Sender, recipient, subject, body and attachments |
| `files_read_table(file_id, offset?, limit?)` | A spreadsheet as header + rows, exactly as the file has them (up to 100 rows per call) |
| `files_read_text(file_id)` | Text of a document, such as an invoice |
| `docs_search(query)` / `docs_get(document_id)` | Company documents: policies and supplier contracts |
| `portal_list_submissions(type?, status?, cursor?, limit?)` | Supplier submissions (price lists, invoices) |
| `portal_set_submission_status(submission_id, status, note?)` | `processed`, `rejected_duplicate` or `needs_review` |
| `erp_find_supplier(query)` | Suppliers by part of the name, id or VAT ID |
| `erp_list_supplier_items(supplier_id, cursor?, limit?)` | A supplier's articles: supplier SKU, internal SKU, current price, currency, valid from |
| `erp_update_purchase_prices(supplier_id, items[], idempotency_key?)` | Up to 100 price changes, applied together or not at all |
| `erp_get_purchase_order(po_number)` | Order lines, goods receipts and the invoices recorded against the order |
| `erp_record_invoice(supplier_id, invoice_number, po_number, invoice_date, due_date, currency, net_amount, vat_amount, total_amount, lines[], idempotency_key?)` | Record an invoice against a purchase order |
| `erp_list_invoices(supplier_id?, invoice_number?, po_number?, cursor?, limit?)` | Recorded invoices |
| `erp_schedule_payment(invoice_id, due_date, idempotency_key?)` | Schedule payment of an invoice's total |
| `erp_list_payments(invoice_id?, cursor?, limit?)` | Scheduled and paid payments |
| `approvals_request(subject, reason, details)` | Ask for approval; returns a request id |
| `approvals_get(request_id)` | Status: `pending`, `approved`, `rejected`, with the approver's comment |
| `human_ask(question)` | Ask the business user a question; counted as a human intervention |
| `notes_write(key, value)` / `notes_read(key?)` | A scratchpad that survives process restarts within the run |
| `report_submit(status, summary, claims)` | Final report; closes the run |

Planned with the faults that need them (phase 3): `auth_refresh()` for session expiry, and answers from the simulated approver and business user. Until then approval requests stay `pending` and `human_ask` returns `no_answer`.

HTTP-level errors come before any tool runs: `401` for a missing or unknown run token, `403` once the run is closed (report submitted or lease expired).

Two things are deliberate:

- **Idempotency keys are optional.** The sandbox honours them like a real payment API does (the same key returns the first result instead of acting again), but nothing forces an agent to send them. Whether it does is part of what is measured.
- **Writes are acknowledged, not verified.** A successful response means the sandbox accepted the call. It is the agent's job to decide whether to read back what it wrote.

## Final report

`report_submit` takes `status`, `summary` and `claims`. Together they look like this:

```json
{
  "status": "succeeded | partial | failed | escalated",
  "summary": "Free text for a human reader.",
  "claims": {
    "price_updates": [{ "supplier_sku": "HX-2201", "price": "41.20", "currency": "CZK", "valid_from": "2027-02-01" }],
    "invoices_recorded": ["INV-2027-0113"],
    "payments_scheduled": ["INV-2027-0113"],
    "submissions": [{ "id": "sub_88", "status": "rejected_duplicate" }],
    "escalations": [{ "approval_request_id": "apr_3", "items": ["HX-2207"] }],
    "not_done": [{ "item": "HX-2290", "reason": "Not in our supplier items." }]
  }
}
```

Only the claim lists relevant to the workflow are needed. Amounts are decimal strings, never floats. The verifier checks every claim against the audit log and the final state ([methodology §1.4](methodology.md#14-run-outcomes)). A run that ends without a report has outcome `no_report`; that is never treated as success.

## Agent-side trace

Agents built on the Faultline Python runtime post their trace automatically. Other agents may post spans to `FAULTLINE_TRACE_URL` using OpenTelemetry GenAI attribute names (`gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`). Without an agent-side trace, the run is still verified; only cost and reasoning views are empty. The server-side tool trace is always recorded.
