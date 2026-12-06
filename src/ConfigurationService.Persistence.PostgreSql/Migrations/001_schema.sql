-- PostgreSQL 15+ (NULLS NOT DISTINCT). Forward-only. All PostgreSQL-specific features live here and in the provider.
CREATE EXTENSION IF NOT EXISTS citext;
CREATE SCHEMA IF NOT EXISTS config;

CREATE TABLE config.tenant (
    id              uuid PRIMARY KEY,
    keycloak_org_id uuid NOT NULL UNIQUE,
    alias           text NOT NULL,
    display_name    text NOT NULL,
    active          boolean NOT NULL DEFAULT true
);

CREATE TABLE config.application (
    id                uuid PRIMARY KEY,
    keycloak_client_id text NOT NULL UNIQUE,
    display_name      text NOT NULL,
    active            boolean NOT NULL DEFAULT true
);

CREATE TABLE config.service_account (
    id                uuid PRIMARY KEY,
    keycloak_client_id text NOT NULL UNIQUE,
    application_id    uuid NOT NULL REFERENCES config.application(id),
    tenant_id         uuid NOT NULL REFERENCES config.tenant(id),
    active            boolean NOT NULL DEFAULT true
);
-- One active service account per application-tenant pair.
CREATE UNIQUE INDEX ux_service_account_active_pair
    ON config.service_account (application_id, tenant_id) WHERE active;

CREATE TABLE config.key_definition (
    id            uuid PRIMARY KEY,
    name          citext NOT NULL UNIQUE,
    value_type    text NOT NULL CHECK (value_type IN ('text','number','boolean','list','json')),
    element_type  text NULL CHECK (element_type IN ('text','number','boolean')),
    validation    jsonb NOT NULL DEFAULT '{}'::jsonb,
    user_editable boolean NOT NULL DEFAULT false,
    retired_utc   timestamptz NULL,
    row_version   bigint NOT NULL,
    CHECK ((value_type = 'list') = (element_type IS NOT NULL))
);

CREATE TABLE config.scoped_value (
    id             uuid PRIMARY KEY,
    definition_id  uuid NOT NULL REFERENCES config.key_definition(id),
    scope_kind     smallint NOT NULL,
    tenant_id      uuid NULL REFERENCES config.tenant(id),
    application_id uuid NULL REFERENCES config.application(id),
    value          jsonb NOT NULL,
    row_version    bigint NOT NULL,
    updated_utc    timestamptz NOT NULL,
    updated_by     text NOT NULL,
    -- invalid scope combinations are rejected by the store, not only by code
    CONSTRAINT ck_scoped_value_scope CHECK (
        (scope_kind = 1 AND tenant_id IS NOT NULL AND application_id IS NOT NULL) OR
        (scope_kind = 2 AND tenant_id IS NOT NULL AND application_id IS NULL) OR
        (scope_kind = 3 AND tenant_id IS NULL AND application_id IS NOT NULL) OR
        (scope_kind = 4 AND tenant_id IS NULL AND application_id IS NULL))
);
-- No duplicate value at any scope (global has both ids NULL, hence NULLS NOT DISTINCT).
ALTER TABLE config.scoped_value
    ADD CONSTRAINT ux_scoped_value_scope UNIQUE NULLS NOT DISTINCT (definition_id, tenant_id, application_id);
CREATE INDEX ix_scoped_value_lookup ON config.scoped_value (tenant_id, application_id, definition_id);
CREATE INDEX ix_scoped_value_application ON config.scoped_value (application_id);

CREATE TABLE config.shared_grant (
    id               uuid PRIMARY KEY,
    definition_id    uuid NOT NULL REFERENCES config.key_definition(id),
    scope_kind       smallint NOT NULL CHECK (scope_kind IN (2,3,4)),
    tenant_id        uuid NULL REFERENCES config.tenant(id),
    application_id   uuid NULL REFERENCES config.application(id),
    role_type        text NOT NULL CHECK (role_type IN ('realm','client')),
    role_client_id   text NULL,
    role_name        text NOT NULL,
    CONSTRAINT ck_shared_grant_scope CHECK (
        (scope_kind = 2 AND tenant_id IS NOT NULL AND application_id IS NULL) OR
        (scope_kind = 3 AND tenant_id IS NULL AND application_id IS NOT NULL) OR
        (scope_kind = 4 AND tenant_id IS NULL AND application_id IS NULL)),
    CONSTRAINT ck_shared_grant_role CHECK ((role_type = 'client') = (role_client_id IS NOT NULL)),
    CONSTRAINT ux_shared_grant UNIQUE NULLS NOT DISTINCT
        (definition_id, scope_kind, tenant_id, application_id, role_type, role_client_id, role_name)
);

CREATE TABLE config.config_revision (
    id       smallint PRIMARY KEY CHECK (id = 1),
    revision bigint NOT NULL,
    epoch    uuid NOT NULL
);
INSERT INTO config.config_revision (id, revision, epoch) VALUES (1, 0, gen_random_uuid());

-- History. Holds no FK to live data that pruning could touch; references to other change sets are informational
-- and may dangle after pruning (no UPDATE is possible, so no ON DELETE SET NULL).
CREATE TABLE config.change_set (
    id                        uuid PRIMARY KEY,
    revision                  bigint NOT NULL UNIQUE,
    actor_sub                 text NOT NULL,
    actor_display             text NOT NULL DEFAULT '',
    created_utc               timestamptz NOT NULL,
    kind                      text NOT NULL CHECK (kind IN ('edit','rollback')),
    note                      text NULL,
    rollback_of_change_set_id uuid NULL,
    rollback_mode             text NULL CHECK (rollback_mode IN ('key','group')),
    CHECK ((kind = 'rollback') = (rollback_of_change_set_id IS NOT NULL))
);
CREATE INDEX ix_change_set_created ON config.change_set (created_utc);

CREATE TABLE config.change_operation (
    id                   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    change_set_id        uuid NOT NULL REFERENCES config.change_set(id) ON DELETE CASCADE,
    ordinal              integer NOT NULL,
    target_kind          text NOT NULL CHECK (target_kind IN ('value','definition','grant')),
    definition_id        uuid NOT NULL,
    scope_kind           smallint NULL,
    tenant_id            uuid NULL,
    application_id       uuid NULL,
    op                   text NOT NULL CHECK (op IN ('create','update','delete')),
    before_exists        boolean NOT NULL,
    before               jsonb NULL,
    after_exists         boolean NOT NULL,
    after                jsonb NULL,
    source_operation_id  bigint NULL,
    UNIQUE (change_set_id, ordinal)
);
CREATE INDEX ix_change_operation_definition ON config.change_operation (definition_id, change_set_id);

-- Immutability: nobody can UPDATE history rows, whatever their grants.
CREATE FUNCTION config.forbid_history_update() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'config history is immutable' USING ERRCODE = 'insufficient_privilege';
END $$;
CREATE TRIGGER trg_change_set_no_update BEFORE UPDATE ON config.change_set
    FOR EACH ROW EXECUTE FUNCTION config.forbid_history_update();
CREATE TRIGGER trg_change_operation_no_update BEFORE UPDATE ON config.change_operation
    FOR EACH ROW EXECUTE FUNCTION config.forbid_history_update();
