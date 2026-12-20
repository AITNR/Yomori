"""Loopback contract smoke check for the streamlined 10-tool MCP surface."""
import argparse
import http.client
import json


EXPECTED_TOOLS = {
    'yomori_status',
    'yomori_connect',
    'yomori_screenshot',
    'yomori_frames',
    'yomori_input',
    'yomori_window',
    'yomori_tasks',
    'yomori_stop',
    'yomori_scripts',
    'yomori_config',
}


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
    parser.add_argument('--expect', choices=['open', 'token'], default='open')
    args = parser.parse_args()
    listed = rpc(args.port, 'tools/list', {})['result']['tools']
    names = {t['name'] for t in listed}
    if names != EXPECTED_TOOLS:
        raise RuntimeError(f'Unexpected tool set: {sorted(names)} != {sorted(EXPECTED_TOOLS)}')
    reply = rpc(args.port, 'tools/call', dict(name='yomori_status', arguments={}))['result']
    if args.expect == 'token':
        if not reply.get('isError') or '令牌' not in reply['content'][0]['text']:
            raise RuntimeError(f'Expected token rejection, got: {reply}')
    elif reply.get('isError'):
        raise RuntimeError(f'Expected open access, got error: {reply}')
    print('Streamlined 10-tool MCP loopback check passed:', args.expect)


if __name__ == '__main__':
    main()
