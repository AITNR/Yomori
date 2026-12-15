// Yomori 使用数据统计 Worker（计划书 §6.3 / §6.4 / §6.5）
const MAX_BODY_BYTES = 64 * 1024;
const MAX_EVENTS = 50;
const MAX_PAYLOAD_BYTES = 8 * 1024;
const MAX_FIELD = 512;

function json(body, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json; charset=utf-8" },
  });
}

function normalizeUtc(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return null;
  return date.toISOString().replace(/\.\d{3}Z$/, "Z");
}

function isSafeString(value, max = MAX_FIELD) {
  return typeof value === "string" && value.length > 0 && value.length <= max;
}

function validateEvent(event) {
  if (!event || typeof event !== "object") return "not-object";
  if (!isSafeString(event.event_id, 64)) return "event_id";
  if (!isSafeString(event.install_id, 64)) return "install_id";
  if (!["session", "profile", "feature_usage"].includes(event.type)) return "type";
  const occurredAt = normalizeUtc(event.occurred_at);
  if (!occurredAt) return "occurred_at";
  const payload = JSON.stringify(event.payload ?? {});
  if (new TextEncoder().encode(payload).length > MAX_PAYLOAD_BYTES) return "payload";
  return null;
}

async function handleEvents(request, env) {
  const key = request.headers.get("x-app-key") || "";
  if (!env.APP_KEY || key !== env.APP_KEY) {
    return json({ error: "unauthorized" }, 401);
  }

  const raw = await request.text();
  if (new TextEncoder().encode(raw).length > MAX_BODY_BYTES) {
    return json({ error: "body-too-large" }, 413);
  }

  let list;
  try {
    list = JSON.parse(raw);
  } catch {
    return json({ error: "invalid-json" }, 400);
  }
  if (!Array.isArray(list)) return json({ error: "expected-array" }, 400);
  if (list.length > MAX_EVENTS) return json({ error: "too-many-events" }, 413);

  const now = new Date().toISOString().replace(/\.\d{3}Z$/, "Z");
  let accepted = 0;
  let duplicate = 0;
  const reasons = [];
  const statements = [];

  for (const event of list) {
    const reason = validateEvent(event);
    if (reason) {
      reasons.push(reason);
      continue;
    }

    const occurredAt = normalizeUtc(event.occurred_at);
    const payload = JSON.stringify(event.payload ?? {});
    statements.push(
      env.DB.prepare(
        "INSERT OR IGNORE INTO events (event_id, install_id, type, schema_ver, client_ver, occurred_at, payload, received_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)"
      ).bind(
        event.event_id,
        event.install_id,
        event.type,
        Number.isInteger(event.schema) ? event.schema : 1,
        event.client_version ?? null,
        occurredAt,
        payload,
        now
      )
    );

    const os = event.payload?.os ?? {};
    const hardware = event.payload?.hardware ?? {};
    statements.push(
      env.DB.prepare(
        "INSERT INTO installs (install_id, first_seen, last_seen, client_ver, os_name, os_ver, os_build, cpu, ram_mb, gpu, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?) " +
          "ON CONFLICT(install_id) DO UPDATE SET " +
          "last_seen = excluded.last_seen, client_ver = COALESCE(excluded.client_ver, installs.client_ver), " +
          "os_name = COALESCE(excluded.os_name, installs.os_name), os_ver = COALESCE(excluded.os_ver, installs.os_ver), " +
          "os_build = COALESCE(excluded.os_build, installs.os_build), cpu = COALESCE(excluded.cpu, installs.cpu), " +
          "ram_mb = COALESCE(excluded.ram_mb, installs.ram_mb), gpu = COALESCE(excluded.gpu, installs.gpu), updated_at = excluded.updated_at"
      ).bind(
        event.install_id,
        occurredAt,
        occurredAt,
        event.client_version ?? null,
        os.name ?? null,
        os.display_version ?? null,
        Number.isInteger(os.build) ? os.build : null,
        hardware.cpu ?? null,
        Number.isInteger(hardware.ram_mb) ? hardware.ram_mb : null,
        Array.isArray(hardware.gpus) ? hardware.gpus.slice(0, 2).join("; ") : null,
        now
      )
    );
    accepted++;
  }

  if (statements.length > 0) {
    const results = await env.DB.batch(statements);
    // 偶数位是 installs 的 UPSERT，仅统计 events 的 changes
    duplicate = results.filter((_, index) => index % 2 === 0 && results[index].meta?.changes === 0).length;
  }

  return json({ accepted: accepted - duplicate, duplicate, rejected: reasons.length, reasons });
}

async function handleHealth() {
  return json({ ok: true, time: new Date().toISOString() });
}

function unauthorized() {
  return new Response("Unauthorized", {
    status: 401,
    headers: { "www-authenticate": 'Basic realm="Yomori Telemetry"' },
  });
}

async function handleAdmin(request, env) {
  const expected = "Basic " + btoa(`${env.ADMIN_USER}:${env.ADMIN_PASS}`);
  if (!env.ADMIN_USER || !env.ADMIN_PASS || request.headers.get("authorization") !== expected) {
    return unauthorized();
  }

  const days = 14;
  const { results } = await env.DB.prepare(
    "SELECT substr(occurred_at, 1, 10) d, COUNT(DISTINCT install_id) dau FROM events " +
      "WHERE type = 'session' AND occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?) GROUP BY d ORDER BY d"
  ).bind(`-${days} days`).all();

  const rows = results.map((row) => `<tr><td>${row.d}</td><td>${row.dau}</td></tr>`).join("");
  const html = `<!doctype html><meta charset="utf-8"><title>Yomori 日活</title>
<h1>Yomori 日活（近 ${days} 天）</h1>
<table border="1" cellpadding="6"><tr><th>日期 (UTC)</th><th>活跃安装</th></tr>${rows}</table>`;
  return new Response(html, { headers: { "content-type": "text/html; charset=utf-8" } });
}

async function handleScheduled(env) {
  // 计划书 §6.7：明细保留 12 个月
  await env.DB.prepare(
    "DELETE FROM events WHERE occurred_at < strftime('%Y-%m-%dT%H:%M:%SZ', 'now', '-12 months')"
  ).run();
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    try {
      if (request.method === "POST" && url.pathname === "/v1/events") {
        return await handleEvents(request, env);
      }
      if (request.method === "GET" && url.pathname === "/v1/health") {
        return await handleHealth();
      }
      if (request.method === "GET" && url.pathname === "/admin") {
        return await handleAdmin(request, env);
      }
      return json({ error: "not-found" }, 404);
    } catch (error) {
      return json({ error: "internal" }, 500);
    }
  },

  async scheduled(event, env) {
    await handleScheduled(env);
  },
};
