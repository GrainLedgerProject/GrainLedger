#!/usr/bin/env python3
"""Serve a local browser interface for the synthetic laboratory report generator."""
import contextlib
import io
import json
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
import secrets
import tempfile
import webbrowser

import generate_synthetic_lab_report as generator

PAGE = Path(__file__).with_name('synthetic_lab_report_gui.html')
TOKEN = secrets.token_urlsafe(32)
FIELDS = ('sample_code', 'seal_code', 'lab_sample_reference', 'report_number', 'laboratory_name', 'scenario', 'rows')


def generate(data):
    if not isinstance(data, dict) or set(data) - set(FIELDS):
        raise ValueError('Invalid report options.')
    if any(not isinstance(value, str) or len(value) > 1000 for value in data.values()):
        raise ValueError('Report options must be text of at most 1000 characters.')
    if not data.get('sample_code', '').strip():
        raise ValueError('Sample code must not be blank.')
    args = []
    for field in FIELDS:
        value = data.get(field, '')
        if value:
            args.extend(('--' + field.replace('_', '-') + '=' + value,))
    with tempfile.TemporaryDirectory(prefix='synthetic-lab-report-') as folder:
        errors = io.StringIO()
        try:
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(errors):
                generator.main([*args, '--out-dir', folder])
        except SystemExit:
            raise ValueError(errors.getvalue().strip().splitlines()[-1]) from None
        return {name: (Path(folder) / filename).read_text(encoding='utf-8')
                for name, filename in (('html', 'report.html'), ('csv', 'results.csv'))}


class Handler(BaseHTTPRequestHandler):
    def reply(self, status, content_type, body):
        self.send_response(status)
        self.send_header('Content-Type', content_type)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Cache-Control', 'no-store')
        self.send_header('X-Content-Type-Options', 'nosniff')
        self.end_headers()
        self.wfile.write(body)

    def local_host(self):
        return self.headers.get('Host') == f'127.0.0.1:{self.server.server_port}'

    def do_GET(self):
        if not self.local_host() or self.path != '/':
            self.send_error(404)
            return
        page = PAGE.read_text(encoding='utf-8').replace('__TOKEN__', TOKEN)
        self.reply(200, 'text/html; charset=utf-8', page.encode())

    def do_POST(self):
        origin = f'http://127.0.0.1:{self.server.server_port}'
        if (not self.local_host() or self.path != '/generate'
                or self.headers.get('Origin') != origin
                or self.headers.get('X-Report-Token') != TOKEN
                or self.headers.get_content_type() != 'application/json'):
            self.send_error(403)
            return
        try:
            length = int(self.headers.get('Content-Length', '0'))
            if not 0 < length <= 16384:
                raise ValueError('Request is too large or empty.')
            data = json.loads(self.rfile.read(length))
            result = generate(data)
        except (ValueError, UnicodeDecodeError) as error:
            self.reply(400, 'application/json; charset=utf-8', json.dumps({'error': str(error)}).encode())
            return
        except OSError:
            self.reply(500, 'application/json; charset=utf-8', b'{"error":"Unable to generate temporary files."}')
            return
        self.reply(200, 'application/json; charset=utf-8', json.dumps(result).encode())


def main():
    with HTTPServer(('127.0.0.1', 0), Handler) as server:
        url = f'http://127.0.0.1:{server.server_port}/'
        print(f'Synthetic report GUI: {url}\nPress Ctrl+C to stop.', flush=True)
        webbrowser.open(url)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            print('\nStopped.')


if __name__ == '__main__':
    main()
