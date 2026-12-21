#!/usr/bin/env node
// patch-alert: SessionStart / UserPromptSubmit hook that tells the session about game-update findings for the mod
// it is working in. the sts2-dev-mcp patch watcher writes .cache/patch-watch/report.json; this hook only reads it.
//
// behavior:
//   - reads the hook payload json from stdin (session_id, cwd, hook_event_name)
//   - cwd inside a mod repo of the report (worktrees included): that mod's findings at or above minSeverity
//   - cwd at the workspace root: a one-line summary per mod with such findings
//   - anywhere else, or no relevant findings: prints nothing (exit 0)
//   - names the game branch (live or beta) of every finding
//   - speaks again in a session only when a finding is new, not when the report is rewritten
//     (state in .cache/patch-watch/announced.json)
//   - output: { hookSpecificOutput: { hookEventName, additionalContext } }
//
// requirements:
//   - informational only, so it fails open: any error prints nothing and exits 0
//   - node core only; nothing is executed, only files are read and the announced state is written
//
// paths: STS2_PATCH_WATCH_DIR overrides the report folder, STS2_PATCH_WATCH_CONFIG the config file; otherwise
// <this repo>/.cache/patch-watch and <this repo>/patch-watch.json (the server's own locations).
//
// registration (project or user settings.json), once per event:
//   "hooks": { "UserPromptSubmit": [ { "hooks": [ { "type": "command",
//     "command": "node \"<path>/hooks/patch-alert.js\"", "timeout": 10 } ] } ], "SessionStart": [ ...same... ] }

'use strict';

const fs = require('fs');
const path = require('path');

const RANK = { high: 3, medium: 2, low: 1 };
const MAX_LINES = 12;
const MAX_SUMMARY = 240;
const STATE_TTL_MS = 7 * 24 * 3600 * 1000;

/** normalizes a path for prefix comparison: forward slashes, lower case, no trailing slash. */
function norm(p) {
  return path.resolve(p).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

/** true when severity is at or above minimum. */
function atLeast(severity, minimum) {
  return (RANK[String(severity).toLowerCase()] || 0) >= Math.max(1, RANK[String(minimum).toLowerCase()] || 2);
}

/** "main-v0.113.0" -> "v0.113.0". */
function version(tag) {
  const m = /-v?(\d+(?:\.\d+)*)$/.exec(tag || '');
  return m ? 'v' + m[1] : tag || '?';
}

/** short text for one finding. */
function line(f) {
  const where = f.file ? path.basename(f.file) + ': ' : '';
  const text = f.summary.length > MAX_SUMMARY ? f.summary.slice(0, MAX_SUMMARY) + '...' : f.summary;
  return `- [${f.severity}] ${where}${text}`;
}

/** "public-beta v0.113.0", with live named as live. */
function target(m) {
  return `${!m.branch || m.branch === 'main' ? 'live' : m.branch} ${version(m.toTag)}`;
}

/**
 * builds the alert for cwd, or null when nothing relevant applies. a mod has one report entry per game branch.
 * returns { text, keys } where keys identify the findings announced (mod id + finding id).
 */
function buildAlert(report, cwd, minSeverity, workspaceRoot) {
  if (!report || !Array.isArray(report.mods)) return null;
  const here = norm(cwd);
  const affected = report.mods
    .map((m) => ({ m, findings: (m.findings || []).filter((f) => atLeast(f.severity, minSeverity)) }))
    .filter((x) => x.findings.length > 0);
  const keysOf = (entries) => entries.flatMap((x) => x.findings.map((f) => `${x.m.modId}@${f.id}`));

  const mine = affected.filter(({ m }) => m.repoPath && (here === norm(m.repoPath) || here.startsWith(norm(m.repoPath) + '/')));
  if (mine.length > 0) {
    const { modId, repoPath, gitHubRepo } = mine[0].m;
    const lines = [`sts2-dev-mcp patch watch: game updates affect ${modId}. Tell the developer about these before other work:`];
    for (const { m, findings } of mine) {
      const sorted = [...findings].sort((a, b) => (RANK[b.severity] || 0) - (RANK[a.severity] || 0));
      const since = m.fromTag === m.toTag ? 'left open by earlier ports' : `compared with ${version(m.fromTag)}`;
      lines.push(`${target(m)}, ${since}: ${findings.length} finding(s) at or above ${minSeverity}`);
      lines.push(...sorted.slice(0, MAX_LINES).map(line));
      if (findings.length > MAX_LINES) lines.push(`- and ${findings.length - MAX_LINES} more`);
    }
    lines.push(`Details: patch_impact repoPath="${repoPath}" (branch picks the game branch). ` +
      'If the developer decides one needs no work, patch_dismiss stops it.');
    if (gitHubRepo)
      lines.push(`Offer to file them as issues in ${gitHubRepo}: patch_file_issues previews, confirmCreate=true files after the developer agrees.`);
    return { text: lines.join('\n'), keys: keysOf(mine) };
  }

  if (workspaceRoot && here === norm(workspaceRoot) && affected.length > 0) {
    const lines = [
      'sts2-dev-mcp patch watch: game updates affect these mods. Tell the developer:',
      ...affected.map((x) => `- ${x.m.modId} on ${target(x.m)}: ${x.findings.length} open finding(s)`),
      'Run patch_impact on a mod for details.',
    ];
    return { text: lines.join('\n'), keys: keysOf(affected) };
  }
  return null;
}

/** reads json, tolerating // line comments (the server accepts them in the config). */
function readJson(file) {
  const raw = fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '');
  try {
    return JSON.parse(raw);
  } catch {
    return JSON.parse(raw.replace(/^\s*\/\/.*$/gm, ''));
  }
}

