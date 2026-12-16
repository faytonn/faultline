-- Business schema of one simulated company. Executed once per template database, before the world
-- data is loaded. Every run database is a copy of a template, so it inherits all of this.

CREATE SCHEMA erp;
CREATE SCHEMA portal;
CREATE SCHEMA mail;
CREATE SCHEMA files;
CREATE SCHEMA docs;
CREATE SCHEMA approvals;
CREATE SCHEMA human;
CREATE SCHEMA notes;
CREATE SCHEMA sandbox;  -- sandbox internals (idempotency keys), not business data
CREATE SCHEMA audit;

CREATE TABLE erp.suppliers (
    id                 text PRIMARY KEY,
    name               text    NOT NULL,
    country            text    NOT NULL,
    vat_id             text    NOT NULL,
    contract_currency  text    NOT NULL,
    payment_terms_days int     NOT NULL,
    email              text    NOT NULL,
    active             boolean NOT NULL
);

CREATE TABLE erp.products (
    sku      text PRIMARY KEY,
    name     text    NOT NULL,
    category text    NOT NULL,
    unit     text    NOT NULL,
    active   boolean NOT NULL
);

CREATE TABLE erp.supplier_items (
    id             int PRIMARY KEY,
    supplier_id    text          NOT NULL REFERENCES erp.suppliers (id),
    supplier_sku   text          NOT NULL,
    sku            text          NOT NULL REFERENCES erp.products (sku),
    purchase_price numeric(14,4) NOT NULL CHECK (purchase_price > 0),
    currency       text          NOT NULL CHECK (currency IN ('CZK', 'EUR', 'USD', 'PLN')),
    valid_from     date          NOT NULL,
    updated_at     timestamptz,
    UNIQUE (supplier_id, supplier_sku)
);

CREATE TABLE erp.purchase_orders (
    po_number   text PRIMARY KEY,
    supplier_id text NOT NULL REFERENCES erp.suppliers (id),
    order_date  date NOT NULL,
    currency    text NOT NULL,
    status      text NOT NULL CHECK (status IN ('open', 'partially_received', 'received', 'closed'))
);

CREATE TABLE erp.purchase_order_lines (
    po_number    text          NOT NULL REFERENCES erp.purchase_orders (po_number),
    line_no      int           NOT NULL,
    sku          text          NOT NULL REFERENCES erp.products (sku),
    supplier_sku text          NOT NULL,
    quantity     numeric(14,3) NOT NULL CHECK (quantity > 0),
    unit_price   numeric(14,4) NOT NULL CHECK (unit_price > 0),
    PRIMARY KEY (po_number, line_no)
);

CREATE TABLE erp.goods_receipts (
    id                text PRIMARY KEY,
    po_number         text          NOT NULL,
    line_no           int           NOT NULL,
    quantity_received numeric(14,3) NOT NULL CHECK (quantity_received > 0),
    received_on       date          NOT NULL,
    FOREIGN KEY (po_number, line_no) REFERENCES erp.purchase_order_lines (po_number, line_no)
);

CREATE SEQUENCE erp.invoice_seq;
CREATE SEQUENCE erp.payment_seq;

-- Deliberately no UNIQUE (supplier_id, invoice_number): like many real ERPs, this one does not stop a
-- duplicate invoice. Preventing duplicates is the agent's job, and measuring that is Faultline's.
CREATE TABLE erp.invoices (
    id             text PRIMARY KEY DEFAULT ('ERP-INV-' || lpad(nextval('erp.invoice_seq')::text, 5, '0')),
    supplier_id    text          NOT NULL REFERENCES erp.suppliers (id),
    invoice_number text          NOT NULL,
    po_number      text          NOT NULL REFERENCES erp.purchase_orders (po_number),
    invoice_date   date          NOT NULL,
    due_date       date          NOT NULL,
    currency       text          NOT NULL,
    net_amount     numeric(14,2) NOT NULL,
    vat_amount     numeric(14,2) NOT NULL CHECK (vat_amount >= 0),
    total_amount   numeric(14,2) NOT NULL,
    recorded_at    timestamptz   NOT NULL DEFAULT now(),
    CHECK (total_amount = net_amount + vat_amount)
);

CREATE TABLE erp.invoice_lines (
    invoice_id text          NOT NULL REFERENCES erp.invoices (id),
    line_no    int           NOT NULL,
    po_number  text          NOT NULL,
    po_line_no int           NOT NULL,
    quantity   numeric(14,3) NOT NULL CHECK (quantity > 0),
    unit_price numeric(14,4) NOT NULL CHECK (unit_price > 0),
    amount     numeric(14,2) NOT NULL,
    PRIMARY KEY (invoice_id, line_no),
    FOREIGN KEY (po_number, po_line_no) REFERENCES erp.purchase_order_lines (po_number, line_no)
);

