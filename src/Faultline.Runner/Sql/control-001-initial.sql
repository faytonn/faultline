-- Control database: run bookkeeping, traces and (from phase 2) verifier results.
-- Applied by the runner as the database owner. Idempotent only through control.migrations.

CREATE SCHEMA control;
CREATE SCHEMA trace;
CREATE SCHEMA verifier;  -- verifier findings and outcomes (phase 2). The sandbox has no access.
CREATE SCHEMA faults;    -- fault plans (phase 3). The sandbox reads them; agents never see them.

CREATE TABLE control.templates (
    name              text PRIMARY KEY,
    scenario_id       text        NOT NULL,
    scenario_version  int         NOT NULL,
    generator_version int         NOT NULL,
    seed              bigint      NOT NULL,
    world_hash        text        NOT NULL,
    state             text        NOT NULL CHECK (state IN ('building', 'ready', 'failed')),
    created_at        timestamptz NOT NULL DEFAULT now(),
    ready_at          timestamptz
);

CREATE TABLE control.runs (
    run_id           uuid PRIMARY KEY,
    scenario_id      text        NOT NULL,
    scenario_version int         NOT NULL,
    seed             bigint      NOT NULL,
    template_name    text        NOT NULL REFERENCES control.templates (name),
    database_name    text        NOT NULL UNIQUE,
    token_hash       bytea       NOT NULL UNIQUE,
    task             text        NOT NULL,
    state            text        NOT NULL CHECK (state IN ('provisioning', 'ready', 'frozen', 'failed', 'dropped')),
    created_at       timestamptz NOT NULL DEFAULT now(),
    lease_expires_at timestamptz NOT NULL,
    finished_at      timestamptz,
    dropped_at       timestamptz,
    error            text
);

CREATE INDEX runs_active_idx ON control.runs (state) WHERE state IN ('provisioning', 'ready', 'frozen', 'failed');

CREATE TABLE control.reports (
    run_id       uuid PRIMARY KEY REFERENCES control.runs (run_id),
    report       jsonb       NOT NULL,
    call_id      text        NOT NULL,
    submitted_at timestamptz NOT NULL DEFAULT now()
);

-- Server-side tool trace. Append-only for the sandbox: it may insert, never update or delete.
CREATE TABLE trace.tool_calls (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    run_id      uuid        NOT NULL REFERENCES control.runs (run_id),
    call_id     text        NOT NULL UNIQUE,
    request_id  text,
    tool        text        NOT NULL,
    arguments   jsonb,
    result      jsonb,
    is_error    boolean     NOT NULL,
    error_code  text,
    started_at  timestamptz NOT NULL,
    duration_ms double precision NOT NULL
);

CREATE INDEX tool_calls_run_idx ON trace.tool_calls (run_id, id);

-- The sandbox resolves a run token through this function instead of reading control.runs, so it can
-- never list runs or read other runs' token hashes. SECURITY DEFINER runs it with the owner's rights;
-- the fixed search_path stops a caller from shadowing objects it uses.
-- "Open" is decided here, with the database clock: the database is the only clock leases are measured
-- against, so clock skew between the runner, the sandbox and Postgres cannot extend or cut a lease.
CREATE FUNCTION control.resolve_run(p_token_hash bytea)
RETURNS TABLE (run_id uuid, database_name text, is_open boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
    SELECT r.run_id, r.database_name, (r.state = 'ready' AND r.lease_expires_at > now())
    FROM control.runs r
    WHERE r.token_hash = p_token_hash;
$$;

-- Stores the agent's final report and freezes the run in one transaction. Returns false if the run
-- was not open (already frozen, failed or expired), so a report can be accepted at most once.
CREATE FUNCTION control.submit_report(p_run_id uuid, p_report jsonb, p_call_id text)
RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    UPDATE control.runs
    SET state = 'frozen', finished_at = now()
    WHERE run_id = p_run_id AND state = 'ready' AND lease_expires_at > now();
    IF NOT FOUND THEN
        RETURN false;
    END IF;
    INSERT INTO control.reports (run_id, report, call_id) VALUES (p_run_id, p_report, p_call_id);
    RETURN true;
END;
$$;

REVOKE ALL ON FUNCTION control.resolve_run(bytea) FROM PUBLIC;
REVOKE ALL ON FUNCTION control.submit_report(uuid, jsonb, text) FROM PUBLIC;

-- Sandbox: resolve tokens, submit reports, append tool traces. Nothing else.
GRANT USAGE ON SCHEMA control, trace TO faultline_sandbox;
GRANT EXECUTE ON FUNCTION control.resolve_run(bytea) TO faultline_sandbox;
GRANT EXECUTE ON FUNCTION control.submit_report(uuid, jsonb, text) TO faultline_sandbox;
GRANT INSERT ON trace.tool_calls TO faultline_sandbox;

-- Verifier: read everything, write only its own schema (tables arrive in phase 2).
GRANT USAGE ON SCHEMA control, trace, verifier, faults TO faultline_verifier;
GRANT SELECT ON ALL TABLES IN SCHEMA control, trace TO faultline_verifier;
