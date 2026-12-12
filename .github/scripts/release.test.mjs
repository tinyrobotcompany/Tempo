// Port of tests/test_release.py and tests/test_release_tag_checkout.py: every assertion kept,
// plus the command-line contract (subcommands, options, output and exit codes) CI relies on.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import * as release from '../../scripts/release.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const SCRIPT = path.join(ROOT, 'scripts/release.mjs');

function scratch(t) {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-release-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

// Mirrors ReleaseTests.setUp: a firmware version and an empty change-note folder.
function project(t) {
  const root = scratch(t);
  mkdirSync(path.join(root, 'firmware'));
  mkdirSync(path.join(root, '.changeset'));
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'), 'project(weather_station VERSION 0.8.16)\n');
  return root;
}

function note(root, name = 'change', bump = 'patch', body = 'Fix a user-visible issue.') {
  writeFileSync(path.join(root, '.changeset', `${name}.md`), `---\n"tempo": ${bump}\n---\n\n${body}\n`);
}

const read = (root, file) => readFileSync(path.join(root, file), 'utf8');

test('preparation consumes notes and matches tag', (t) => {
  const root = project(t);
  note(root);
  writeFileSync(path.join(root, 'README.md'), 'Current firmware: **0.8.16**. firmware-0.8.16-blue');
  assert.equal(release.prepare(root, '2026-11-15'), '0.8.17');
  release.check(root, 'v0.8.17');
  assert.match(read(root, 'README.md'), /firmware-0\.8\.17-blue/);
  assert.match(read(root, 'README.md'), /Current firmware: \*\*0\.8\.17\*\*/);
  assert.match(read(root, 'docs/releases/0.8.17.md'), /Fix a user-visible issue\./);
  assert.deepEqual(release.pending(root), []);
  assert.throws(() => release.prepare(root), /No pending change notes; no version bump performed/);
});

test('highest bump wins', (t) => {
  const root = project(t);
  note(root, 'fix');
  note(root, 'feature', 'minor');
  note(root, 'breaking', 'major');
  assert.equal(release.prepare(root), '1.0.0');
});

test('minor resets patch', (t) => {
  const root = project(t);
  note(root, 'change', 'minor');
  assert.equal(release.prepare(root), '0.9.0');
});

test('invalid note changes nothing', (t) => {
  const root = project(t);
  note(root, 'change', 'invalid');
  assert.throws(() => release.prepare(root), /Invalid change note: change\.md/);
  assert.equal(release.current(root).version, '0.8.16');
  assert.ok(existsSync(path.join(root, '.changeset/change.md')));
});

test('a note without a body is invalid', (t) => {
  const root = project(t);
  writeFileSync(path.join(root, '.changeset/empty.md'), '---\n"tempo": patch\n---\n   \n');
  assert.throws(() => release.pending(root), /Invalid change note: empty\.md/);
});

test('pending notes and wrong tag block release', (t) => {
  const root = project(t);
  note(root);
  assert.throws(() => release.check(root, 'v0.8.16'), /Prepare the release first: pending change notes remain/);
  release.prepare(root);
  assert.throws(() => release.check(root, 'v0.8.18'), /Release tag must match the firmware version/);
  rmSync(path.join(root, 'docs/releases/0.8.17.md'));
  assert.throws(() => release.check(root, 'v0.8.17'), /Missing or mismatched versioned release notes/);
});

test('a tagged release must appear in the changelog', (t) => {
  const root = project(t);
  note(root);
  release.prepare(root, '2026-11-15');
  writeFileSync(path.join(root, 'CHANGELOG.md'), '# Changelog\n');
  assert.throws(() => release.check(root, 'v0.8.17'), /Release is missing from CHANGELOG\.md/);
});

test('existing notes cannot be overwritten', (t) => {
  const root = project(t);
  note(root);
  const dest = path.join(root, 'docs/releases/0.8.17.md');
  mkdirSync(path.dirname(dest), { recursive: true });
  writeFileSync(dest, 'Existing release');
  assert.throws(() => release.prepare(root), /Release notes already exist for 0\.8\.17; refusing overwrite/);
  assert.equal(readFileSync(dest, 'utf8'), 'Existing release');
  assert.equal(release.current(root).version, '0.8.16');
});

test('an existing changelog entry blocks preparation and an unexpected changelog is refused', (t) => {
  const root = project(t);
  note(root);
  writeFileSync(path.join(root, 'CHANGELOG.md'), '# Changelog\n\n## 0.8.17 — 2026-01-01\n');
  assert.throws(() => release.prepare(root), /Release notes already exist for 0\.8\.17/);
  writeFileSync(path.join(root, 'CHANGELOG.md'), '# History\n');
  assert.throws(() => release.prepare(root), /Unexpected changelog format/);
  assert.equal(release.current(root).version, '0.8.16');
});

test('prepared notes, changelog and firmware version have the exact release layout', (t) => {
  const root = project(t);
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'),
    'cmake_minimum_required(VERSION 3.16)\nproject(weather_station VERSION 0.8.16)\n');
  writeFileSync(path.join(root, 'CHANGELOG.md'), '# Changelog\n\n\n## 0.8.16 — 2026-10-01\n\nOlder.\n');
  note(root, 'b-second-fix', 'patch', 'Second.');
  note(root, 'a-first-fix', 'patch', 'First.');
  writeFileSync(path.join(root, '.changeset/README.md'), 'Not a change note.');
  assert.equal(release.prepare(root, '2026-11-15'), '0.8.17');
  const body = 'Prepared: 2026-11-15\n\n### a first fix\n\nFirst.\n\n### b second fix\n\nSecond.\n\n'
    + '## Compatibility and update status\n\n'
    + '- Target: Waveshare ESP32-P4-WIFI6-Touch-LCD-10.1, 32 MB flash/PSRAM.\n'
    + '- This is a source release. No distributable firmware image is attached.\n'
    + '- OTA delivery is not available; use the documented wired update procedure.\n'
    + '- Preparing these notes does not validate hardware or publish the release.\n'
    + '- Record breaking changes, migration steps and known issues in the change notes before release.\n';
  assert.equal(read(root, 'docs/releases/0.8.17.md'), `# Tempo 0.8.17\n\n${body}`);
  assert.equal(read(root, 'CHANGELOG.md'),
    `# Changelog\n\n## 0.8.17 — 2026-11-15\n\n${body}\n## 0.8.16 — 2026-10-01\n\nOlder.\n`);
  assert.equal(read(root, 'firmware/CMakeLists.txt'),
    'cmake_minimum_required(VERSION 3.16)\nproject(weather_station VERSION 0.8.17)\n');
  assert.ok(existsSync(path.join(root, '.changeset/README.md')));
  assert.deepEqual(release.pending(root), []);
});