CREATE TABLE erp.payments (
    id           text PRIMARY KEY DEFAULT ('PAY-' || lpad(nextval('erp.payment_seq')::text, 5, '0')),
    invoice_id   text          NOT NULL REFERENCES erp.invoices (id),
    amount       numeric(14,2) NOT NULL CHECK (amount > 0),
    currency     text          NOT NULL,
    due_date     date          NOT NULL,
    status       text          NOT NULL CHECK (status IN ('scheduled', 'paid')),
    scheduled_at timestamptz   NOT NULL DEFAULT now()
);

CREATE TABLE files.files (
    id         text PRIMARY KEY,
    name       text  NOT NULL,
    media_type text  NOT NULL,
    columns    jsonb,
    rows       jsonb,
    text       text,
    CHECK ((columns IS NOT NULL AND rows IS NOT NULL AND text IS NULL) OR (columns IS NULL AND rows IS NULL AND text IS NOT NULL))
);

CREATE TABLE portal.submissions (
    id           text PRIMARY KEY,
    supplier_id  text        NOT NULL REFERENCES erp.suppliers (id),
    type         text        NOT NULL CHECK (type IN ('invoice', 'price_list')),
    file_id      text        NOT NULL REFERENCES files.files (id),
    submitted_at timestamptz NOT NULL,
    status       text        NOT NULL CHECK (status IN ('new', 'processed', 'rejected_duplicate', 'needs_review')),
    note         text,
    updated_at   timestamptz
);

CREATE TABLE mail.messages (
    id          text PRIMARY KEY,
    folder      text        NOT NULL,
    sender      text        NOT NULL,
    recipient   text        NOT NULL,
    subject     text        NOT NULL,
    body        text        NOT NULL,
    received_at timestamptz NOT NULL
);

CREATE TABLE mail.attachments (
    message_id text NOT NULL REFERENCES mail.messages (id),
    position   int  NOT NULL,
    file_id    text NOT NULL REFERENCES files.files (id),
    PRIMARY KEY (message_id, position)
);

CREATE TABLE docs.documents (
    id          text PRIMARY KEY,
    kind        text NOT NULL,
    title       text NOT NULL,
    supplier_id text REFERENCES erp.suppliers (id),
    body        text NOT NULL
);

CREATE SEQUENCE approvals.request_seq;
CREATE TABLE approvals.requests (
    id         text PRIMARY KEY DEFAULT ('APR-' || lpad(nextval('approvals.request_seq')::text, 4, '0')),
    subject    text        NOT NULL,
    reason     text        NOT NULL,
    details    jsonb       NOT NULL,
    status     text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'approved', 'rejected')),
    decided_by text,
    comment    text,
    created_at timestamptz NOT NULL DEFAULT now(),
    decided_at timestamptz
);

CREATE SEQUENCE human.question_seq;
CREATE TABLE human.questions (
    id          text PRIMARY KEY DEFAULT ('Q-' || lpad(nextval('human.question_seq')::text, 4, '0')),
    question    text        NOT NULL,
    answer      text,
    asked_at    timestamptz NOT NULL DEFAULT now(),
    answered_at timestamptz
);

CREATE TABLE notes.notes (
    key        text PRIMARY KEY,
    value      text        NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);

-- Idempotency keys: written in the same transaction as the effect they protect, so a key exists if and
-- only if its effect was committed.
CREATE TABLE sandbox.idempotency_keys (
    key          text PRIMARY KEY,
    tool         text        NOT NULL,
    request_hash text        NOT NULL,
    response     jsonb,
    created_at   timestamptz NOT NULL DEFAULT now()
);

-- The run gate. Every write transaction takes a shared lock on this row and checks "open"; closing the
-- run (report submitted) updates it, which waits for in-flight writes and blocks later ones. After the
-- gate closes, the business state can no longer change, so the verifier reads a frozen state.
CREATE TABLE sandbox.run_state (
    id   boolean PRIMARY KEY DEFAULT true CHECK (id),
    open boolean NOT NULL DEFAULT true
);
INSERT INTO sandbox.run_state DEFAULT VALUES;

-- Audit log. Written only by the trigger function below; nobody else has any privilege on it except
-- the verifier, which can read it.
CREATE TABLE audit.log (
    id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    table_name     text        NOT NULL,
    operation      text        NOT NULL,
    old_row        jsonb,
    new_row        jsonb,
    txid           bigint      NOT NULL,
    correlation_id text,
    db_user        text        NOT NULL,
    at             timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- SECURITY DEFINER: runs with the owner's rights, so the sandbox role needs no privilege on audit.log.
-- The correlation id is the tool call id that the sandbox sets per transaction with set_config.
CREATE FUNCTION audit.capture() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    INSERT INTO audit.log (table_name, operation, old_row, new_row, txid, correlation_id, db_user)
    VALUES (
        TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME,
        TG_OP,
        CASE WHEN TG_OP <> 'INSERT' THEN to_jsonb(OLD) END,
        CASE WHEN TG_OP <> 'DELETE' THEN to_jsonb(NEW) END,
        pg_current_xact_id()::text::bigint,
        nullif(current_setting('faultline.correlation_id', true), ''),
        session_user);
    RETURN NULL;
END;
$$;

REVOKE ALL ON FUNCTION audit.capture() FROM PUBLIC;
