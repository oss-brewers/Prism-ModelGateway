-- Prism Gateway, schema prism_gateway, baseline (design 05, sections 4 to 6).
-- Applied by the migrator under the owner role, in one transaction. Immutable once released.

DO $roles$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'prism_gateway_owner') THEN
        CREATE ROLE prism_gateway_owner NOLOGIN NOBYPASSRLS;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'prism_gateway_app') THEN
        CREATE ROLE prism_gateway_app NOLOGIN NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$roles$;

CREATE SCHEMA IF NOT EXISTS prism_gateway;
GRANT USAGE ON SCHEMA prism_gateway TO prism_gateway_app;

-- Creates the four policies of a tenant-owned table. The script of every tenant-owned table calls it, so a table cannot be added without them.
CREATE OR REPLACE FUNCTION prism_gateway.enable_tenant_policies(table_name text) RETURNS void
LANGUAGE plpgsql AS $fn$
BEGIN
    EXECUTE format('ALTER TABLE prism_gateway.%I ENABLE ROW LEVEL SECURITY', table_name);
    EXECUTE format('ALTER TABLE prism_gateway.%I FORCE ROW LEVEL SECURITY', table_name);
    EXECUTE format('CREATE POLICY tenant_select ON prism_gateway.%I FOR SELECT USING (tenant_id = current_setting(''prism.tenant_id'', true) OR current_setting(''prism.scope'', true) IN (''management'', ''system''))', table_name);
    EXECUTE format('CREATE POLICY tenant_insert ON prism_gateway.%I FOR INSERT WITH CHECK (tenant_id = current_setting(''prism.tenant_id'', true))', table_name);
    EXECUTE format('CREATE POLICY tenant_update ON prism_gateway.%I FOR UPDATE USING (tenant_id = current_setting(''prism.tenant_id'', true)) WITH CHECK (tenant_id = current_setting(''prism.tenant_id'', true))', table_name);
    EXECUTE format('CREATE POLICY tenant_delete ON prism_gateway.%I FOR DELETE USING (tenant_id = current_setting(''prism.tenant_id'', true))', table_name);
END
$fn$;

-- Sets the tenant and the scope for the current transaction only. Every batch of a store begins with it, so the setting travels with the statements
-- in one round trip (design 05, section 9). A procedure, so that it returns no result set before the statements' own.
CREATE OR REPLACE PROCEDURE prism_gateway.enter_session(tenant text, scope text)
LANGUAGE plpgsql AS $fn$
BEGIN
    PERFORM set_config('prism.tenant_id', tenant, true);
    PERFORM set_config('prism.scope', scope, true);
END
$fn$;
REVOKE ALL ON PROCEDURE prism_gateway.enter_session(text, text) FROM PUBLIC;
GRANT EXECUTE ON PROCEDURE prism_gateway.enter_session(text, text) TO prism_gateway_app;

CREATE TABLE prism_gateway.usage_records (
    tenant_id           text COLLATE "C" NOT NULL CHECK (tenant_id <> ''),
    occurred_at         timestamptz NOT NULL,
    id                  uuid NOT NULL,
    kind                text NOT NULL CHECK (kind IN ('chat', 'embedding', 'rerank')),
    connection          text NOT NULL,
    provider            text NOT NULL,
    model               text NOT NULL,
    input_tokens        bigint NOT NULL DEFAULT 0,
    output_tokens       bigint NOT NULL DEFAULT 0,
    cached_input_tokens bigint NOT NULL DEFAULT 0,
    cache_write_tokens  bigint NOT NULL DEFAULT 0,
    reasoning_tokens    bigint NOT NULL DEFAULT 0,
    units               bigint NOT NULL DEFAULT 0,
    cost                numeric(18,6),
    currency            text,
    price_version       text,
    outcome             text NOT NULL CHECK (outcome IN ('succeeded', 'failed', 'cancelled', 'failed_over')),
    error_code          text,
    attempts            integer NOT NULL,
    duration_ms         bigint NOT NULL,
    feature             text NOT NULL,
    lane                text NOT NULL CHECK (lane IN ('interactive', 'background')),
    run_id              text,
    session_id          text,
    user_id             text,
    agent               text,
    step                integer,
    resource_id         text,
    tags                jsonb,
    format_version      smallint NOT NULL DEFAULT 1,
    trace_id            text,
    recorded_at         timestamptz NOT NULL,
    PRIMARY KEY (tenant_id, occurred_at, id)
) PARTITION BY RANGE (occurred_at);
CREATE TABLE prism_gateway.usage_records_default PARTITION OF prism_gateway.usage_records DEFAULT;
CREATE INDEX usage_records_run ON prism_gateway.usage_records (tenant_id, run_id, occurred_at) WHERE run_id IS NOT NULL;
CREATE INDEX usage_records_session ON prism_gateway.usage_records (tenant_id, session_id, occurred_at) WHERE session_id IS NOT NULL;
CREATE INDEX usage_records_user ON prism_gateway.usage_records (tenant_id, user_id, occurred_at) WHERE user_id IS NOT NULL;
CREATE INDEX usage_records_recorded ON prism_gateway.usage_records USING brin (recorded_at);
SELECT prism_gateway.enable_tenant_policies('usage_records');
GRANT SELECT, INSERT, DELETE ON prism_gateway.usage_records TO prism_gateway_app;
GRANT UPDATE (run_id, session_id, user_id, tags, trace_id) ON prism_gateway.usage_records TO prism_gateway_app;

