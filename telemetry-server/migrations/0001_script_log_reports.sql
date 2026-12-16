CREATE TABLE IF NOT EXISTS script_log_reports (
  report_id    TEXT PRIMARY KEY,
  batch_id     TEXT NOT NULL,
  install_id   TEXT NOT NULL,
  report_day   TEXT NOT NULL,
  part         INTEGER NOT NULL,
  client_ver   TEXT NOT NULL,
  bytes        INTEGER NOT NULL,
  sha256       TEXT NOT NULL,
  status       TEXT NOT NULL CHECK (status IN ('pending', 'ready', 'deleted')),
  reserved_at  INTEGER NOT NULL,
  claim_until  INTEGER NOT NULL DEFAULT 0,
  received_at  INTEGER,
  UNIQUE (install_id, batch_id, part)
);
CREATE INDEX IF NOT EXISTS idx_log_reports_day ON script_log_reports(install_id, report_day);
CREATE INDEX IF NOT EXISTS idx_log_reports_status ON script_log_reports(status, received_at);
