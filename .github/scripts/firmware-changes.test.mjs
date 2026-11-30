import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { affectsFirmware, gate } from './firmware-changes.mjs';

const SCRIPT = fileURLToPath(new URL('./firmware-changes.mjs', import.meta.url));

test('actual ESP32 build inputs are detected and unrelated paths are not', () => {
  for (const file of ['firmware/main/main.c', 'firmware/sdkconfig.defaults', 'firmware/CMakeLists.txt',
    'firmware/main/web/app.js', 'firmware/partitions.csv', 'firmware/dependencies.lock',
    'scripts/ota-release.py', 'scripts/generate_transport_config.py'])
    assert.equal(affectsFirmware(file), true, file);
  for (const file of ['README.md', 'docs/BOM.md', 'tests/test_core.c', '.github/workflows/ci.yaml',
    '.changeset/fix.md', 'firmware/README.md', 'firmware/build.log', 'firmware/build/app.bin',
    'firmware/managed_components/lvgl/lvgl.c'])
    assert.equal(affectsFirmware(file), false, file);
});

function passingResults() {
  const result = Object.fromEntries(['changes', 'host-tests', 'changeset', 'firmware', 'certificates']
    .map(name => [name, { result: 'success' }]));
  result['infrastructure-changes'] = { result: 'success', outputs: { infrastructure: 'false' } };
  result.infrastructure = { result: 'skipped' };
  result.changes.outputs = { firmware: 'true' };
  return result;
}

test('only an intentional firmware skip can pass the aggregate gate', () => {
  const result = passingResults();
  assert.equal(gate(result), true);
  result.firmware.result = 'skipped'; assert.equal(gate(result), false);
  result.changes.outputs.firmware = 'false'; assert.equal(gate(result), true);
  result.certificates.result = 'failure'; assert.equal(gate(result), false);
  result.certificates.result = 'success';
  result['host-tests'].result = 'skipped'; assert.equal(gate(result), false);
  result['host-tests'].result = 'success'; result.changes.result = 'failure'; assert.equal(gate(result), false);
});

test('infrastructure validation must match its own change detection', () => {
  const cases = [['true', 'success', true], ['false', 'skipped', true], ['true', 'skipped', false],
    ['false', 'success', false], ['true', 'failure', false], [undefined, 'skipped', false]];
  for (const [flag, outcome, expected] of cases) {
    const result = passingResults();
    result['infrastructure-changes'].outputs.infrastructure = flag;
    result.infrastructure.result = outcome;
    assert.equal(gate(result), expected, `${flag}/${outcome}`);
  }
  const failedDetection = passingResults();
  failedDetection['infrastructure-changes'].result = 'failure';
  assert.equal(gate(failedDetection), false);
  const missing = passingResults();
  delete missing.firmware;
  assert.equal(gate(missing), false);
});

function runScript(env, cwd) {
  const clean = Object.fromEntries(Object.entries(process.env)
    .filter(([name]) => !['CHECK_RESULTS', 'GITHUB_EVENT_PATH', 'GITHUB_SHA', 'GITHUB_OUTPUT'].includes(name)));
  return spawnSync(process.execPath, [SCRIPT], { cwd, env: { ...clean, ...env }, encoding: 'utf8' });
}

test('aggregate mode exits non-zero unless every selected job succeeded', () => {
  assert.equal(runScript({ CHECK_RESULTS: JSON.stringify(passingResults()) }).status, 0);
  const failed = passingResults();
  failed.changeset.result = 'cancelled';
  const result = runScript({ CHECK_RESULTS: JSON.stringify(failed) });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Required validation did not succeed/);
  assert.notEqual(runScript({ CHECK_RESULTS: 'not json' }).status, 0);
});

test('detection mode writes the firmware output for pull requests, pushes and first tags', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-firmware-changes-'));
  try {
    const repo = path.join(dir, 'repo');
    const git = (...args) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
    const commit = (file, text) => {
      mkdirSync(path.dirname(path.join(repo, file)), { recursive: true });
      writeFileSync(path.join(repo, file), text);
      git('add', '-A'); git('commit', '-qm', file);
      return git('rev-parse', 'HEAD');
    };
    mkdirSync(repo);
    git('init', '-q'); git('config', 'user.email', 'tests@example.invalid'); git('config', 'user.name', 'Tests');
    const first = commit('README.md', 'docs\n');
    const docs = commit('docs/guide.md', 'guide\n');
    const firmware = commit('firmware/main/main.c', 'int main;\n');
    git('tag', 'v0.0.1', first);
    const detect = (event, sha) => {
      const eventPath = path.join(dir, 'event.json');
      const output = path.join(dir, 'output');
      writeFileSync(eventPath, JSON.stringify(event));
      writeFileSync(output, 'existing=1\n');
      const result = runScript({ GITHUB_EVENT_PATH: eventPath, GITHUB_SHA: sha, GITHUB_OUTPUT: output }, repo);
      assert.equal(result.status, 0, result.stderr);
      return { output: readFileSync(output, 'utf8'), stdout: result.stdout };
    };
    assert.deepEqual(detect({ pull_request: { base: { sha: first }, head: { sha: docs } } }, docs),
      { output: 'existing=1\nfirmware=false\n', stdout: 'ESP32 build inputs changed: false\n' });
    assert.deepEqual(detect({ pull_request: { base: { sha: first }, head: { sha: firmware } } }, firmware),
      { output: 'existing=1\nfirmware=true\n', stdout: 'ESP32 build inputs changed: true\nfirmware/main/main.c\n' });
    assert.equal(detect({ before: docs }, firmware).output, 'existing=1\nfirmware=true\n');
    assert.equal(detect({ before: first }, docs).output, 'existing=1\nfirmware=false\n');
    // A new tag compares with the preceding v* tag.
    assert.equal(detect({ before: '0'.repeat(40) }, docs).output, 'existing=1\nfirmware=false\n');
    assert.equal(detect({}, firmware).output, 'existing=1\nfirmware=true\n');
    // Without an earlier release tag, every tracked file counts.
    git('tag', '-d', 'v0.0.1');
    assert.equal(detect({ before: '0'.repeat(40) }, firmware).output, 'existing=1\nfirmware=true\n');
    assert.equal(detect({}, docs).output, 'existing=1\nfirmware=false\n');
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
