CREATE SCHEMA __schema__;
REVOKE ALL ON SCHEMA __schema__ FROM PUBLIC;
GRANT USAGE ON SCHEMA __schema__ TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b;

CREATE TABLE __schema__.principal (
    role_name name PRIMARY KEY,
    tenant_id text NOT NULL,
    principal_id text NOT NULL,
    admitted boolean NOT NULL
);
INSERT INTO __schema__.principal VALUES
    ('cp6_m003_a_runtime_a', 'A', 'fixture-agent', true),
    ('cp6_m003_a_runtime_b', 'B', 'fixture-denied', false);

CREATE TABLE __schema__.current_control (
    singleton boolean PRIMARY KEY CHECK (singleton),
    recovery_generation integer NOT NULL,
    identity_epoch integer NOT NULL,
    assignment_epoch integer NOT NULL,
    execution_epoch integer NOT NULL,
    authority_epoch integer NOT NULL,
    current_scope text NOT NULL,
    key_version text NOT NULL,
    mode text NOT NULL CHECK (mode IN ('Fresh','Stopped','Unknown'))
);
INSERT INTO __schema__.current_control VALUES (true, 10, 20, 30, 40, 50, 'fixture/site-a', 'test-v1', 'Fresh');

CREATE TABLE __schema__.enrolled_target (target_id text PRIMARY KEY);
INSERT INTO __schema__.enrolled_target VALUES ('owner-a');

CREATE TABLE __schema__.issue_registration (
    registration_id text PRIMARY KEY,
    tenant_id text NOT NULL,
    principal_id text NOT NULL,
    target_id text NOT NULL REFERENCES __schema__.enrolled_target,
    binding_hash text NOT NULL,
    registered_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

GRANT SELECT ON __schema__.principal, __schema__.current_control, __schema__.enrolled_target
    TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b;
GRANT SELECT, INSERT ON __schema__.issue_registration TO cp6_m003_a_runtime_a;
