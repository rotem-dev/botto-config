#!/bin/sh
# DEV ONLY (mounted into the postgres container init directory). Creates the runtime roles before migrations run.
# Non-dev environments create these roles through the platform's database provisioning (see deploy/README.md).
set -eu
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" <<SQL
CREATE ROLE configuration_api LOGIN PASSWORD '${CONFIG_API_PASSWORD}';
CREATE ROLE configuration_retention LOGIN PASSWORD '${CONFIG_RETENTION_PASSWORD}';
GRANT CONNECT ON DATABASE ${POSTGRES_DB} TO configuration_api, configuration_retention;
SQL