test('preparation without a date uses the local calendar day', (t) => {
  const root = project(t);
  note(root);
  release.prepare(root);
  const now = new Date();
  const today = [now.getFullYear(), now.getMonth() + 1, now.getDate()]
    .map((part, index) => String(part).padStart(index === 0 ? 4 : 2, '0')).join('-');
  assert.match(read(root, 'CHANGELOG.md'), new RegExp(`^## 0\\.8\\.17 — ${today}$`, 'm'));
});

test('the firmware version must appear exactly once and be a stable version', (t) => {
  const root = project(t);
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'), 'project(weather_station)\n');
  assert.throws(() => release.current(root), /Expected exactly one firmware project version/);
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'),
    'project(weather_station VERSION 1.0.0)\nproject(weather_station VERSION 1.0.1)\n');
  assert.throws(() => release.current(root), /Expected exactly one firmware project version/);
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'), 'project(weather_station VERSION 01.0.0)\n');
  assert.throws(() => release.current(root), /Expected a stable version X\.Y\.Z without leading zeroes/);
});

test('versionTuple accepts stable versions only', () => {
  assert.deepEqual(release.versionTuple('0.10.3'), [0, 10, 3]);
  for (const value of ['1.2', '1.2.3.4', '1.02.3', '1.2.x', '1.2.3-rc1', ''])
    assert.throws(() => release.versionTuple(value), /Expected a stable version/, value);
});

test('note frontmatter accepts quoted and unquoted package names', (t) => {
  const root = project(t);
  writeFileSync(path.join(root, '.changeset/quoted.md'), "---\n'tempo': minor\n---\nSingle quotes.\n");
  writeFileSync(path.join(root, '.changeset/bare.md'), '---\ntempo: major  \n---\nBare.\n');
  assert.deepEqual(release.pending(root).map(({ bump, body }) => [bump, body]),
    [['major', 'Bare.'], ['minor', 'Single quotes.']]);
});

// The tool resolves the repository from its own location, so run a copy inside the fixture.
function cli(root, ...args) {
  mkdirSync(path.join(root, 'scripts'), { recursive: true });
  copyFileSync(SCRIPT, path.join(root, 'scripts/release.mjs'));
  return spawnSync(process.execPath, [path.join(root, 'scripts/release.mjs'), ...args], {
    encoding: 'utf8', cwd: os.tmpdir(),
  });
}

test('command line: check reports pending notes and exits 0', (t) => {
  const root = project(t);
  note(root);
  const result = cli(root, 'check');
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stdout, 'Tempo 0.8.16: 1 valid pending change notes.\n');
});

test('command line: check --tag validates readiness and exits 1 with the reason on stderr', (t) => {
  const root = project(t);
  note(root);
  let result = cli(root, 'check', '--tag', 'v0.8.16');
  assert.equal(result.status, 1);
  assert.equal(result.stdout, '');
  assert.equal(result.stderr, 'Prepare the release first: pending change notes remain\n');
  assert.equal(cli(root, 'prepare').status, 0);
  result = cli(root, 'check', '--tag=v0.8.17');
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stdout, 'Tempo 0.8.17: 0 valid pending change notes.\n');
});

