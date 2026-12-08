CREATE SCHEMA __schema__;
REVOKE ALL ON SCHEMA __schema__ FROM PUBLIC;
GRANT USAGE ON SCHEMA __schema__ TO cp6_m003_a_runtime_a;

CREATE TABLE __schema__.intent_key (
    tenant_id text NOT NULL,
    owner_id text NOT NULL,
    intent_id text NOT NULL,
    digest bytea NOT NULL,
    PRIMARY KEY (tenant_id, owner_id, intent_id)
);

CREATE TABLE __schema__.intent_round (
    tenant_id text NOT NULL,
    owner_id text NOT NULL,
    intent_id text NOT NULL,
    round_no integer NOT NULL CHECK (round_no > 0),
    state text NOT NULL CHECK (state IN ('DispatchRegistered','OutcomeUnknown','Committed','NoEffectConfirmed','ClosedNoEffect')),
    sealed boolean NOT NULL DEFAULT false,
    PRIMARY KEY (tenant_id, owner_id, intent_id, round_no),
    FOREIGN KEY (tenant_id, owner_id, intent_id) REFERENCES __schema__.intent_key
);

CREATE TABLE __schema__.owner_effect (
    tenant_id text NOT NULL,
    owner_id text NOT NULL,
    intent_id text NOT NULL,
    round_no integer NOT NULL,
    body bytea NOT NULL,
    PRIMARY KEY (tenant_id, owner_id, intent_id),
    FOREIGN KEY (tenant_id, owner_id, intent_id, round_no) REFERENCES __schema__.intent_round
);

CREATE TABLE __schema__.owner_receipt (
    tenant_id text NOT NULL,
    owner_id text NOT NULL,
    intent_id text NOT NULL,
    round_no integer NOT NULL,
    receipt bytea NOT NULL,
    PRIMARY KEY (tenant_id, owner_id, intent_id),
    FOREIGN KEY (tenant_id, owner_id, intent_id) REFERENCES __schema__.owner_effect,
    FOREIGN KEY (tenant_id, owner_id, intent_id, round_no) REFERENCES __schema__.intent_round
);

CREATE TABLE __schema__.actual_http (method text NOT NULL CHECK (method IN ('POST','GET')));

GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA __schema__ TO cp6_m003_a_runtime_a;
