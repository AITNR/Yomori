"""Private storage for Yomori telemetry ZIP files."""

import hashlib
import hmac
import json
import os
import re
import shutil
import tempfile
import threading
import time
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


DATA = Path('/data')
TOKEN = Path('/run/secrets/receiver-token').read_text('ascii').strip()
MAX_BYTES = 50 * 1024 * 1024
TOTAL_BYTES = 5 * 1024**3
RETENTION = 7 * 86400
CHUNK = 256 * 1024
REPORT = re.compile(r'/reports/([a-f0-9]{32})\Z')
SHA256 = re.compile(r'[a-f0-9]{64}\Z')
STORED = re.compile(r'[a-f0-9]{32}\.[a-f0-9]{64}\.zip\Z')
LOCK = threading.Lock()
PENDING = {}
if len(TOKEN) < 40:
    raise ValueError('Receiver token is missing or too short')


def archives():
    return (path for path in DATA.iterdir() if STORED.fullmatch(path.name))


def lookup(report_id):
    return next(iter(DATA.glob(f'{report_id}.*.zip')), None)


def prune():
    while True:
        try:
            with LOCK:
                cutoff = time.time() - RETENTION
                for path in archives():
                    if path.stat().st_mtime <= cutoff:
                        path.unlink()
        except OSError:
            print('Archive cleanup failed', flush=True)
        time.sleep(3600)


class Handler(BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(20)
        super().setup()

    def log_message(self, *_):
        pass

    def reply(self, status, **body):
        data = json.dumps(body).encode('ascii')
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
        if self.command != 'HEAD':
            self.wfile.write(data)

    def report_id(self):
        provided = self.headers.get('Authorization', '').encode('utf-8')
        if not hmac.compare_digest(provided, f'Bearer {TOKEN}'.encode('ascii')):
            self.reply(401, error='unauthorized')
            return None
        match = REPORT.fullmatch(self.path)
        if not match:
            self.reply(404, error='not-found')
            return None
        return match[1]

    def do_GET(self):
        if self.path == '/healthz':
            self.reply(200, ok=True)
            return
        report_id = self.report_id()
        if report_id is None:
            return
        stream = None
        with LOCK:
            path = lookup(report_id)
            if path is not None:
                info = path.stat()
                if time.time() - info.st_mtime < RETENTION:
                    stream = path.open('rb')
        if stream is None:
            self.reply(404, error='not-found')
            return
        with stream:
            self.send_response(200)
            self.send_header('Content-Type', 'application/zip')
            self.send_header('Content-Disposition', f'attachment; filename="{report_id}.zip"')
            self.send_header('Content-Length', str(info.st_size))
            self.send_header('X-Content-SHA256', path.name.split('.')[1])
            self.send_header('Cache-Control', 'no-store')
            self.end_headers()
            if self.command != 'HEAD':
                shutil.copyfileobj(stream, self.wfile, CHUNK)

    do_HEAD = do_GET

    def do_DELETE(self):
        report_id = self.report_id()
        if report_id is None:
            return
        with LOCK:
            if report_id in PENDING:
                status = 409
            else:
                path = lookup(report_id)
                if path is not None:
                    path.unlink()
                status = 200
        self.reply(status, deleted=status == 200)

    def do_PUT(self):
        report_id = self.report_id()
        if report_id is None:
            return
        digest = self.headers.get('X-Content-SHA256', '')
        lengths = self.headers.get_all('Content-Length', [])
        if (not SHA256.fullmatch(digest) or self.headers.get('Content-Type') != 'application/zip'
                or self.headers.get('Transfer-Encoding') is not None or len(lengths) != 1
                or not re.fullmatch(r'[0-9]{1,12}', lengths[0])):
            self.reply(400, error='invalid-upload-headers')
            return
        size = int(lengths[0])
        if not 0 < size <= MAX_BYTES:
            self.reply(413, error='invalid-size', limit=MAX_BYTES)
            return
        target = DATA / f'{report_id}.{digest}.zip'
        with LOCK:
            existing = lookup(report_id)
            if existing is not None:
                info = existing.stat()
                if existing != target or info.st_size != size:
                    status, body = 409, {'error': 'report-conflict'}
                elif time.time() - info.st_mtime >= RETENTION:
                    status, body = 410, {'error': 'report-expired'}
                else:
                    status, body = 200, {'report_id': report_id, 'bytes': size, 'sha256': digest}
            elif report_id in PENDING:
                status, body = 409, {'error': 'upload-in-progress'}
            elif sum(path.stat().st_size for path in archives()) + sum(PENDING.values()) + size > TOTAL_BYTES:
                status, body = 507, {'error': 'storage-quota'}
            elif shutil.disk_usage(DATA).free < size + 1024**3:
                status, body = 507, {'error': 'insufficient-disk-space'}
            elif len(PENDING) >= 4:
                status, body = 503, {'error': 'upload-busy'}
            else:
                PENDING[report_id] = size
                status = None
        if status is not None:
            self.reply(status, **body)
            return

        try:
            status, body = self.store(target, size, digest)
        except TimeoutError:
            status, body = 408, {'error': 'upload-timeout'}
        except OSError:
            status, body = 503, {'error': 'storage-unavailable'}
        finally:
            with LOCK:
                PENDING.pop(report_id)
        self.reply(status, **body)

    def store(self, target, size, digest):
        temp_path = None
        try:
            checksum = hashlib.sha256()
            deadline = time.monotonic() + 900
            with tempfile.NamedTemporaryFile(dir=DATA, prefix='.incoming-', delete=False) as temp:
                temp_path = Path(temp.name)
                remaining = size
                while remaining:
                    if time.monotonic() >= deadline:
                        raise TimeoutError
                    chunk = self.rfile.read1(min(CHUNK, remaining))
                    if not chunk:
                        return 400, {'error': 'incomplete-body'}
                    checksum.update(chunk)
                    temp.write(chunk)
                    remaining -= len(chunk)
                if checksum.hexdigest() != digest:
                    return 422, {'error': 'checksum-mismatch'}
                temp.flush()
                if not zipfile.is_zipfile(temp_path):
                    return 422, {'error': 'invalid-zip'}
                os.fsync(temp.fileno())
            with LOCK:
                os.link(temp_path, target)
                directory = os.open(DATA, os.O_DIRECTORY)
                try:
                    os.fsync(directory)
                finally:
                    os.close(directory)
            return 201, {'report_id': target.name.split('.')[0], 'bytes': size, 'sha256': digest}
        finally:
            if temp_path is not None:
                temp_path.unlink(missing_ok=True)


if __name__ == '__main__':
    os.umask(0o077)
    for pending in DATA.glob('.incoming-*'):
        pending.unlink()
    threading.Thread(target=prune, daemon=True).start()
    ThreadingHTTPServer(('0.0.0.0', 8080), Handler).serve_forever()