CREATE TABLE prism_gateway.usage_daily (
    tenant_id           text COLLATE "C" NOT NULL CHECK (tenant_id <> ''),
    day                 date NOT NULL,
    kind                text NOT NULL,
    connection          text NOT NULL,
    provider            text NOT NULL,
    model               text NOT NULL,
    feature             text NOT NULL,
    outcome             text NOT NULL,
    currency            text NOT NULL DEFAULT '',
    calls               bigint NOT NULL,
    attempts            bigint NOT NULL,
    input_tokens        bigint NOT NULL,
    output_tokens       bigint NOT NULL,
    cached_input_tokens bigint NOT NULL,
    cache_write_tokens  bigint NOT NULL,
    reasoning_tokens    bigint NOT NULL,
    units               bigint NOT NULL,
    duration_ms         bigint NOT NULL,
    cost                numeric(18,6),
    updated_at          timestamptz NOT NULL,
    PRIMARY KEY (tenant_id, day, kind, connection, provider, model, feature, outcome, currency)
);
SELECT prism_gateway.enable_tenant_policies('usage_daily');
GRANT SELECT, INSERT, UPDATE, DELETE ON prism_gateway.usage_daily TO prism_gateway_app;

CREATE TABLE prism_gateway.quotas (
    tenant_id   text COLLATE "C" NOT NULL CHECK (tenant_id <> ''),
    kind        text NOT NULL CHECK (kind IN ('tokens_day', 'tokens_month', 'cost_day', 'cost_month')),
    limit_value numeric(24,6) NOT NULL CHECK (limit_value >= 0),
    updated_at  timestamptz NOT NULL,
    updated_by  text NOT NULL,
    PRIMARY KEY (tenant_id, kind)
);
SELECT prism_gateway.enable_tenant_policies('quotas');
GRANT SELECT, INSERT, UPDATE, DELETE ON prism_gateway.quotas TO prism_gateway_app;

CREATE TABLE prism_gateway.quota_usage (
    tenant_id    text COLLATE "C" NOT NULL CHECK (tenant_id <> ''),
    kind         text NOT NULL CHECK (kind IN ('tokens_day', 'tokens_month', 'cost_day', 'cost_month')),
    period_start date NOT NULL,
    used         numeric(24,6) NOT NULL DEFAULT 0,
    warned_at    timestamptz,
    updated_at   timestamptz NOT NULL,
    PRIMARY KEY (tenant_id, kind, period_start)
);
SELECT prism_gateway.enable_tenant_policies('quota_usage');
GRANT SELECT, INSERT, UPDATE, DELETE ON prism_gateway.quota_usage TO prism_gateway_app;

CREATE TABLE prism_gateway.tenant_settings (
    tenant_id      text COLLATE "C" NOT NULL CHECK (tenant_id <> ''),
    version        integer NOT NULL CHECK (version >= 1),
    settings       jsonb NOT NULL,
    format_version smallint NOT NULL DEFAULT 1,
    changed_by     text NOT NULL,
    changed_at     timestamptz NOT NULL,
    PRIMARY KEY (tenant_id, version)
);
SELECT prism_gateway.enable_tenant_policies('tenant_settings');
GRANT SELECT, INSERT, DELETE ON prism_gateway.tenant_settings TO prism_gateway_app;

-- How far the daily roll-up reaches: every record recorded from first_since to covered_until is in usage_daily. A sum reads the roll-up only
-- inside that span. One row; it holds no tenant's data, so it has no tenant policies.
CREATE TABLE prism_gateway.rollup_state (
    id            smallint PRIMARY KEY CHECK (id = 1),
    first_since   timestamptz NOT NULL,
    covered_until timestamptz NOT NULL
);
GRANT SELECT, INSERT, UPDATE ON prism_gateway.rollup_state TO prism_gateway_app;

CREATE TABLE prism_gateway.schema_info (
    component  text PRIMARY KEY,
    version    text NOT NULL,
    script     integer NOT NULL,
    applied_at timestamptz NOT NULL,
    applied_by text NOT NULL
);
GRANT SELECT ON prism_gateway.schema_info TO prism_gateway_app;

-- The checksums of applied scripts, so that a changed script stops the migrator.
CREATE TABLE prism_gateway.schema_history (
    script     integer PRIMARY KEY,
    name       text NOT NULL,
    checksum   text NOT NULL,
    applied_at timestamptz NOT NULL
);
GRANT SELECT ON prism_gateway.schema_history TO prism_gateway_app;

-- Creates the monthly partitions of usage_records from a month for a number of months. Safe to run again.
CREATE OR REPLACE FUNCTION prism_gateway.ensure_partitions(from_month date, months integer) RETURNS integer
LANGUAGE plpgsql AS $fn$
DECLARE
    created integer := 0;
    start_day date;
    name text;
BEGIN
    FOR i IN 0..months - 1 LOOP
        start_day := (date_trunc('month', from_month) + make_interval(months => i))::date;
        name := format('usage_records_y%sm%s', to_char(start_day, 'YYYY'), to_char(start_day, 'MM'));
        IF NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'prism_gateway' AND c.relname = name) THEN
            EXECUTE format('CREATE TABLE prism_gateway.%I PARTITION OF prism_gateway.usage_records FOR VALUES FROM (%L) TO (%L)',
                name, start_day, (start_day + interval '1 month')::date);
            created := created + 1;
        END IF;
    END LOOP;
    RETURN created;
END
$fn$;
