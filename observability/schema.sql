\set ON_ERROR_STOP on
\getenv ingest SF_INGEST
\getenv viewer SF_VIEWER
BEGIN;
CREATE ROLE sf_ingest LOGIN PASSWORD :'ingest';
CREATE ROLE sf_viewer LOGIN PASSWORD :'viewer' CONNECTION LIMIT 12;
ALTER ROLE sf_viewer SET statement_timeout = '10s';
ALTER ROLE sf_viewer SET idle_in_transaction_session_timeout = '15s';
ALTER ROLE sf_viewer SET default_transaction_read_only = on;
REVOKE ALL ON DATABASE factory_observations FROM PUBLIC;
GRANT CONNECT ON DATABASE factory_observations TO sf_viewer, sf_ingest;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
CREATE TABLE sf_steps (
  id text, at timestamptz NOT NULL, project text, kind text NOT NULL, sprint text, task text, agent text,
  run_id text, invocation text, result text NOT NULL, duration_ms double precision, reason text,
  attempt int, PRIMARY KEY(project,id)
);
CREATE INDEX ON sf_steps(at);
CREATE INDEX ON sf_steps(project,at);
CREATE INDEX ON sf_steps(invocation) WHERE invocation IS NOT NULL;
CREATE INDEX ON sf_steps(run_id) WHERE run_id IS NOT NULL;
CREATE TABLE sf_usage (
  id text, at timestamptz NOT NULL, project text, sprint text, task text, agent text,
  invocation text, tokens bigint, cost_usd numeric, PRIMARY KEY(project,id)
);
CREATE INDEX ON sf_usage(at);
CREATE INDEX ON sf_usage(project,at);
CREATE INDEX ON sf_usage(invocation);
CREATE TABLE sf_host (
  at timestamptz PRIMARY KEY, cpu double precision, ram double precision, disk double precision,
  available_gb double precision, panel_up boolean, router_up boolean, panel_ms double precision,
  router_ms double precision, load1 double precision, read_errors int, self_fix text
);
CREATE TABLE sf_projects (
  at timestamptz, project text, state text, sprint text, tasks_done int, tasks_total int,
  bugs_open int, tasks_running int, source_ok boolean, PRIMARY KEY(project,at)
);
CREATE TABLE sf_cursor (project text PRIMARY KEY, position_bytes bigint, fingerprint text);
GRANT SELECT ON sf_steps, sf_usage, sf_projects, sf_host TO sf_viewer;
GRANT SELECT, INSERT, DELETE ON sf_steps, sf_usage, sf_projects, sf_host TO sf_ingest;
GRANT SELECT, INSERT, UPDATE ON sf_cursor TO sf_ingest;
COMMIT;
