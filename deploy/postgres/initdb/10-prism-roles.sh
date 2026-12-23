#!/bin/sh
# Runs once, when the data volume is first initialised. It makes the two roles of the prism_gateway schema (design 05, section 5), with the same
# attributes the baseline migration gives them, and a login for each:
#   gateway_owner  member of prism_gateway_owner; runs `prism-gateway migrate` and owns the schema. Not a superuser.
#   gateway_app    member of prism_gateway_app; the gateway's connection. Row-level security applies to it; it cannot change the schema.
# The baseline migration finds the roles already there and grants the application role its privileges.
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  -v owner_password="$PRISM_OWNER_PASSWORD" -v app_password="$PRISM_APP_PASSWORD" -v db="$POSTGRES_DB" <<'SQL'
CREATE ROLE prism_gateway_owner NOLOGIN NOBYPASSRLS;
CREATE ROLE prism_gateway_app NOLOGIN NOBYPASSRLS NOCREATEDB NOCREATEROLE;
CREATE ROLE gateway_owner LOGIN PASSWORD :'owner_password' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE IN ROLE prism_gateway_owner;
CREATE ROLE gateway_app LOGIN PASSWORD :'app_password' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE IN ROLE prism_gateway_app;
GRANT CONNECT, CREATE ON DATABASE :"db" TO gateway_owner;
GRANT CONNECT ON DATABASE :"db" TO gateway_app;
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
SQL
