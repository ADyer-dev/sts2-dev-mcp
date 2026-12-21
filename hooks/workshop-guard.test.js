// tests for workshop-guard.js; run with: node --test hooks/workshop-guard.test.js
'use strict';

const assert = require('node:assert');
const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');

/** runs the hook on a confirmed deploy of a repo whose stamp holds the given rows; returns the prompt text */
function promptFor(items) {
  const repo = fs.mkdtempSync(path.join(os.tmpdir(), 'guard-'));
  try {
    fs.mkdirSync(path.join(repo, 'dist'));
    const stamp = { ready: true, repoPath: repo, modId: 'MyMod', version: 'v1.0.0', checkedAt: new Date().toISOString(), items };
    fs.writeFileSync(path.join(repo, 'dist', 'workshop-prerequisites.json'), JSON.stringify(stamp));
    const input = JSON.stringify({
      tool_name: 'mcp__sts2-dev-mcp__workshop_deploy',
      tool_input: { repoPath: repo, confirmUpload: true, changeNote: 'note' },
    });
    const run = spawnSync(process.execPath, [path.join(__dirname, 'workshop-guard.js')], { input, encoding: 'utf8' });
    assert.strictEqual(run.status, 0, run.stderr);
    const out = JSON.parse(run.stdout).hookSpecificOutput;
    assert.strictEqual(out.permissionDecision, 'ask');
    return out.permissionDecisionReason;
  } finally {
    fs.rmSync(repo, { recursive: true, force: true });
  }
}

test('the upload prompt warns about the template thumbnail', () => {
  assert.match(promptFor([{ item: 'thumbnail', ok: false, required: false, detail: 'still the boilerplate image' }]), /still the boilerplate image/);
});

test('a replaced thumbnail adds nothing to the prompt', () => {
  assert.doesNotMatch(promptFor([{ item: 'thumbnail', ok: true, required: false, detail: 'own image' }]), /reminder|own image/);
});
