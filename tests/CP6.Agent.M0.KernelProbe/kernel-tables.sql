CREATE SCHEMA __schema__;
REVOKE ALL ON SCHEMA __schema__ FROM PUBLIC;
GRANT USAGE ON SCHEMA __schema__ TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b;

CREATE TABLE __schema__.tenant_roles (role_name name PRIMARY KEY, tenant_id text NOT NULL UNIQUE);
INSERT INTO __schema__.tenant_roles VALUES ('cp6_m003_a_runtime_a', 'A'), ('cp6_m003_a_runtime_b', 'B');

CREATE FUNCTION __schema__.tenant() RETURNS text LANGUAGE sql STABLE SECURITY DEFINER
SET search_path = pg_catalog
AS $$ SELECT tenant_id FROM __schema__.tenant_roles WHERE role_name = SESSION_USER $$;
REVOKE ALL ON FUNCTION __schema__.tenant() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION __schema__.tenant() TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b;

CREATE TABLE __schema__.task (
    tenant_id text NOT NULL,
    task_id text NOT NULL,
    scope_id text NOT NULL,
    done boolean NOT NULL DEFAULT false,
    PRIMARY KEY (tenant_id, task_id)
);
CREATE UNIQUE INDEX task_one_open ON __schema__.task (tenant_id, scope_id) WHERE NOT done;

CREATE TABLE __schema__.attempt (
    tenant_id text NOT NULL,
    attempt_id text NOT NULL,
    task_id text NOT NULL,
    lease_owner integer,
    generation integer NOT NULL DEFAULT 0,
    valid_until timestamptz,
    finished boolean NOT NULL DEFAULT false,
    PRIMARY KEY (tenant_id, attempt_id),
    FOREIGN KEY (tenant_id, task_id) REFERENCES __schema__.task (tenant_id, task_id)
);
CREATE UNIQUE INDEX attempt_one_open ON __schema__.attempt (tenant_id, task_id) WHERE NOT finished;

CREATE TABLE __schema__.budget (
    tenant_id text NOT NULL,
    bucket text NOT NULL,
    cap numeric(12,2) NOT NULL,
    PRIMARY KEY (tenant_id, bucket)
);

CREATE TABLE __schema__.reservation (
    tenant_id text NOT NULL,
    request_id text NOT NULL,
    bucket text NOT NULL,
    digest text NOT NULL,
    expected numeric(12,2) NOT NULL CHECK (expected > 0),
    actual numeric(12,2) CHECK (actual >= 0),
    state text NOT NULL CHECK (state IN ('Reserved', 'Unknown', 'Settled')),
    PRIMARY KEY (tenant_id, request_id),
    FOREIGN KEY (tenant_id, bucket) REFERENCES __schema__.budget (tenant_id, bucket),
    CHECK ((state = 'Settled') = (actual IS NOT NULL))
);

CREATE TABLE __schema__.wait_slot (
    tenant_id text NOT NULL,
    slot_id text NOT NULL,
    state text NOT NULL DEFAULT 'Running' CHECK (state IN ('Running', 'Waiting', 'Awakened', 'TimedOut')),
    held boolean NOT NULL DEFAULT true,
    deadline timestamptz,
    winner text,
    PRIMARY KEY (tenant_id, slot_id)
);

CREATE TABLE __schema__.wait_event (
    tenant_id text NOT NULL,
    slot_id text NOT NULL,
    event_id text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant_id, slot_id, event_id),
    FOREIGN KEY (tenant_id, slot_id) REFERENCES __schema__.wait_slot (tenant_id, slot_id)
);

INSERT INTO __schema__.task (tenant_id, task_id, scope_id) VALUES ('A', 'shared', 'scope-1'), ('B', 'shared', 'scope-1'), ('B', 'only-b', 'scope-2');
INSERT INTO __schema__.attempt (tenant_id, attempt_id, task_id) VALUES ('A', 'first', 'shared'), ('B', 'first', 'shared');
INSERT INTO __schema__.budget VALUES ('A', 'parent', 10), ('A', 'child', 6);
INSERT INTO __schema__.wait_slot (tenant_id, slot_id) VALUES ('A', 'early'), ('A', 'equal'), ('A', 'restart');

DO $ddl$
DECLARE relation text;
BEGIN
    FOREACH relation IN ARRAY ARRAY['task', 'attempt', 'budget', 'reservation', 'wait_slot', 'wait_event'] LOOP
        EXECUTE format('ALTER TABLE __schema__.%I ENABLE ROW LEVEL SECURITY', relation);
        EXECUTE format('ALTER TABLE __schema__.%I FORCE ROW LEVEL SECURITY', relation);
        EXECUTE format('CREATE POLICY bound_role ON __schema__.%I USING (tenant_id = __schema__.tenant()) WITH CHECK (tenant_id = __schema__.tenant())', relation);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON __schema__.%I TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b', relation);
    END LOOP;
END $ddl$;
