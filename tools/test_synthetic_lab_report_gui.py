import csv
import http.client
import io
import json
import threading
import unittest
from http.server import HTTPServer

import synthetic_lab_report_gui as gui


class GuiTests(unittest.TestCase):
    def test_matching_outputs_and_escaping(self):
        result = gui.generate({'sample_code': '<sample&>', 'scenario': 'vn-exceed', 'rows': '2',
                               'report_number': 'REPORT-TEST', 'seal_code': 'SEAL-1'})
        rows = list(csv.DictReader(io.StringIO(result['csv'])))
        self.assertEqual(len(rows), 2)
        self.assertIn('&lt;sample&amp;&gt;', result['html'])
        self.assertNotIn('<sample&>', result['html'])
        self.assertIn('SYNTHETIC TEST DATA ONLY', result['html'])
        self.assertIn('REPORT-TEST', result['html'])
        for row in rows:
            self.assertIn(row['testLabel'], result['html'])
            self.assertIn(row['originalResultText'], result['html'])

    def test_invalid_inputs(self):
        for data in ({'sample_code': ' '}, {'sample_code': 'S', 'rows': '0'},
                     {'sample_code': 'S', 'scenario': 'invalid'}, {'sample_code': 'S', 'out_dir': '/tmp'}):
            with self.subTest(data=data), self.assertRaises(ValueError):
                gui.generate(data)

    def test_http_requires_same_origin_and_token(self):
        with HTTPServer(('127.0.0.1', 0), gui.Handler) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                port = server.server_port
                connection = http.client.HTTPConnection('127.0.0.1', port)
                body = json.dumps({'sample_code': 'S', 'rows': '1'})
                headers = {'Content-Type': 'application/json', 'Origin': f'http://127.0.0.1:{port}'}
                connection.request('POST', '/generate', body, headers)
                response = connection.getresponse()
                self.assertEqual(response.status, 403)
                response.read()
                headers['X-Report-Token'] = gui.TOKEN
                headers['Origin'] = 'https://example.com'
                connection.request('POST', '/generate', body, headers)
                response = connection.getresponse()
                self.assertEqual(response.status, 403)
                response.read()
                headers['Origin'] = f'http://127.0.0.1:{port}'
                connection.request('POST', '/generate', body, headers)
                response = connection.getresponse()
                self.assertEqual(response.status, 200)
                result = json.loads(response.read())
                self.assertEqual(len(list(csv.DictReader(io.StringIO(result['csv'])))), 1)
                self.assertIn('SYNTHETIC TEST DATA ONLY', result['html'])
                connection.close()
            finally:
                server.shutdown()
                thread.join()


if __name__ == '__main__':
    unittest.main()
