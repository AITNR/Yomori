"""Loopback contract smoke check. Never submits a valid input or borrows a frame."""
import argparse
import http.client
import json
import uuid


def rpc(port, method, params):
    payload = json.dumps(dict(jsonrpc='2.0', id=1, method=method, params=params))
    conn = http.client.HTTPConnection('127.0.0.1', port, timeout=5)
    try:
        conn.request('POST', '/mcp/', payload, {'Content-Type': 'application/json'})
        response = conn.getresponse()
        if response.status != 200:
            raise RuntimeError(f'HTTP {response.status}')
        return json.load(response)
    finally:
        conn.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--port', type=int, default=23100)
    parser.add_argument('--expect', choices=['control', 'readonly', 'token'], required=True)
    args = parser.parse_args()
    tools = {t['name']: t['inputSchema']['properties'] for t in rpc(args.port, 'tools/list', {})['result']['tools']}
    for name in ['yomori_window_input', 'yomori_frames']:
        if tools[name].get('diagnostics', {}).get('type') != 'boolean':
            raise RuntimeError(f'{name}: diagnostics schema unavailable')
    common = dict(channel_id=uuid.uuid4().hex, session_generation=uuid.uuid4().hex)
    for action, bad in [('capabilities', True), ('move', None), ('click', 'true')]:
        response = rpc(args.port, 'tools/call', dict(name='yomori_window_input', arguments=dict(common, action=action, diagnostics=bad)))
        if args.expect == 'control' and isinstance(bad, str):
            if response.get('error', {}).get('code') != -32602:
                raise RuntimeError('wrong JSON type not rejected as invalid parameters')
            continue
        result = response['result']
        expected = {'control': 'diagnostics', 'readonly': '只读', 'token': '令牌'}[args.expect]
        if not result.get('isError') or expected not in result['content'][0]['text']:
            raise RuntimeError('unexpected access/argument result')
    print('Window diagnostics schema and negative calls passed:', args.expect)


if __name__ == '__main__':
    main()