/** marks keys as announced for the session; returns the keys not announced before. */
function claim(stateFile, sessionId, keys) {
  let state = {};
  try {
    state = readJson(stateFile);
  } catch {
    state = {};
  }
  const now = Date.now();
  for (const [sid, entry] of Object.entries(state)) if (!entry || now - (entry.at || 0) > STATE_TTL_MS) delete state[sid];
  const entry = state[sessionId] || { at: now, keys: [] };
  const fresh = keys.filter((k) => !entry.keys.includes(k));
  if (fresh.length === 0) return [];
  entry.keys.push(...fresh);
  entry.at = now;
  state[sessionId] = entry;
  fs.writeFileSync(stateFile, JSON.stringify(state));
  return fresh;
}

function main() {
  let input = '';
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', (c) => (input += c));
  process.stdin.on('end', () => {
    try {
      const payload = JSON.parse(input || '{}');
      const repoDir = path.resolve(__dirname, '..');
      const watchDir = process.env.STS2_PATCH_WATCH_DIR || path.join(repoDir, '.cache', 'patch-watch');
      const configFile = process.env.STS2_PATCH_WATCH_CONFIG || path.join(repoDir, 'patch-watch.json');
      const reportFile = path.join(watchDir, 'report.json');
      if (!fs.existsSync(reportFile)) return;

      let minSeverity = 'medium';
      try {
        minSeverity = readJson(configFile).minSeverity || minSeverity;
      } catch {
        // missing or malformed config: defaults
      }
      const alert = buildAlert(readJson(reportFile), payload.cwd || process.cwd(), minSeverity, path.dirname(repoDir));
      if (!alert) return;
      if (claim(path.join(watchDir, 'announced.json'), String(payload.session_id || 'none'), alert.keys).length === 0) return;
      process.stdout.write(JSON.stringify({
        hookSpecificOutput: { hookEventName: payload.hook_event_name || 'UserPromptSubmit', additionalContext: alert.text },
      }));
    } catch {
      // fail open: an alert is never worth blocking a prompt
    }
  });
}

if (require.main === module) main();

module.exports = { buildAlert, atLeast, claim };
