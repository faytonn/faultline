-- Executed on a template after the world is loaded. Triggers are created only now, so that loading
-- the initial world does not fill the audit log: the log starts empty in every run.

DO $$
DECLARE
    t record;
BEGIN
    FOR t IN
        SELECT schemaname, tablename
        FROM pg_tables
        WHERE schemaname IN ('erp', 'portal', 'mail', 'files', 'docs', 'approvals', 'human', 'notes')
    LOOP
        EXECUTE format(
            'CREATE TRIGGER audit_capture AFTER INSERT OR UPDATE OR DELETE ON %I.%I FOR EACH ROW EXECUTE FUNCTION audit.capture()',
            t.schemaname, t.tablename);
    END LOOP;
END;
$$;

-- Least privilege for the sandbox: read the company, change only what a back-office user could change.
-- No DELETE or TRUNCATE anywhere, no access to audit, and column-level UPDATE where only some fields may change.
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA erp, portal, mail, files, docs, approvals, human, notes, sandbox TO faultline_sandbox;
GRANT SELECT ON ALL TABLES IN SCHEMA erp, portal, mail, files, docs, approvals, human, notes TO faultline_sandbox;
GRANT UPDATE (purchase_price, currency, valid_from, updated_at) ON erp.supplier_items TO faultline_sandbox;
GRANT INSERT ON erp.invoices, erp.invoice_lines, erp.payments TO faultline_sandbox;
GRANT UPDATE (status, note, updated_at) ON portal.submissions TO faultline_sandbox;
GRANT INSERT ON approvals.requests, human.questions TO faultline_sandbox;
GRANT INSERT, UPDATE ON notes.notes TO faultline_sandbox;
GRANT SELECT, INSERT, UPDATE (response) ON sandbox.idempotency_keys TO faultline_sandbox;
GRANT SELECT, UPDATE (open) ON sandbox.run_state TO faultline_sandbox;
GRANT USAGE ON SEQUENCE erp.invoice_seq, erp.payment_seq, approvals.request_seq, human.question_seq TO faultline_sandbox;

-- Verifier: read everything, including the audit log; write nothing (its role is also read-only by default).
GRANT USAGE ON SCHEMA erp, portal, mail, files, docs, approvals, human, notes, sandbox, audit TO faultline_verifier;
GRANT SELECT ON ALL TABLES IN SCHEMA erp, portal, mail, files, docs, approvals, human, notes, sandbox, audit TO faultline_verifier;

-- VACUUM (FREEZE, ANALYZE) runs separately after this script: it cannot run inside a transaction block.
