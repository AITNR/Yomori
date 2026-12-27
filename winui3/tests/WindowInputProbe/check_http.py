"""Loopback contract smoke check for the streamlined 10-tool MCP surface."""
import argparse
import http.client
import json
import os
import uuid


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


def rpc(port, method, params, headers=None):
    payload = json.dumps(dict(jsonrpc='2.0', id=1, method=method, params=params))
    conn = http.client.HTTPConnection('127.0.0.1', port, timeout=5)
    try:
        conn.request('POST', '/mcp/', payload, {'Content-Type': 'application/json', **(headers or {})})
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
    parser.add_argument('--skydive', action='store_true', help='Verify opt-in discovery and status without requesting media or control')
    args = parser.parse_args()
    listed = rpc(args.port, 'tools/list', {})['result']['tools']
    names = {t['name'] for t in listed}
    if names != EXPECTED_TOOLS:
        raise RuntimeError(f'Unexpected tool set: {sorted(names)} != {sorted(EXPECTED_TOOLS)}')
    inputs = [t for t in listed if t['name'] == 'yomori_input']
    if len(inputs) != 1 or set(inputs[0]['inputSchema']['properties']) != {'channel_id', 'target', 'request_id', 'commands'}:
        raise RuntimeError('Expected a single canonical input array interface')
    reply = rpc(args.port, 'tools/call', dict(name='yomori_status', arguments={}))['result']
    if args.expect == 'token':
        if not reply.get('isError') or '令牌' not in reply['content'][0]['text']:
            raise RuntimeError(f'Expected token rejection, got: {reply}')
    elif reply.get('isError'):
        raise RuntimeError(f'Expected open access, got error: {reply}')
    if args.skydive:
        token = os.environ.get('YOMORI_MCP_TOKEN', '').strip()
        if not token or args.expect != 'token':
            raise RuntimeError('Requires --expect token and a configured YOMORI_MCP_TOKEN')
        headers = {'Authorization': 'Bearer ' + token}
        tools = rpc(args.port, 'tools/list', {}, headers)['result']['tools']
        if {t['name'] for t in tools} != EXPECTED_TOOLS | {'yomori_skydive'} or len(tools) != 11:
            raise RuntimeError('Unexpected authenticated tool set')
        command = dict(name='yomori_skydive', arguments={'action': 'status'})
        if not rpc(args.port, 'tools/call', command, headers)['result'].get('isError'):
            raise RuntimeError('Missing client nonce accepted')
        headers['X-Yomori-Skydive-Client'] = uuid.uuid4().hex
        status = rpc(args.port, 'tools/call', command, headers)['result']['structuredContent']
        if status['voice'] or status['maxSteps'] != 60 or status['fps'] != 10:
            raise RuntimeError('Incorrect Skydive limits')
        print('Authenticated Skydive status passed; no media or actions requested')
    print('Streamlined 10-tool MCP loopback check passed:', args.expect)


if __name__ == '__main__':
    main()
