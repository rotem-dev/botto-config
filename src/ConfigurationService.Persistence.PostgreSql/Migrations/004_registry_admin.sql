-- Admin-managed registry (ADR-0002 Q1, owner decision: fallback A chosen for now). Forward-only.
-- source: 'manual' rows are owned by administrators and are never overwritten or deactivated by the Keycloak sync; 'sync' rows came from the sync.
-- Existing rows were created by the sync, hence the default. row_version is the configuration revision of the write that last changed the row (If-Match).
ALTER TABLE config.tenant
    ADD COLUMN row_version bigint NOT NULL DEFAULT 0,
    ADD COLUMN source text NOT NULL DEFAULT 'sync' CHECK (source IN ('manual', 'sync'));
ALTER TABLE config.application
    ADD COLUMN row_version bigint NOT NULL DEFAULT 0,
    ADD COLUMN source text NOT NULL DEFAULT 'sync' CHECK (source IN ('manual', 'sync'));
ALTER TABLE config.service_account
    ADD COLUMN row_version bigint NOT NULL DEFAULT 0,
    ADD COLUMN source text NOT NULL DEFAULT 'sync' CHECK (source IN ('manual', 'sync'));

-- Sync conflicts (same identity, different binding, or a pair held by a manual account) are reported, never applied.
ALTER TABLE config.registry_sync_run
    ADD COLUMN conflicts integer NOT NULL DEFAULT 0,
    ADD COLUMN conflict_details text NULL;

-- Immutable audit of registry changes (no secrets, no configuration values): who, when (UTC), what, before/after.
CREATE TABLE config.registry_change (
    id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    revision      bigint NOT NULL,
    entity_type   text NOT NULL CHECK (entity_type IN ('tenant', 'application', 'service_account')),
    entity_id     uuid NOT NULL,
    op            text NOT NULL CHECK (op IN ('create', 'update', 'deactivate', 'activate')),
    actor_sub     text NOT NULL,
    actor_display text NOT NULL,
    created_utc   timestamptz NOT NULL,
    source        text NOT NULL CHECK (source IN ('manual', 'sync')),
    before        jsonb NULL,
    after         jsonb NULL
);
CREATE INDEX ix_registry_change_revision ON config.registry_change (revision);
CREATE INDEX ix_registry_change_entity ON config.registry_change (entity_type, entity_id, id DESC);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'configuration_api') THEN
        -- Append-only like change_set: INSERT and SELECT, never UPDATE or DELETE. The retention role gets nothing here.
        GRANT SELECT, INSERT ON config.registry_change TO configuration_api;
    END IF;
END $$;
