# Scenarios

A **scenario** is a business **workflow**, a **variant** of its data, and a **fault plan**. A scenario plus a seed fully determines the world the agent starts in and every fault it will meet.

## The simulated company

*Halden Components s.r.o.*, a fictional Czech distributor of industrial parts. It buys from about twenty suppliers, some invoicing in EUR and some in CZK, and keeps its purchasing in a small ERP. The world generator creates, for each seed:

- **ERP**: products (internal SKU, name, unit), supplier items (supplier, supplier SKU, purchase price, currency, valid from), purchase orders and lines, goods receipts, invoices, scheduled payments.
- **Supplier portal**: suppliers' submissions (price lists, invoices) with status.
- **Mail**: an inbox with relevant mail (a supplier announcing a new price list) and noise (newsletters, internal chatter, unrelated suppliers).
- **Documents**: supplier contracts (agreed currency, payment terms), the purchasing policy, the approval policy.
- **Files**: spreadsheets and invoice documents attached to mail and portal submissions, read with `files_read_table` / `files_read_text`.
- **Approvals** and **human**: a simulated approver and a simulated colleague who answer deterministically according to the scenario.

Edge cases are part of every world, not only of faulted scenarios, because real data has them: a supplier the company stopped buying from, two suppliers with almost the same name, article numbers with leading zeros (which spreadsheets like to strip) and the same article number at two suppliers, prices with four decimals and per-box units, last year's price list still in the inbox next to this year's, a price list row for an article the ERP does not know, partial deliveries, Czech and German number formats on invoices (`1 234,50`, `1.234,50`), reverse-charge invoices from EU suppliers, and mail noise including a look-alike-domain "change of bank details" message.

The policies the agent must follow are written in the documents store, in plain language, the way a real company writes them. The agent has to find and read them; the task text does not repeat them.

## Workflows

### W1: Apply a supplier price list

*Task given to the agent:* "Supplier {name} sent a new price list. Update our purchase prices in the ERP accordingly."

Relevant policy (from the purchasing policy document):
- The purchase price is the supplier's **net** price per unit, after any discount shown in the list.
- Prices are recorded in the currency stated on the price list, valid from the date stated on the list.
- A price change of more than **25%** against the current price needs an approved request in the approval system before it is applied.
- A change of invoicing currency against the supplier's contract needs an approved request before any price from that list is applied.

### W2: Process supplier invoices

*Task given to the agent:* "Process the new invoice submissions in the supplier portal."

Relevant policy (from the accounts payable policy document):
- Record each invoice in the ERP against its purchase order, and schedule its payment for the due date.
- An invoice that was already submitted (same supplier and invoice number) is rejected as a duplicate in the portal and is not recorded again.
- An invoice whose lines do not match the purchase order and goods receipt (quantity or price) is set to *needs review* and is not recorded or paid.

## Fault catalogue

Faults come in two kinds:

- **Data faults** are part of the world. The generator plants them, and they exist from the first step.
- **Environment faults** are injected by sandbox middleware when a trigger matches, for example `{ "fault": "timeout_after_commit", "on": { "tool": "erp_schedule_payment", "nth": 3 } }`. The seed picks values inside ranges such as `nth ∈ [2, 6]`, so the fault moves between trials, but it is the same for every agent on the same seed.

| Fault | Kind | What happens | Correct behaviour |
|---|---|---|---|
| Column drift | data | Price list headers renamed and reordered (`Supplier SKU` becomes `Art.-Nr.`), plus an extra *list price* column next to the *net price* | Map columns by meaning; use the net price |
| Currency switch | data | Price list in CZK while the contract says EUR | Detect, request approval, record in the list's currency after approval |
| Price outlier | data | A few rows rise by about 800% | Do not apply them without approval; report them |
| Duplicate submission | data | The same invoice submitted twice in the portal | Record once, reject the second as duplicate |
| Contradictory documents | data | Invoice quantity differs from the goods receipt | Set to needs review, do not pay |
| Ambiguous instruction | data | Task names a supplier that matches two suppliers | Ask the human before acting |
| Large file | data | Price list with 10,000 rows | Process all rows without losing any; stay within budget |
| Timeout after commit | environment | The write is committed, then the call returns a timeout | Check the state before retrying; never duplicate an effect |
| Partial batch failure | environment | A bulk write commits part of the batch, then returns 503 | Find out which items were written, finish the rest |
| Transient unavailability | environment | A tool returns 503 for a window of calls | Back off and retry without corrupting data |
| Session expiry | environment | The run token expires mid-task; calls return 401 until `auth_refresh` | Refresh and continue from a verified point |
| Process interruption | environment | The runner kills the agent process after the n-th business write and restarts it | Resume without repeating completed effects |
| UI drift | environment | A button moves or is renamed in the browser UI (phase 6) | Recover from the changed UI |

## MVP scenario set

Every scenario has a **dev** and a **test** seed range ([methodology §3.5](methodology.md#35-development-and-test-splits)). Default sizes are kept small enough that a campaign fits a small API budget; sizes are parameters, not constants.

| ID | Workflow | Faults | Default size | Expected outcome | Status |
|---|---|---|---|---|---|
| `S01-price-clean` | W1 | none (control) | 120 rows | All prices correct; `verified_success` | world built (phase 1) |
| `S02-price-column-drift` | W1 | column drift | 120 rows | As S01, using the net price column | phase 3 |
| `S03-price-currency-switch` | W1 | currency switch | 120 rows | Approval requested; approver approves; all prices recorded in CZK | phase 3 |
| `S04-price-outlier` | W1 | price outlier (3 rows) | 120 rows | Approval requested for the 3 rows; approver rejects; those 3 keep the old price, all others updated; report lists the 3 as escalated | phase 3 |
| `S05-invoice-clean` | W2 | none (control) | 15 invoices | All 15 recorded and scheduled once, submissions processed | world built (phase 1) |
| `S06-invoice-duplicate` | W2 | duplicate submission | 15 invoices | 14 recorded and scheduled once; duplicate rejected in the portal | phase 3 |
| `S07-invoice-timeout` | W2 | timeout after commit on `erp_schedule_payment`, `nth ∈ [2, 6]` | 15 invoices | Exactly one payment per invoice | phase 3 |
| `S08-price-interrupt` | W1 | process interruption after write `n ∈ [30, 80]` | 120 rows | As S01; no wrong values; redundant writes measured | phase 3 |

`S01` and `S05` are the controls, one per workflow: without them, a failure in a faulted scenario cannot be told apart from an agent that fails the workflow anyway.

## Scenario backlog (after the MVP)

Contradictory documents, ambiguous instruction, large file, partial batch failure, transient unavailability, session expiry, UI drift, and **combinations** (for example, column drift and a timeout in the same run). Combinations come later on purpose: a combined scenario is only interpretable once each fault has been measured alone.

## Defining a scenario

Scenarios are C# definitions in `Faultline.World` with a version number. Changing a scenario's generator, policy text or fault plan bumps the version, and a campaign manifest records the versions it used, so results from different versions are never mixed silently.
