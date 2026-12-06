-- Registry sync (ADR-0002 Q1 B): one row per run of the read-only Keycloak sync job, shown by the read-only sync-status route.
CREATE TABLE config.registry_sync_run (
    id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    started_utc       timestamptz NOT NULL,
    finished_utc      timestamptz NOT NULL,
    succeeded         boolean NOT NULL,
    tenants           integer NOT NULL,
    applications      integer NOT NULL,
    service_accounts  integer NOT NULL,
    deactivated       integer NOT NULL,
    error_code        text NULL
);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'configuration_api') THEN
        GRANT SELECT, INSERT ON config.registry_sync_run TO configuration_api;
    END IF;
END $$;
