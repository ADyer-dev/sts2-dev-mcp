#!/usr/bin/env python3
"""Drives the built server over stdio like an MCP client would: initialize, list tools, call each phase-1 tool.

usage: python scripts/smoke-test.py [path/to/Sts2DevMcp.dll]
Prints one line per call with the size of the result and a short excerpt; exits 1 if any call errors.
Skips ref_refresh_decompiled (minutes long) unless --refresh is passed; compendium_refresh is skipped too, the other compendium calls build the cache on first use.
"""
import json, os, subprocess, sys, time

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
dll = next((a for a in sys.argv[1:] if a.endswith('.dll')), os.path.join(root, 'bin', 'Release', 'net9.0', 'Sts2DevMcp.dll'))
refresh = '--refresh' in sys.argv

proc = subprocess.Popen(['dotnet', dll], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
next_id = 0

def send(method, params=None, notify=False):
    global next_id
    msg = {'jsonrpc': '2.0', 'method': method}
    if params is not None: msg['params'] = params
    if not notify:
        next_id += 1; msg['id'] = next_id
    proc.stdin.write(json.dumps(msg) + '\n'); proc.stdin.flush()
    if notify: return None
    while True:
        line = proc.stdout.readline()
        if not line: raise SystemExit('server closed stdout; stderr:\n' + proc.stderr.read())
        data = json.loads(line)
        if data.get('id') == msg['id']: return data

def call(name, args=None):
    t = time.time()
    r = send('tools/call', {'name': name, 'arguments': args or {}})
    ms = int((time.time() - t) * 1000)
    if 'error' in r:
        print(f'FAIL {name}: {r["error"]}'); return None
    res = r['result']
    text = ''.join(c.get('text', '') for c in res.get('content', []))
    if res.get('isError'):
        print(f'FAIL {name} ({ms} ms): {text[:300]}'); return None
    excerpt = text.replace('\n', ' ')[:140]
    print(f'ok   {name} ({ms} ms, {len(text)} chars): {excerpt}')
    return text

init = send('initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'smoke', 'version': '0'}})
print('server:', init['result']['serverInfo'])
send('notifications/initialized', notify=True)
tools = send('tools/list')['result']['tools']
print('tools:', ', '.join(sorted(t['name'] for t in tools)))

failed = 0
def check(name, args=None, expect=None):
    # expect: a substring the result text must contain, so shape regressions fail the run, not just errors
    global failed
    text = call(name, args)
    if text is None: failed += 1
    elif expect is not None and expect not in text:
        print(f'FAIL {name}: expected {expect!r} in result'); failed += 1

paths = call('env_detect_paths')
if paths is None: failed += 1
# the server's own workspace root, so the cleanup below finds the log even from a worktree or with STS2MODS_ROOT set
workspace_root = json.loads(paths)['workspaceRoot'] if paths else os.path.dirname(root)
check('env_game_version', expect='"branches":[')
check('env_baselib_version')
check('env_mp_test_plan', {'clients': 2}, expect='mp-test.ps1')
check('env_check_prerequisites')
check('ref_get_type', {'fullTypeName': 'MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapDrawings'})
check('ref_get_type', {'fullTypeName': 'NMapDrawingInput'})
check('ref_get_type', {'fullTypeName': 'AbstractModel'})
check('ref_get_type', {'fullTypeName': 'AbstractModel', 'branch': 'main'}, expect='"branch":"main"')
check('ref_inspect_pck', {'filter': '^localization/eng/', 'limit': 5})
check('ref_search_localization', {'filter': r'^localization/eng/potions\.json$', 'extract': True})
check('ref_diff_versions')
check('ref_diff_versions', {'branchA': 'main', 'branchB': 'main'}, expect='main-v')
check('knowledge_search_guides', {'query': 'id rule', 'limit': 3})
check('knowledge_get_guide_section', {'docFile': '03'})
check('knowledge_get_guide_section', {'docFile': '03', 'heading': 'id rule'})
check('knowledge_record_friction', {'title': 'smoke test entry', 'category': 'other', 'description': 'written by scripts/smoke-test.py; safe to ignore', 'repo': 'sts2-dev-mcp'})
check('knowledge_list_friction', {'limit': 2})
# the boilerplate's placeholder listing must never pass; ready:false proves the validation ran without uploading anything
check('workshop_check_prerequisites', {'repoPath': os.path.join(os.path.dirname(root), 'sts2-mod-boilerplate')}, expect='"ready":false')
check('compendium_overview')
check('compendium_get', {'kind': 'card', 'name': 'Backflip'})
check('compendium_get', {'kind': 'card', 'name': 'Backflip', 'branch': 'main'}, expect='"branch":"main"')
check('compendium_get', {'kind': 'monster', 'name': 'LeafSlimeS'}, expect='"ai":{')
check('compendium_get', {'kind': 'card', 'name': 'Wound'}, expect='"rendered":"Unplayable."')
check('compendium_search', {'query': 'vulnerable', 'kind': 'card', 'character': 'Ironclad', 'limit': 3})
check('compendium_list', {'kind': 'encounter', 'bucket': 'weak', 'act': 'Overgrowth'})
check('compendium_act', {'act': 'Overgrowth'})
check('compendium_character', {'name': 'Ironclad'})
check('compendium_rules', {'topic': 'map'})
check('compendium_stats', {'kind': 'card', 'groupBy': 'rarity', 'character': 'Silent'})
if refresh: check('ref_refresh_decompiled')

proc.stdin.close(); proc.wait(timeout=10)

# remove the entry this run wrote so the shared log only holds real friction
log = os.path.join(workspace_root, '.claude', 'friction-log.jsonl')
if os.path.exists(log):
    lines = open(log, encoding='utf-8', newline='').readlines()
    kept = [l for l in lines if '"title":"smoke test entry"' not in l]
    open(log, 'w', encoding='utf-8', newline='').writelines(kept)
    print(f'friction log: removed {len(lines) - len(kept)} smoke entry(ies) from {log}')
else:
    print(f'friction log not found at {log}; smoke entry not cleaned up')
print('stderr tail:', proc.stderr.read()[-400:].strip())
sys.exit(1 if failed else 0)
