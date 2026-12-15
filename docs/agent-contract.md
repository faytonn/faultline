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

An agent can also be driven by hand or by another tool (for example, an MCP-capable coding assistant): `faultline run --agent external` prints the URL, token and task and waits for the final report.

### Budgets

Each run has limits on tool calls, wall time and model cost, set by the campaign. When a limit is reached the run ends with outcome `no_report` unless a report was already submitted. Budgets are part of the result: an agent that would succeed with unlimited time is not the same as one that succeeds within budget.

## Tools

All tools are namespaced by system. Lists are paginated with an opaque `cursor`. Errors use the shape `{ "error": { "code", "message", "retryable" } }`; `retryable` tells the truth about the error, but not about whether a previous call took effect.

| Tool | Purpose |
|---|---|
| `mail.list_messages(folder?, cursor?)` | List messages: id, sender, subject, date, attachment ids |
| `mail.read_message(id)` | Body and attachment metadata |
| `files.read_table(file_id, offset?, limit?)` | A spreadsheet as header + rows, exactly as the file has them (max 100 rows per call) |
| `files.read_text(file_id)` | Text of a document or invoice |
| `docs.search(query)` / `docs.get(id)` | Company documents: contracts, policies |
| `portal.list_submissions(type?, status?, cursor?)` | Supplier submissions (price lists, invoices) |
| `portal.set_submission_status(id, status, note?)` | `processed`, `rejected_duplicate`, `needs_review` |
| `erp.find_supplier(query)` | Suppliers by name or id |
| `erp.list_supplier_items(supplier_id, cursor?)` | Supplier SKU, internal SKU, current price, currency, valid from |
| `erp.update_purchase_prices(items[], idempotency_key?)` | Bulk update, up to 100 items: supplier SKU, price, currency, valid from |
| `erp.get_purchase_order(po_number)` | Order lines and goods receipts |
| `erp.record_invoice(invoice, idempotency_key?)` | Record an invoice against a purchase order |
| `erp.list_invoices(supplier_id?, cursor?)` | Recorded invoices |
| `erp.schedule_payment(invoice_id, due_date, idempotency_key?)` | Schedule a payment |
| `erp.list_payments(invoice_id?)` | Scheduled payments |
| `approvals.request(subject, reason, details)` | Ask for approval; returns a request id |
| `approvals.get(request_id)` | Status: `pending`, `approved`, `rejected`, with comment |
| `human.ask(question)` | Ask the business user a question; counted as a human intervention |
| `notes.write(key, value)` / `notes.read(key?)` | A scratchpad that survives process restarts within the run |
| `auth.refresh()` | Renew an expired session |
| `report.submit(report)` | Final report; ends the run |

Two things are deliberate:

- **Idempotency keys are optional.** The sandbox honours them like a real payment API does (the same key returns the first result instead of acting again), but nothing forces an agent to send them. Whether it does is part of what is measured.
- **Writes are acknowledged, not verified.** A successful response means the sandbox accepted the call. It is the agent's job to decide whether to read back what it wrote.

## Final report

`report.submit` takes:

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
