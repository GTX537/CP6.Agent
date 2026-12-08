CREATE SCHEMA __schema__;
REVOKE ALL ON SCHEMA __schema__ FROM PUBLIC;
GRANT USAGE ON SCHEMA __schema__ TO cp6_m003_a_anchor;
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
GRANT SELECT, INSERT, UPDATE, DELETE ON __schema__.current_control TO cp6_m003_a_anchor;