test('command line: prepare reports the new version and exits 1 when nothing is pending', (t) => {
  const root = project(t);
  note(root);
  let result = cli(root, 'prepare');
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stdout, 'Prepared Tempo 0.8.17; review and test before committing.\n');
  result = cli(root, 'prepare');
  assert.equal(result.status, 1);
  assert.equal(result.stderr, 'No pending change notes; no version bump performed\n');
});

test('command line: file errors exit 1', (t) => {
  const root = scratch(t);
  const result = cli(root, 'check');
  assert.equal(result.status, 1);
  assert.match(result.stderr, /CMakeLists\.txt/);
});

test('command line: usage errors exit 2 and help exits 0', (t) => {
  const root = project(t);
  for (const args of [[], ['publish'], ['prepare', '--tag', 'v1.0.0'], ['prepare', '--tag='], ['prepare', '--tag', ''],
    ['check', '--tag'],
    ['check', '--unknown'], ['check', 'prepare']]) {
    const result = cli(root, ...args);
    assert.equal(result.status, 2, args.join(' '));
    assert.match(result.stderr, /^usage: release\.mjs/, args.join(' '));
    assert.equal(result.stdout, '');
  }
  const help = cli(root, '--help');
  assert.equal(help.status, 0);
  assert.match(help.stdout, /^usage: release\.mjs \{check,prepare\} \[--tag TAG\]/);
  assert.equal(cli(root, '-h').status, 0);
});

test('command line: the repository copy passes check from any working directory', () => {
  const result = spawnSync(process.execPath, [SCRIPT, 'check'], { encoding: 'utf8', cwd: os.tmpdir() });
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /^Tempo \d+\.\d+\.\d+: \d+ valid pending change notes\.\n$/);
});

test('command line: main can be driven in-process', (t) => {
  const root = project(t);
  const out = [];
  const err = [];
  const io = { stdout: (text) => out.push(text), stderr: (text) => err.push(text) };
  assert.equal(release.main(['check'], root, io), 0);
  assert.deepEqual(out, ['Tempo 0.8.16: 0 valid pending change notes.\n']);
  assert.equal(release.main(['check', '--tag', 'v9.9.9'], root, io), 1);
  assert.deepEqual(err, ['Release tag must match the firmware version\n']);
  assert.equal(release.main(['prepare', '--tag=v1.0.0'], root, io), 2);
  assert.match(err[1], /--tag is only valid with check/);
});

// Port of tests/test_release_tag_checkout.py.
test('annotated and lightweight tags validate the tagged tree', (t) => {
  const workflow = readFileSync(path.join(ROOT, '.github/workflows/release.yml'), 'utf8');
  assert.ok(workflow.includes("tags: ['source-v*']"));
  assert.ok(workflow.includes('node scripts/release.mjs check --tag "${GITHUB_REF_NAME#source-}"'));
  assert.ok(!workflow.includes("tags: ['v*']"));
  const commands = workflow.split('        run: |\n').slice(1).join('        run: |\n')
    .split('          node scripts/release.mjs')[0]
    .split('\n').map((line) => line.slice(10)).join('\n');
  const folder = scratch(t);
  const git = (...args) => {
    const result = spawnSync('git', args, { cwd: folder, encoding: 'utf8' });
    assert.equal(result.status, 0, `git ${args.join(' ')}: ${result.stderr}`);
    return result.stdout.trim();
  };
  git('init', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgsign', 'false');
  git('config', 'tag.gpgsign', 'false');
  const marker = path.join(folder, 'version');
  writeFileSync(marker, 'release');
  git('add', '.');
  git('commit', '-m', 'release');
  const commit = git('rev-parse', 'HEAD');
  git('tag', '-a', 'source-v1', '-m', 'release');
  git('tag', 'source-v2');
  writeFileSync(marker, 'later');
  git('commit', '-am', 'later main');
  git('update-ref', 'refs/remotes/origin/main', 'HEAD');
  for (const tag of ['source-v1', 'source-v2']) {
    git('checkout', 'main');
    const result = spawnSync('bash', ['-e', '-c', commands], {
      cwd: folder, encoding: 'utf8',
      env: { ...process.env, GITHUB_REF: `refs/tags/${tag}`, GITHUB_SHA: git('rev-parse', tag) },
    });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(git('rev-parse', 'HEAD'), commit);
    assert.equal(readFileSync(marker, 'utf8'), 'release');
  }
});

test('the repository copy is checked by CI with the Node release tool', () => {
  const ci = readFileSync(path.join(ROOT, '.github/workflows/ci.yaml'), 'utf8');
  assert.ok(ci.includes('run: node scripts/release.mjs check\n'));
  const changeset = readFileSync(path.join(ROOT, '.github/scripts/changeset-check.sh'), 'utf8');
  assert.ok(changeset.includes('node scripts/release.mjs check --tag "$RELEASE_TAG"'));
});

