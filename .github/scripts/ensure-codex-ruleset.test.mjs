import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const SCRIPT = fileURLToPath(new URL('./ensure-codex-ruleset.mjs', import.meta.url));

// Replaces fetch with a recorder that serves one existing ruleset and stores the write.
const FAKE_FETCH = `
import { appendFileSync } from 'node:fs';
const existing = JSON.parse(process.env.FAKE_RULESET);
globalThis.fetch = async (url, options = {}) => {
  const method = options.method ?? 'GET';
  appendFileSync(process.env.FAKE_LOG, JSON.stringify({ method, url: String(url), body: options.body ?? null }) + '\\n');
  const body = method !== 'GET' ? {} : String(url).endsWith('/rulesets?per_page=100')
    ? (existing ? [{ id: 7, name: 'Tempo required checks' }] : []) : existing;
  return { ok: true, status: 200, json: async () => body };
};
`;

function configure(existing, checks) {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-ruleset-'));
  try {
    mkdirSync(path.join(dir, '.github'));
    writeFileSync(path.join(dir, '.github/required-checks.json'), JSON.stringify(checks));
    writeFileSync(path.join(dir, 'fake-fetch.mjs'), FAKE_FETCH);
    const log = path.join(dir, 'requests.log');
    writeFileSync(log, '');
    const result = spawnSync(process.execPath, ['--import', path.join(dir, 'fake-fetch.mjs'), SCRIPT], {
      cwd: dir, encoding: 'utf8',
      env: { ...process.env, REPO_ADMIN_TOKEN: 'test-only-token', GITHUB_REPOSITORY: 'owner/repo',
        FAKE_RULESET: JSON.stringify(existing), FAKE_LOG: log },
    });
    assert.equal(result.status, 0, result.stderr);
    const writes = readFileSync(log, 'utf8').trim().split('\n').map(line => JSON.parse(line)).filter(r => r.method !== 'GET');
    assert.equal(writes.length, 1);
    return { ...writes[0], body: JSON.parse(writes[0].body) };
  } finally { rmSync(dir, { recursive: true, force: true }); }
}

const statusContexts = payload =>
  payload.rules.find(rule => rule.type === 'required_status_checks').parameters.required_status_checks;

test('the configured list replaces previously required checks exactly', () => {
  const existing = {
    bypass_actors: [{ actor_id: 5, actor_type: 'RepositoryRole', bypass_mode: 'always' }],
    rules: [
      { type: 'required_status_checks', parameters: { strict_required_status_checks_policy: true,
        required_status_checks: [{ context: 'CI Required' }, { context: 'Branch Name' },
          { context: 'Codex Review', integration_id: 15368 }] } },
      { type: 'pull_request', parameters: { required_approving_review_count: 1 } },
    ],
  };
  const write = configure(existing, ['Required', 'Codex Review']);
  assert.equal(write.method, 'PUT');
  assert.match(write.url, /\/repos\/owner\/repo\/rulesets\/7$/);
  assert.deepEqual(statusContexts(write.body), [{ context: 'Required' }, { context: 'Codex Review', integration_id: 15368 }]);
  assert.equal(write.body.rules.find(rule => rule.type === 'required_status_checks').parameters
    .strict_required_status_checks_policy, true);
  assert.deepEqual(write.body.rules.find(rule => rule.type === 'pull_request'),
    { type: 'pull_request', parameters: { required_approving_review_count: 1 } });
  for (const type of ['deletion', 'non_fast_forward']) assert.ok(write.body.rules.some(rule => rule.type === type), type);
  assert.deepEqual(write.body.bypass_actors, existing.bypass_actors);
  assert.equal(write.body.enforcement, 'active');
  assert.deepEqual(write.body.conditions, { ref_name: { include: ['refs/heads/main'], exclude: [] } });
});

test('a missing ruleset is created with exactly the configured checks', () => {
  const write = configure(null, ['Required', 'Codex Review']);
  assert.equal(write.method, 'POST');
  assert.match(write.url, /\/repos\/owner\/repo\/rulesets$/);
  assert.deepEqual(statusContexts(write.body), [{ context: 'Required' }, { context: 'Codex Review' }]);
  assert.deepEqual(write.body.bypass_actors, []);
});

test('an empty or malformed check list is refused before any write', () => {
  for (const checks of [[], ['Required', ''], 'Required', ['Required', 'Required']]) {
    const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-ruleset-'));
    try {
      mkdirSync(path.join(dir, '.github'));
      writeFileSync(path.join(dir, '.github/required-checks.json'), JSON.stringify(checks));
      const result = spawnSync(process.execPath, [SCRIPT], { cwd: dir, encoding: 'utf8',
        env: { ...process.env, REPO_ADMIN_TOKEN: 'test-only-token', GITHUB_REPOSITORY: 'owner/repo' } });
      assert.notEqual(result.status, 0, JSON.stringify(checks));
      assert.match(result.stderr, /required-checks\.json/);
    } finally { rmSync(dir, { recursive: true, force: true }); }
  }
});
