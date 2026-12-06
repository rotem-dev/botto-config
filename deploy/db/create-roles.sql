-- Run ONCE per environment database by the platform/DBA, BEFORE the migration Job, as a privileged user.
-- Passwords are not stored here: set them from Key Vault values (psql -v api_pw=... -v ret_pw=...).
-- Usage: psql -v api_pw="$API_PW" -v ret_pw="$RET_PW" -d configuration -f create-roles.sql
CREATE ROLE configuration_api       LOGIN PASSWORD :'api_pw';
CREATE ROLE configuration_retention LOGIN PASSWORD :'ret_pw';
GRANT CONNECT ON DATABASE configuration TO configuration_api, configuration_retention;
-- Table grants are applied by migration 002 (only for roles that exist at migration time).
-- If a role is created after migrating, re-run the grant block of 002_grants.sql as the schema owner.
