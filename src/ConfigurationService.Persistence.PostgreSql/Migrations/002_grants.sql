-- Role separation. The roles are created by the platform (not by migrations); grants apply only to roles that exist.
-- configuration_api: DML on live tables; history is INSERT/SELECT only (no UPDATE/DELETE).
-- configuration_retention: SELECT and DELETE on change_set only (cascade to change_operation runs as the table owner).
REVOKE ALL ON ALL TABLES IN SCHEMA config FROM PUBLIC;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'configuration_api') THEN
        GRANT USAGE ON SCHEMA config TO configuration_api;
        GRANT SELECT, INSERT, UPDATE, DELETE ON config.tenant, config.application, config.service_account,
            config.key_definition, config.scoped_value, config.shared_grant TO configuration_api;
        GRANT SELECT, UPDATE ON config.config_revision TO configuration_api;
        GRANT SELECT, INSERT ON config.change_set, config.change_operation TO configuration_api;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'configuration_retention') THEN
        GRANT USAGE ON SCHEMA config TO configuration_retention;
        GRANT SELECT, DELETE ON config.change_set TO configuration_retention;
        GRANT SELECT ON config.change_operation TO configuration_retention;
    END IF;
END $$;
