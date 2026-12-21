#!/usr/bin/env node
// workshop-guard: pretooluse hook for the sts2-dev-mcp workshop_deploy tool. an upload
// to the steam workshop leaves the machine and cannot be undone by "undo", so the call
// is only let through when the prerequisites were verified moments ago, the call is
// explicitly confirmed, and the owner approves it in the permission prompt.
//
// behavior:
//   - reads the hook payload json from stdin
//   - ignores every tool except mcp__sts2-dev-mcp__workshop_deploy (exit 0)
//   - dryRun: true never uploads, so it passes without further checks (exit 0)
//   - otherwise requires, in order:
//       confirmUpload === true                       the tool's own per-call opt-in
//       a non-empty changeNote                       what the item's history will show
//       <repoPath>/dist/workshop-prerequisites.json  written by workshop_check_prerequisites,
//                                                    ready: true, same repo, newer than MAX_AGE_MIN
//     any miss -> exit 2 with the reason on stderr (the assistant must fix it, not reword)
//   - when everything holds it prints a permissionDecision "ask" so claude code shows the
//     owner exactly what is about to be uploaded and waits for their yes; the prompt starts
//     with a reminder when the mod still has the boilerplate thumbnail
//
// requirements:
//   - fail closed: empty / malformed stdin, an unreadable stamp or an internal error blocks
//   - node core only; no dependencies; nothing is executed, only files are read
//
// registration (project or user settings.json):
//   "hooks": { "PreToolUse": [ { "matcher": "mcp__sts2-dev-mcp__workshop_deploy",
//     "hooks": [ { "type": "command", "command": "node \"<path>/hooks/workshop-guard.js\"", "timeout": 10 } ] } ] }

'use strict';

const fs = require('fs');
const path = require('path');

const TOOL = 'mcp__sts2-dev-mcp__workshop_deploy';
const STAMP = path.join('dist', 'workshop-prerequisites.json');
// long enough to package and review, short enough that steam cannot have been logged out unnoticed
const MAX_AGE_MIN = 30;

function block(reason) {
  process.stderr.write(
    `workshop-guard: BLOCKED. ${reason}. ` +
      `run workshop_check_prerequisites on the repo, fix every required row, get the owner's explicit approval for this upload, ` +
      `then call workshop_deploy with confirmUpload: true. do not retry with different wording.\n`
  );
  process.exit(2);
}

function samePath(a, b) {
  const norm = (p) => path.resolve(p).replace(/[\\/]+$/, '').toLowerCase();
  return norm(a) === norm(b);
}

function main() {
  let raw = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (chunk) => (raw += chunk));
  process.stdin.on('end', () => {
    try {
      if (!raw.trim()) block('empty hook payload (failing closed)');
      let payload;
      try {
        payload = JSON.parse(raw);
      } catch {
        block('unparseable hook payload (failing closed)');
      }
      if (payload.tool_name !== TOOL) process.exit(0);
      const input = payload.tool_input || {};

      if (input.dryRun === true) process.exit(0);
      if (input.confirmUpload !== true) block('confirmUpload is not true');
      if (typeof input.changeNote !== 'string' || !input.changeNote.trim()) block('changeNote is empty');
      if (typeof input.repoPath !== 'string' || !input.repoPath.trim()) block('repoPath is missing');

      const stampPath = path.join(input.repoPath, STAMP);
      let stamp;
      try {
        stamp = JSON.parse(fs.readFileSync(stampPath, 'utf8'));
      } catch (err) {
        block(`no readable prerequisites stamp at ${stampPath} (${err && err.message})`);
      }
      if (stamp.ready !== true) {
        const failed = (stamp.items || []).filter((i) => i.required && !i.ok).map((i) => i.item);
        block(`the last prerequisites check did not pass (${failed.join(', ') || 'unknown rows'})`);
      }
      if (!stamp.repoPath || !samePath(stamp.repoPath, input.repoPath)) block('the prerequisites stamp belongs to a different repo');
      const ageMin = (Date.now() - Date.parse(stamp.checkedAt)) / 60000;
      if (!(ageMin >= 0 && ageMin <= MAX_AGE_MIN)) block(`the prerequisites stamp is ${isNaN(ageMin) ? 'undated' : Math.round(ageMin) + ' min old'} (limit ${MAX_AGE_MIN})`);

      const target = stamp.itemId ? `update workshop item ${stamp.itemId}` : 'create a NEW workshop item';
      const thumbnail = (stamp.items || []).find((i) => i.item === 'thumbnail' && !i.ok);
      const reason =
        (thumbnail ? `REMINDER: ${thumbnail.detail}. ` : '') +
        `steam workshop upload: ${stamp.modId} ${stamp.version} from ${stamp.repoPath} will ${target} ` +
        `with change note "${input.changeNote.trim()}". this leaves the machine and cannot be undone.`;
      process.stdout.write(
        JSON.stringify({
          hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'ask', permissionDecisionReason: reason },
        }) + '\n'
      );
      process.exit(0);
    } catch (err) {
      block(`internal error (${err && err.message}), failing closed`);
    }
  });
}

main();
