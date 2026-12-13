\set ON_ERROR_STOP on
BEGIN;
CREATE TABLE IF NOT EXISTS sf_http (
  id text PRIMARY KEY, at timestamptz NOT NULL, project text NOT NULL, environment text NOT NULL,
  method text NOT NULL, route text NOT NULL, status int NOT NULL, duration_ms double precision NOT NULL,
  bytes_sent bigint NOT NULL, trace_id text
);
CREATE INDEX IF NOT EXISTS sf_http_at ON sf_http(at);
CREATE INDEX IF NOT EXISTS sf_http_trace ON sf_http(trace_id) WHERE trace_id IS NOT NULL;
CREATE TABLE IF NOT EXISTS sf_exceptions (
  id text PRIMARY KEY, at timestamptz NOT NULL, project text NOT NULL, environment text NOT NULL,
  trace_id text, exception_type text NOT NULL, frame text, method text, handled boolean NOT NULL
);
CREATE INDEX IF NOT EXISTS sf_exceptions_at ON sf_exceptions(at);
CREATE INDEX IF NOT EXISTS sf_exceptions_trace ON sf_exceptions(trace_id) WHERE trace_id IS NOT NULL;
GRANT SELECT ON sf_http, sf_exceptions TO sf_viewer;
GRANT SELECT, INSERT, DELETE ON sf_http, sf_exceptions TO sf_ingest;
COMMIT;
