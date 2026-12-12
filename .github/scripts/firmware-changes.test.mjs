import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { affectsFirmware } from './firmware-changes.mjs';

const SCRIPT = fileURLToPath(new URL('./firmware-changes.mjs', import.meta.url));

test('actual ESP32 build inputs are detected and unrelated paths are not', () => {
  for (const file of ['firmware/main/main.c', 'firmware/sdkconfig.defaults', 'firmware/CMakeLists.txt',
    'firmware/main/web/app.js', 'firmware/partitions.csv', 'firmware/dependencies.lock',
    'scripts/ota-release.mjs', 'scripts/release.mjs', 'scripts/generate_transport_config.py',
    // Scripts the ESP32-P4 Build job itself runs: a change to them must run that job.
    'scripts/check-idf-security.mjs', 'scripts/check-transport-memory.mjs', 'scripts/secure-build.mjs',
    'scripts/test-phone-tls-real.sh', 'scripts/test-identity-real.sh', 'tests/identity-chain-fixtures.mjs',
    '.github/scripts/secure-build.test.mjs'])
    assert.equal(affectsFirmware(file), true, file);
  for (const file of ['README.md', 'docs/BOM.md', 'tests/test_core.c', '.github/workflows/ci.yaml',
    '.changeset/fix.md', 'scripts/ota-release.sh', 'firmware/README.md', 'firmware/build.log', 'firmware/build/app.bin',
    'firmware/managed_components/lvgl/lvgl.c'])
    assert.equal(affectsFirmware(file), false, file);
});

function runScript(env, cwd) {
  const clean = Object.fromEntries(Object.entries(process.env)
    .filter(([name]) => !['GITHUB_EVENT_PATH', 'GITHUB_SHA', 'GITHUB_OUTPUT'].includes(name)));
  return spawnSync(process.execPath, [SCRIPT], { cwd, env: { ...clean, ...env }, encoding: 'utf8' });
}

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
