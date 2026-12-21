// tests for patch-alert.js: node --test hooks/patch-alert.test.js
'use strict';

const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');
const { buildAlert, atLeast } = require('./patch-alert.js');

const root = path.join(os.tmpdir(), 'sts2mods-fixture');
const qol = path.join(root, 'sts2-spire-qol');
const report = {
  generatedAt: '2026-12-18T10:00:00+00:00',
  branches: ['main', 'public-beta'],
  mods: [
    {
      modId: 'SpireQol', repoPath: qol, branch: 'public-beta', fromTag: 'main-v0.111.0', toTag: 'public-beta-v0.113.0', gitHubRepo: 'ADyer-dev/sts2-spire-qol',
      findings: [
        { id: 'aaa', severity: 'low', file: '', summary: '111 types changed' },
        { id: 'bbb', severity: 'medium', file: 'src/Features/StatTracking/TrackedRelics.cs', summary: '17 new Relics: WhittlingKnife' },
      ],
    },
    {
      modId: 'SpireQol', repoPath: qol, branch: 'main', fromTag: 'main-v0.111.0', toTag: 'main-v0.111.1', gitHubRepo: 'ADyer-dev/sts2-spire-qol',
      findings: [{ id: 'ccc', severity: 'high', file: 'src/P.cs', summary: 'patched method changed' }],
    },
    { modId: 'DrawTheSpire', repoPath: path.join(root, 'sts2-draw-the-spire'), branch: 'public-beta', fromTag: 'public-beta-v0.113.0', toTag: 'public-beta-v0.113.0', findings: [] },
  ],
};

test('severity ordering', () => {
  assert.ok(atLeast('high', 'medium'));
  assert.ok(!atLeast('low', 'medium'));
});

test('inside a mod repo or its worktree: that mod, relevant findings only, issue offer', () => {
  for (const cwd of [qol, path.join(qol, 'worktrees', 'x', 'src')]) {
    const alert = buildAlert(report, cwd, 'medium', root);
    assert.match(alert.text, /WhittlingKnife/);
    assert.doesNotMatch(alert.text, /111 types changed/);
    assert.match(alert.text, /patch_file_issues/);
    // each branch the mod is affected on is named, live as live
    assert.match(alert.text, /public-beta v0\.113\.0/);
    assert.match(alert.text, /live v0\.111\.1/);
  }
});

test('a mod with no relevant findings and unrelated folders stay silent', () => {
  assert.strictEqual(buildAlert(report, path.join(root, 'sts2-draw-the-spire'), 'medium', root), null);
  assert.strictEqual(buildAlert(report, os.homedir(), 'medium', root), null);
});

test('a finding left by an earlier port says so', () => {
  const ported = structuredClone(report);
  ported.mods = [{ ...ported.mods[0], fromTag: 'public-beta-v0.113.0' }];
  const alert = buildAlert(ported, qol, 'medium', root);
  assert.match(alert.text, /left open by earlier ports/);
  assert.match(alert.text, /patch_dismiss/);
});

test('workspace root summarizes affected mods', () => {
  const alert = buildAlert(report, root, 'medium', root);
  assert.match(alert.text, /SpireQol on public-beta v0\.113\.0: 1 open finding/);
  assert.match(alert.text, /SpireQol on live v0\.111\.1: 1 open finding/);
  assert.doesNotMatch(alert.text, /DrawTheSpire/);
});

test('end to end: announces each finding once per session', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'patch-alert-'));
  fs.writeFileSync(path.join(dir, 'report.json'), JSON.stringify(report));
  const env = { ...process.env, STS2_PATCH_WATCH_DIR: dir, STS2_PATCH_WATCH_CONFIG: path.join(dir, 'missing.json') };
  const run = () => spawnSync(process.execPath, [path.join(__dirname, 'patch-alert.js')], {
    input: JSON.stringify({ session_id: 's1', cwd: qol, hook_event_name: 'SessionStart' }), env, encoding: 'utf8',
  });
  const first = run();
  assert.strictEqual(first.status, 0);
  assert.strictEqual(JSON.parse(first.stdout).hookSpecificOutput.hookEventName, 'SessionStart');
  assert.strictEqual(run().stdout, '');
  // the watcher rewrites the report every pass; the same findings are not news
  fs.writeFileSync(path.join(dir, 'report.json'), JSON.stringify({ ...report, generatedAt: '2026-12-18T10:30:00+00:00' }));
  assert.strictEqual(run().stdout, '');
  const added = structuredClone(report);
  added.mods[0].findings.push({ id: 'ddd', severity: 'high', file: 'src/New.cs', summary: 'removed type' });
  fs.writeFileSync(path.join(dir, 'report.json'), JSON.stringify(added));
  assert.match(run().stdout, /removed type/);
  fs.rmSync(dir, { recursive: true, force: true });
});

test('malformed input fails open', () => {
  const r = spawnSync(process.execPath, [path.join(__dirname, 'patch-alert.js')], { input: 'not json', encoding: 'utf8' });
  assert.strictEqual(r.status, 0);
  assert.strictEqual(r.stdout, '');
});
