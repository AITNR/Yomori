const maxBytes = 50 * 1024 * 1024;
const maxTotal = 5 * 1024 ** 3;
const retention = 7 * 24 * 3600;
const reportId = /^[a-f0-9]{32}$/;
const installId = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;

function result(status, body) {
  return Response.json(body, { status, headers: { 'cache-control': 'no-store' } });
}

function originRequest(env, id, options = {}) {
  return fetch(`${env.LOG_ORIGIN}/reports/${id}`, {
    ...options,
    redirect: 'manual',
    headers: { ...options.headers, authorization: `Bearer ${env.LOG_ORIGIN_TOKEN}` },
  });
}

async function findReport(env, id) {
  return env.DB.prepare('SELECT * FROM script_log_reports WHERE report_id = ?').bind(id).first();
}

export async function uploadReport(request, env) {
  if (!env.APP_KEY || request.headers.get('x-app-key') !== env.APP_KEY) {
    return result(401, { error: 'unauthorized' });
  }
  if (!env.LOG_ORIGIN || !env.LOG_ORIGIN_TOKEN) return result(503, { error: 'storage-unavailable' });
  const source = request.headers.get('cf-connecting-ip');
  if (source && env.LOG_REPORT_RATE && !(await env.LOG_REPORT_RATE.limit({ key: source })).success) {
    return result(429, { error: 'upload-rate' });
  }
  const headers = request.headers;
  const id = headers.get('x-report-id') ?? '';
  const batch = headers.get('x-batch-id') ?? '';
  const install = (headers.get('x-install-id') ?? '').toLowerCase();
  const day = headers.get('x-report-day') ?? '';
  const version = headers.get('x-client-version') ?? '';
  const partText = headers.get('x-report-part') ?? '';
  const length = headers.get('content-length') ?? '';
  const sha = headers.get('x-content-sha256') ?? '';
  if (!request.body || headers.get('content-type') !== 'application/zip' || !reportId.test(id) ||
      !reportId.test(batch) || !installId.test(install) || !/^\d{4}-\d{2}-\d{2}$/.test(day) ||
      !/^[0-9A-Za-z.+-]{1,128}$/.test(version) || !/^[1-9][0-9]{0,2}$/.test(partText) ||
      !/^[0-9]{1,10}$/.test(length) || !/^[a-f0-9]{64}$/.test(sha)) {
    return result(400, { error: 'invalid-upload-headers' });
  }
  const bytes = Number(length);
  if (bytes < 1 || bytes > maxBytes) return result(413, { error: 'invalid-size', limit: maxBytes });
  const now = Math.floor(Date.now() / 1000);
  if (Math.abs(Date.parse(day) / 1000 - now) > 3 * 86400 || !Number.isFinite(Date.parse(day))) {
    return result(400, { error: 'invalid-day' });
  }
  const part = Number(partText);
  const receipt = { report_id: id, bytes, sha256: sha };

  let report = await findReport(env, id);
  if (!report) {
    await env.DB.prepare(`INSERT OR IGNORE INTO script_log_reports
      (report_id, batch_id, install_id, report_day, part, client_ver, bytes, sha256, status, reserved_at)
      SELECT ?, ?, ?, ?, ?, ?, ?, ?, 'pending', ?
      WHERE (SELECT COALESCE(SUM(bytes), 0) FROM script_log_reports WHERE status <> 'deleted') + ? <= ?
        AND (SELECT COUNT(*) FROM script_log_reports WHERE install_id = ? AND report_day = ?) < 128`)
      .bind(id, batch, install, day, part, version, bytes, sha, now, bytes, maxTotal, install, day).run();
    report = await findReport(env, id);
    if (!report) {
      const conflict = await env.DB.prepare(`SELECT report_id FROM script_log_reports
        WHERE install_id = ? AND batch_id = ? AND part = ?`).bind(install, batch, part).first();
      return result(conflict ? 409 : 429, { error: conflict ? 'report-conflict' : 'storage-quota' });
    }
  }
  if (report.sha256 !== sha || report.bytes !== bytes || report.install_id !== install ||
      report.batch_id !== batch || report.part !== part || report.report_day !== day) {
    return result(409, { error: 'report-conflict' });
  }
  if (report.status === 'deleted' || report.received_at !== null && report.received_at <= now - retention) {
    return result(410, { error: 'report-expired' });
  }
  if (report.status === 'ready') return result(200, receipt);

  const existing = await originRequest(env, id, { method: 'HEAD' });
  if (existing.ok) {
    if (existing.headers.get('x-content-sha256') !== sha || Number(existing.headers.get('content-length')) !== bytes) {
      return result(409, { error: 'report-conflict' });
    }
  } else {
    if (existing.status !== 404) return result(503, { error: 'storage-unavailable' });
    const lease = now + 960;
    const claim = await env.DB.prepare(`UPDATE script_log_reports SET claim_until = ?
      WHERE report_id = ? AND status = 'pending' AND claim_until <= ?`).bind(lease, id, now).run();
    if (!claim.meta.changes) return result(409, { error: 'upload-in-progress' });
    try {
      const status = await forwardReport(request, env, id, sha, bytes);
      if (status === 422) {
        await env.DB.prepare(`DELETE FROM script_log_reports WHERE report_id = ? AND status = 'pending' AND claim_until = ?`)
          .bind(id, lease).run();
        return result(422, { error: 'invalid-zip' });
      }
      if (status !== 200 && status !== 201) {
        return result(status === 409 ? 409 : 503, { error: status === 409 ? 'upload-in-progress' : 'storage-unavailable' });
      }
    } finally {
      await env.DB.prepare(`UPDATE script_log_reports SET claim_until = 0 WHERE report_id = ? AND claim_until = ?`)
        .bind(id, lease).run();
    }
  }

  const completed = await env.DB.prepare(`UPDATE script_log_reports SET status = 'ready', received_at = ?
    WHERE report_id = ? AND status = 'pending'`).bind(now, id).run();
  if (!completed.meta.changes && (await findReport(env, id))?.status !== 'ready') {
    return result(503, { error: 'receipt-unavailable' });
  }
  return result(existing.ok ? 200 : 201, receipt);
}

