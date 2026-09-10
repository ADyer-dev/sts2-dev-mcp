#!/usr/bin/env python3
"""Calls one tool on the built server over stdio and prints the result text.

usage: python scripts/call-tool.py <tool_name> ['<json arguments>'] [--timeout N] [--dll path]
example: python scripts/call-tool.py ref_get_type '{"fullTypeName":"NMapDrawings"}'
"""
import json, os, queue, subprocess, sys, threading, time

args = [a for a in sys.argv[1:]]
timeout = 60
dll = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'bin', 'Release', 'net9.0', 'Sts2DevMcp.dll')
if '--timeout' in args:
    i = args.index('--timeout'); timeout = int(args[i + 1]); del args[i:i + 2]
if '--dll' in args:
    i = args.index('--dll'); dll = args[i + 1]; del args[i:i + 2]
if not args:
    print(__doc__); sys.exit(2)
tool = args[0]
tool_args = json.loads(args[1]) if len(args) > 1 else {}

proc = subprocess.Popen(['dotnet', dll], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
stderr_lines = []
threading.Thread(target=lambda: [stderr_lines.append(l) for l in proc.stderr], daemon=True).start()
out_q = queue.Queue()
threading.Thread(target=lambda: [out_q.put(l) for l in proc.stdout] and out_q.put(None), daemon=True).start()

def rpc(msg_id, method, params=None, wait=True):
    msg = {'jsonrpc': '2.0', 'method': method}
    if params is not None: msg['params'] = params
    if msg_id is not None: msg['id'] = msg_id
    proc.stdin.write(json.dumps(msg) + '\n'); proc.stdin.flush()
    if not wait: return None
    deadline = time.time() + timeout
    while True:
        try: line = out_q.get(timeout=max(0.1, deadline - time.time()))
        except queue.Empty:
            proc.kill(); print(f'timeout after {timeout}s; server stderr tail:\n' + ''.join(stderr_lines[-10:])); sys.exit(1)
        if line is None:
            print('server exited; stderr tail:\n' + ''.join(stderr_lines[-10:])); sys.exit(1)
        data = json.loads(line)
        if data.get('id') == msg_id: return data

rpc(1, 'initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'call-tool', 'version': '0'}})
rpc(None, 'notifications/initialized', wait=False)
t = time.time()
r = rpc(2, 'tools/call', {'name': tool, 'arguments': tool_args})
ms = int((time.time() - t) * 1000)
proc.stdin.close()
if 'error' in r:
    print(f'RPC ERROR ({ms} ms): {json.dumps(r["error"], indent=2)}'); sys.exit(1)
res = r['result']
text = ''.join(c.get('text', '') for c in res.get('content', []))
print(f'{"TOOL ERROR" if res.get("isError") else "OK"} ({ms} ms, {len(text)} chars)')
print(text)
sys.exit(1 if res.get('isError') else 0)
