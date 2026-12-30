"""Opt-in real MCP smoke. Run WindowInputProbe.exe immediate in the target session first."""
import argparse
import json
import os
import uuid

from check_http import rpc


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23100)
    parser.add_argument('--channel', required=True, help='Exact ID of the isolated test channel')
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError('Run without -O: safety assertions must be enabled')
    channel = args.channel
    exe = 'WindowInputProbe.exe'
    headers = {'X-Yomori-Input-Client': uuid.uuid4().hex}
    if os.getenv('YOMORI_MCP_TOKEN'):
        headers['Authorization'] = 'Bearer ' + os.environ['YOMORI_MCP_TOKEN']

    def call(tool, *, reject=False, **params):
        envelope = rpc(args.port, 'tools/call', dict(name='yomori_' + tool, arguments=params), headers)
        if 'error' in envelope:
            if reject and 'WINDOW_REF_INVALID' in envelope['error'].get('message', ''):
                return {}
            raise RuntimeError('Unexpected RPC error')
        reply = envelope['result']
        assert bool(reply.get('isError')) == reject, tool
        return reply.get('structuredContent', {})

    def observe():
        state = call('status', channel=channel, log_lines=0)
        ch, = state['channels']
        assert ch['id'] == channel and ch['state'] == 'Connected' and ch['mcpReady']
        assert ch['clientMode'] == 'direct_gpu' and not state['queue']['isRunning'] and state['controlAllowed']
        listing = call('window', action='list', channel_id=channel, process_exe=exe)
        window, = listing['windows']
        assert not listing['partial'] and window['process_exe'].lower() == exe.lower()
        assert window['foreground'] and window['input_ready'] and window['visible']
        return window

    first = observe()
    token = first['window_ref']
    assert 5000 < first['expires_in_ms'] <= 30000

    def same():
        now = observe()
        for field in ('window_id', 'window_generation', 'client_bounds'):
            assert now[field] == first[field]

    def frame(luid=None):
        same()
        options = {} if luid is None else {'adapter_luid': luid}
        stream = call('frames', action='open', scope='window', format='bgra8', access='observe',
                      channel_id=channel, process_exe=exe, window_ref=token, **options)['stream']
        try:
            f = call('frames', action='acquire', stream=stream, after_seq=0, timeout_ms=2500)
            try:
                assert f['sourceSeq'] > 0 and f['channelId'] == channel and f['length'] == f['stride'] * f['height'] + 16
            finally:
                released = call('frames', action='release', stream=stream, source_seq=f['sourceSeq'])
                assert released['sourceSeq'] == f['sourceSeq']
            return f['adapterLuid']
        finally:
            assert call('frames', action='close', stream=stream)['closed']

    same()
    activated = call('window', action='activate', channel_id=channel, process_exe=exe, window_ref=token)
    assert activated['foreground'] and not activated['dispatched']
    adapter = frame()
    for command in [dict(type='press', keys=['esc'], ms=100), dict(type='move', x=48, y=60),
                    dict(type='click', x=48, y=60), dict(type='press', keys=['ctrl', 'a'], ms=50),
                    dict(type='move_relative', dx=2, dy=1)]:
        same()
        request = uuid.uuid4().hex
        result = call('input', channel_id=channel, target=dict(scope='window', window_ref=token),
                      request_id=request, commands=[command])
        assert result['request_id'] == request and result['released'] and result['held'] == 0
        assert result['dispatched'] == 1 and result['results'] == [{'index': 0, 'status': 'succeeded'}]
        assert call('status', view='input_request', channel=channel, request_id=request) == result
        frame(adapter)
    # An invalid selector must not be replaced by the only matching process.
    bad = uuid.uuid4().hex
    call('frames', reject=True, action='open', channel_id=channel, scope='window', format='bgra8',
         process_exe=exe, window_ref=bad)
    request = uuid.uuid4().hex
    rejection = call('input', reject=True, channel_id=channel, target=dict(scope='window', window_ref=bad),
                     request_id=request, commands=[dict(type='wait', ms=1)])
    assert rejection['delivery'] == 'not_dispatched' and rejection['release_verified']
    assert call('status', reject=True, view='input_request', channel=channel, request_id=request) == rejection
    print('PASS: original reference, foreground, frame lifecycle, input and read-only evidence')


if __name__ == '__main__':
    main()