async function forwardReport(request, env, id, sha, bytes) {
    // Cloudflare sets Content-Length from the FixedLengthStream and rejects short/long bodies.
    const outgoing = new FixedLengthStream(bytes);
    const stopTransfer = new AbortController();
    const transfer = request.body.pipeTo(outgoing.writable, { signal: stopTransfer.signal });
    const upload = originRequest(env, id, {
      method: 'PUT',
      headers: { 'content-type': 'application/zip', 'x-content-sha256': sha },
      body: outgoing.readable,
    }).then(response => {
      if (response.status !== 201) stopTransfer.abort();
      return response;
    }, error => {
      stopTransfer.abort();
      throw error;
    });
    const [stored, body] = await Promise.allSettled([upload, transfer]);
    if (stored.status !== 'fulfilled') return 503;
    await stored.value.body?.cancel();
    // An in-flight duplicate can get the previous receipt before sending its body.
    return body.status === 'rejected' && stored.value.status === 201 ? 503 : stored.value.status;
}

export async function adminReports(env) {
  const reports = await env.DB.prepare(`SELECT report_id, batch_id, install_id, report_day, part, bytes, received_at
    FROM script_log_reports WHERE status = 'ready' AND received_at > ? ORDER BY received_at DESC LIMIT 100`)
    .bind(Math.floor(Date.now() / 1000) - retention).all();
  return reports.results;
}

export async function adminReport(request, env, id) {
  if (!reportId.test(id)) return result(404, { error: 'not-found' });
  const report = await findReport(env, id);
  if (!report || report.status !== 'ready' || report.received_at <= Date.now() / 1000 - retention) {
    return result(404, { error: 'not-found' });
  }
  if (!env.LOG_ORIGIN || !env.LOG_ORIGIN_TOKEN) return result(503, { error: 'storage-unavailable' });
  const origin = await originRequest(env, id, { method: request.method });
  if (!origin.ok) return result(origin.status === 404 ? 404 : 503, { error: 'storage-unavailable' });
  if (request.method === 'DELETE') {
    await origin.body?.cancel();
    await env.DB.prepare("UPDATE script_log_reports SET status = 'deleted' WHERE report_id = ?").bind(id).run();
    return result(200, { deleted: true });
  }
  return new Response(origin.body, {
    headers: {
      'content-type': 'application/zip', 'content-disposition': `attachment; filename="${id}.zip"`,
      'cache-control': 'no-store', 'x-content-type-options': 'nosniff',
    },
  });
}

export async function pruneReports(env) {
  const now = Math.floor(Date.now() / 1000);
  // The origin expires ZIPs independently. Stale reservations outlive every possible in-flight request.
  await env.DB.prepare(`DELETE FROM script_log_reports WHERE
    (status = 'pending' AND reserved_at < ?) OR (status <> 'pending' AND received_at <= ?)`)
    .bind(now - 3 * 86400, now - retention).run();
}
