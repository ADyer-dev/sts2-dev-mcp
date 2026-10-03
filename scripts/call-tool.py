#!/usr/bin/env python3
"""Calls one tool on the built server over stdio and prints the result text.

usage: python scripts/call-tool.py <tool_name> ['<json arguments>'] [--timeout N] [--dll path]
example: python scripts/call-tool.py ref_get_type '{"fullTypeName":"NMapDrawings"}'
"""
import json, os, queue, subprocess, sys, threading, time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BUILD_CMD = 'dotnet build -c Debug'


def build_cmd_for(dll):
    """returns the build command for the configuration (Debug or Release) the dll path belongs to."""
    cfg = 'Release' if os.sep + 'Release' + os.sep in os.path.abspath(dll) else 'Debug'
    return f'dotnet build -c {cfg}'


def dll_candidates(root):
    """returns the debug and release server dll paths under root."""
    return [os.path.join(root, 'bin', cfg, 'net9.0', 'Sts2DevMcp.dll') for cfg in ('Debug', 'Release')]


def pick_dll(root, override=None):
    """returns override if given, else the newest existing dll by mtime; raises FileNotFoundError if none."""
    if override:
        return override
    found = [p for p in dll_candidates(root) if os.path.isfile(p)]
    if not found:
        raise FileNotFoundError('no Sts2DevMcp.dll under bin/Debug or bin/Release; build it with: ' + BUILD_CMD)
    return max(found, key=os.path.getmtime)


def newest_source_mtime(root):
    """returns the newest mtime among watched source files, or 0.0; walks only known source dirs (skips bin/obj)."""
    newest = 0.0
    files = [os.path.join(root, 'Program.cs'), os.path.join(root, 'Sts2DevMcp.csproj')]
    for sub in (('src',), ('bridge', 'Sts2DevBridge.Core')):
        for dp, dns, fns in os.walk(os.path.join(root, *sub)):
            dns[:] = [d for d in dns if d not in ('bin', 'obj')]
            files += [os.path.join(dp, f) for f in fns if f.endswith(('.cs', '.csproj'))]
    for f in files:
        try: newest = max(newest, os.path.getmtime(f))
        except OSError: pass  # missing file is fine
    return newest


def staleness_warning(root, dll):
    """returns a one-line warning if dll is older than the newest source, else None."""
    try: dll_t = os.path.getmtime(dll)
    except OSError: return None  # unknown dll (e.g. --dll path elsewhere); nothing to compare
    src_t = newest_source_mtime(root)
    if src_t <= dll_t:
        return None
    fmt = lambda t: time.strftime('%Y-%m-%d %H:%M:%S', time.localtime(t))
    return f'WARNING: {dll} ({fmt(dll_t)}) is older than newest source ({fmt(src_t)}); rebuild: {build_cmd_for(dll)}'


def main():
    """cli entry: parses args, picks the dll, warns on stderr if stale, calls the tool, prints result on stdout."""
    args = [a for a in sys.argv[1:]]
    timeout = 60
    override = None
    if '--timeout' in args:
        i = args.index('--timeout'); timeout = int(args[i + 1]); del args[i:i + 2]
    if '--dll' in args:
        i = args.index('--dll'); override = args[i + 1]; del args[i:i + 2]
    if not args:
        print(__doc__); sys.exit(2)
    try: dll = pick_dll(ROOT, override)
    except FileNotFoundError as e:
        print(f'error: {e}', file=sys.stderr); sys.exit(2)
    warn = staleness_warning(ROOT, dll)
    if warn: print(warn, file=sys.stderr)
    tool = args[0]
    tool_args = json.loads(args[1]) if len(args) > 1 else {}
    run(dll, tool, tool_args, timeout)


def run(dll, tool, tool_args, timeout):
    """spawns the server, performs the tools/call and exits with 0 on success, 1 on error."""
    proc = subprocess.Popen(['dotnet', dll], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
    stderr_lines = []
    threading.Thread(target=lambda: [stderr_lines.append(l) for l in proc.stderr], daemon=True).start()
    out_q = queue.Queue()
    threading.Thread(target=lambda: [out_q.put(l) for l in proc.stdout] and out_q.put(None), daemon=True).start()

    def rpc(msg_id, method, params=None, wait=True):
        """sends one json-rpc message; if wait, returns the reply with matching id (exits on timeout or server exit)."""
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


if __name__ == '__main__':
    main()
