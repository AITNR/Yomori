-- Yomori 使用数据统计 D1 表结构（计划书 §6.4）
CREATE TABLE IF NOT EXISTS events (
  event_id    TEXT PRIMARY KEY,
  install_id  TEXT NOT NULL,
  type        TEXT NOT NULL,
  schema_ver  INTEGER NOT NULL DEFAULT 1,
  client_ver  TEXT,
  occurred_at TEXT NOT NULL,
  payload     TEXT NOT NULL,
  received_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_events_type_time ON events(type, occurred_at);
CREATE INDEX IF NOT EXISTS idx_events_install   ON events(install_id, occurred_at);

CREATE TABLE IF NOT EXISTS installs (
  install_id TEXT PRIMARY KEY,
  first_seen TEXT NOT NULL,
  last_seen  TEXT NOT NULL,
  client_ver TEXT,
  os_name    TEXT,
  os_ver     TEXT,
  os_build   INTEGER,
  cpu        TEXT,
  ram_mb     INTEGER,
  gpu        TEXT,
  updated_at TEXT
);
CREATE INDEX IF NOT EXISTS idx_installs_last_seen ON installs(last_seen);
CREATE INDEX IF NOT EXISTS idx_installs_os        ON installs(os_name, os_build);

