// Yomori 使用数据统计 Worker（计划书 §6.3 / §6.4 / §6.5）
import { adminReport, adminReports, pruneReports, uploadReport } from './script-log-reports.js';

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
  if (event.batch_id != null && (typeof event.batch_id !== 'string' || !/^[a-f0-9]{32}$/.test(event.batch_id))) return "batch_id";
  if (!["session", "profile", "feature_usage", "crash", "failure_ops"].includes(event.type)) return "type";
  const occurredAt = normalizeUtc(event.occurred_at);
  if (!occurredAt) return "occurred_at";
  const payload = JSON.stringify(normalizePayload(event.payload));
  if (new TextEncoder().encode(payload).length > MAX_PAYLOAD_BYTES) return "payload";
  return null;
}

/** 客户端早期版本把 payload 序列化成字符串再发；兼容字符串与对象两种形态。 */
function normalizePayload(payload) {
  if (typeof payload === "string") {
    try {
      return JSON.parse(payload);
    } catch {
      return {};
    }
  }
  return payload && typeof payload === "object" ? payload : {};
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
    const normalized = normalizePayload(event.payload);
    const payload = JSON.stringify(event.batch_id ? { ...normalized, batch_id: event.batch_id } : normalized);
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

    const os = normalized.os ?? {};
    const hardware = normalized.hardware ?? {};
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

function isAdmin(request, env) {
  const expected = "Basic " + btoa(`${env.ADMIN_USER}:${env.ADMIN_PASS}`);
  return Boolean(env.ADMIN_USER && env.ADMIN_PASS && request.headers.get("authorization") === expected);
}

async function handleAdmin(request, env) {
  if (!isAdmin(request, env)) return unauthorized();

  const days = 14;
  const since = `-${days} days`;
  const [daily, totals, versions, osDist, recent, devices, crashes, failures] = await Promise.all([
    env.DB.prepare(
      "SELECT substr(occurred_at, 1, 10) d, COUNT(DISTINCT install_id) dau FROM events " +
        "WHERE type = 'session' AND occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?) GROUP BY d ORDER BY d"
    ).bind(since).all(),
    env.DB.prepare(
      "SELECT (SELECT COUNT(*) FROM installs) installs, (SELECT COUNT(DISTINCT install_id) FROM events WHERE type = 'session' AND occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?)) active, (SELECT COUNT(*) FROM events) events"
    ).bind(since).all(),
    env.DB.prepare(
      "SELECT COALESCE(client_ver, '未知') v, COUNT(*) n FROM installs GROUP BY v ORDER BY n DESC LIMIT 10"
    ).all(),
    env.DB.prepare(
      "SELECT COALESCE(os_name, '未知') os_name, COALESCE(os_ver, '') os_ver, COUNT(*) n FROM installs GROUP BY os_name, os_ver ORDER BY n DESC"
    ).all(),
    env.DB.prepare(
      "SELECT substr(occurred_at, 1, 10) d, type, COUNT(*) n FROM events WHERE occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?) GROUP BY d, type ORDER BY d DESC LIMIT 20"
    ).bind(since).all(),
    env.DB.prepare(
      "SELECT install_id, client_ver, os_name, os_build, cpu, ram_mb, gpu, last_seen FROM installs ORDER BY last_seen DESC LIMIT 20"
    ).all(),
    env.DB.prepare(
      "SELECT COALESCE(json_extract(payload, '$.kind'), 'unknown') kind, " +
        "COALESCE(json_extract(payload, '$.exception_type'), 'unknown') exception_type, " +
        "COALESCE(json_extract(payload, '$.module'), 'unknown') module, " +
        "SUM(COALESCE(json_extract(payload, '$.count'), 1)) n " +
        "FROM events WHERE type = 'crash' AND occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?) " +
        "GROUP BY kind, exception_type, module ORDER BY n DESC LIMIT 50"
    ).bind(since).all(),
    env.DB.prepare(
      "SELECT COALESCE(json_extract(j.value, '$.operation'), 'unknown') operation, " +
        "COALESCE(json_extract(j.value, '$.level'), 'unknown') level, " +
        "json_extract(j.value, '$.code') code, " +
        "SUM(COALESCE(json_extract(j.value, '$.count'), 1)) n " +
        "FROM events e, json_each(e.payload, '$.operations') j " +
        "WHERE e.type = 'failure_ops' AND e.occurred_at >= strftime('%Y-%m-%dT%H:%M:%SZ', 'now', ?) " +
        "GROUP BY operation, level, code ORDER BY n DESC LIMIT 50"
    ).bind(since).all(),
  ]);

  const esc = (value) =>
    String(value ?? "").replace(/[&<>"]/g, (ch) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[ch]);
  const table = (headers, rows) =>
    `<table><tr>${headers.map((h) => `<th>${esc(h)}</th>`).join("")}</tr>${rows
      .map((row) => `<tr>${row.map((cell) => `<td>${esc(cell)}</td>`).join("")}</tr>`)
      .join("")}</table>`;

  const t = totals.results[0] ?? { installs: 0, active: 0, events: 0 };
  const dailyRows = daily.results.map((r) => [r.d, r.dau]);
  const versionRows = versions.results.map((r) => [r.v, r.n]);
  const osRows = osDist.results.map((r) => [`${r.os_name} ${r.os_ver}`.trim(), r.n]);
  const recentRows = recent.results.map((r) => [r.d, r.type, r.n]);
  const deviceRows = devices.results.map((r) => [
    r.install_id,
    r.client_ver,
    r.os_name,
    r.os_build,
    r.cpu,
    r.ram_mb,
    r.gpu,
    r.last_seen,
  ]);
  const crashRows = crashes.results.map((r) => [r.kind, r.exception_type, r.module, r.n]);
  const failureRows = failures.results.map((r) => [r.operation, r.level, r.code, r.n]);
  const reports = env.LOG_ORIGIN_TOKEN ? await adminReports(env) : [];

  const html = `<!doctype html><html lang="zh-CN"><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Yomori 使用数据</title>
<style>
body{font-family:system-ui,-apple-system,"Segoe UI",sans-serif;margin:0;padding:20px;background:#f6f7f9;color:#1f2328}
h1{font-size:20px;margin:0 0 16px}
h2{font-size:15px;margin:24px 0 8px}
.cards{display:flex;gap:12px;flex-wrap:wrap}
.card{background:#fff;border:1px solid #e5e7eb;border-radius:10px;padding:12px 16px;min-width:110px}
.card .label{font-size:12px;color:#6b7280}
.card .value{font-size:24px;font-weight:600;margin-top:4px}
table{background:#fff;border-collapse:collapse;width:100%;max-width:100%;font-size:13px}
th,td{border:1px solid #e5e7eb;padding:6px 10px;text-align:left;vertical-align:top;word-break:break-all}
th{background:#f0f2f5;font-weight:600}
.wrap{overflow-x:auto}
.empty{color:#6b7280;font-size:13px;background:#fff;border:1px solid #e5e7eb;border-radius:8px;padding:12px}
@media(prefers-reduced-motion:no-preference){
  .cards{animation:summary-in .16s ease-out}
  @keyframes summary-in{from{opacity:.8;transform:translateY(4px)}}
}
</style>
<h1>Yomori 使用数据</h1>
<div class="cards">
<div class="card"><div class="label">安装数</div><div class="value">${esc(t.installs)}</div></div>
<div class="card"><div class="label">近 ${days} 天活跃安装</div><div class="value">${esc(t.active)}</div></div>
<div class="card"><div class="label">事件总数</div><div class="value">${esc(t.events)}</div></div>
</div>
<h2>日活（近 ${days} 天，按会话事件）</h2>
${dailyRows.length ? `<div class="wrap">${table(["日期 (UTC)", "活跃安装"], dailyRows)}</div>` : `<div class="empty">暂无会话事件。会话事件在退出程序时入队，并按每天一次上报，正常使用一段时间后出现。</div>`}
<h2>版本分布</h2>
${versionRows.length ? `<div class="wrap">${table(["客户端版本", "安装数"], versionRows)}</div>` : `<div class="empty">暂无数据</div>`}
<h2>系统版本分布</h2>
${osRows.length ? `<div class="wrap">${table(["系统", "安装数"], osRows)}</div>` : `<div class="empty">暂无数据</div>`}
<h2>近 ${days} 天事件</h2>
${recentRows.length ? `<div class="wrap">${table(["日期 (UTC)", "类型", "数量"], recentRows)}</div>` : `<div class="empty">暂无数据</div>`}
<h2>最近上报的设备</h2>
${deviceRows.length ? `<div class="wrap">${table(["安装 ID", "版本", "系统", "Build", "CPU", "内存 MB", "GPU", "最后上报"], deviceRows)}</div>` : `<div class="empty">暂无数据</div>`}
<h2>崩溃与异常退出（近 ${days} 天）</h2>
${crashRows.length ? `<div class="wrap">${table(["类型", "异常类型", "模块", "次数"], crashRows)}</div>` : `<div class="empty">暂无崩溃事件</div>`}
<h2>失败操作分布（近 ${days} 天）</h2>
${failureRows.length ? `<div class="wrap">${table(["操作", "级别", "错误码", "次数"], failureRows)}</div>` : `<div class="empty">暂无失败操作事件</div>`}
<h2>外部脚本日志（最近 7 天）</h2>
${reports.length ? `<div class="wrap"><table><thead><tr><th>日期</th><th>安装 ID</th><th>批次</th><th>包序号</th><th>字节数</th><th>下载</th></tr></thead><tbody>${reports.map(r => `<tr><td>${esc(r.report_day)}</td><td>${esc(r.install_id)}</td><td>${esc(r.batch_id)}</td><td>${esc(r.part)}</td><td>${esc(r.bytes)}</td><td><a href="/admin/script-log-reports/${encodeURIComponent(r.report_id)}">${esc(r.report_id)}</a></td></tr>`).join('')}</tbody></table></div>` : '<div class="empty">暂无日志包。</div>'}
</html>`;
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
      if (request.method === "POST" && url.pathname === "/v1/script-log-reports") {
        return await uploadReport(request, env);
      }
      if (request.method === "GET" && url.pathname === "/v1/health") {
        return await handleHealth();
      }
      if (request.method === "GET" && url.pathname === "/admin") {
        return await handleAdmin(request, env);
      }
      const report = /^\/admin\/script-log-reports\/([a-f0-9]{32})$/.exec(url.pathname);
      if (report && (request.method === 'GET' || request.method === 'DELETE')) {
        return isAdmin(request, env) ? await adminReport(request, env, report[1]) : unauthorized();
      }
      return json({ error: "not-found" }, 404);
    } catch (error) {
      return json({ error: "internal" }, 500);
    }
  },

  async scheduled(event, env) {
    if (event.cron === '0 3 1 * *') await handleScheduled(env);
    if (env.LOG_ORIGIN_TOKEN) await pruneReports(env);
  },
};
