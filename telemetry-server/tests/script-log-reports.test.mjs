import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import { test } from 'node:test';
import worker from '../src/index.js';

test('daily events, file receipt recovery and authenticated download', async (t) => {
  const database = new DatabaseSync(':memory:');
  for (const file of ['schema.sql', 'migrations/0001_script_log_reports.sql']) {
    database.exec(readFileSync(new URL(`../${file}`, import.meta.url), 'utf8'));
  }
  const db = {
    prepare(sql) {
      const query = database.prepare(sql);
      const bind = (...args) => ({
        first: async () => query.get(...args) ?? null,
        all: async () => ({ results: query.all(...args) }),
        run: async () => ({ meta: query.run(...args) }),
      });
      return { ...bind(), bind };
    },
    batch: async rows => Promise.all(rows.map(row => row.run())),
  };
  const files = new Map();
  globalThis.FixedLengthStream = class extends TransformStream { constructor() { super(); } };
  t.mock.method(globalThis, 'fetch', async (url, { method, headers, body }) => {
    const id = url.split('/').at(-1);
    assert.equal(headers.authorization, 'Bearer test-origin-token');
    if (method === 'PUT') {
      const bytes = Buffer.from(await new Response(body).arrayBuffer());
      const digest = createHash('sha256').update(bytes).digest('hex');
      if (digest !== headers['x-content-sha256']) return new Response(null, { status: 422 });
      files.set(id, { bytes, digest });
      return new Response(null, { status: 201 });
    }
    if (method === 'DELETE') {
      files.delete(id);
      return new Response(null);
    }
    const file = files.get(id);
    if (!file) return new Response(null, { status: 404 });
    return new Response(method === 'HEAD' ? null : file.bytes, {
      headers: { 'content-length': file.bytes.length, 'x-content-sha256': file.digest },
    });
  });

  const env = { DB: db, APP_KEY: 'test-key', LOG_ORIGIN: 'https://test-origin.invalid',
    LOG_ORIGIN_TOKEN: 'test-origin-token', ADMIN_USER: 'admin', ADMIN_PASS: 'test' };
  const id = () => randomUUID().replaceAll('-', '');
  const report = id(), batch = id(), install = randomUUID();
  const data = Buffer.from('synthetic file bytes');
  const digest = createHash('sha256').update(data).digest('hex');
  const send = (path, options = {}) => worker.fetch(new Request('https://worker.test' + path, options), env);
  const event = { event_id: randomUUID(), install_id: install, batch_id: batch, type: 'session',
    occurred_at: new Date().toISOString(), payload: {} };
  const stats = await send('/v1/events', { method: 'POST', headers: { 'x-app-key': 'test-key' },
    body: JSON.stringify([event]) });
  assert.equal(stats.status, 200);
  assert.equal((await stats.json()).accepted, 1);
  assert.equal(database.prepare("SELECT json_extract(payload, '$.batch_id') AS id FROM events").get().id, batch);

  const upload = { 'x-app-key': 'test-key', 'content-type': 'application/zip', 'content-length': String(data.length),
    'x-report-id': report, 'x-batch-id': batch, 'x-install-id': install, 'x-report-day': new Date().toISOString().slice(0, 10),
    'x-client-version': '2.6.5-dev.297+abc', 'x-report-part': '1', 'x-content-sha256': digest };
  const route = '/v1/script-log-reports';
  const publish = (headers = upload) => send(route, { method: 'POST', headers, body: data });
  assert.equal((await publish({ ...upload, 'x-app-key': '' })).status, 401);
  assert.equal((await publish({ ...upload, 'x-content-sha256': '0'.repeat(64) })).status, 422);
  const created = await publish();
  assert.equal(created.status, 201);
  assert.equal((await created.json()).report_id, report);
  assert.equal((await publish()).status, 200);
  assert.equal((await publish({ ...upload, 'x-content-sha256': '0'.repeat(64) })).status, 409);
  database.prepare("UPDATE script_log_reports SET status='pending' WHERE report_id=?").run(report);
  assert.equal((await publish()).status, 200);

  const get = `/admin/script-log-reports/${report}`;
  assert.equal((await send(get)).status, 401);
  const auth = { authorization: 'Basic ' + btoa('admin:test') };
  const admin = await send('/admin', { headers: auth });
  assert.equal(admin.status, 200);
  assert.ok((await admin.text()).includes(report));
  assert.deepEqual(Buffer.from(await (await send(get, { headers: auth })).arrayBuffer()), data);
  assert.equal((await send(get, { method: 'DELETE', headers: auth })).status, 200);
  assert.equal((await send(get, { headers: auth })).status, 404);
  assert.equal((await publish()).status, 410);
  database.close();
});
