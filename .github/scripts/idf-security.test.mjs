// Port of tests/test_idf_security.py. scripts/check-idf-security.py is exercised as a black box
// with a stub git on PATH; the passing case uses the real pinned parser from the prepared
// test dependencies, checked by its hash.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const CHECKER = path.join(ROOT, 'scripts/check-idf-security.py');
const source = readFileSync(CHECKER, 'utf8');
const constant = (name) => source.match(new RegExp(`^${name} = '([^']+)'$`, 'm'))[1];
const COMMIT = constant('COMMIT');
const PARSER = constant('PARSER');
const PARSER_SHA256 = constant('PARSER_SHA256');
const sha256 = (data) => createHash('sha256').update(data).digest('hex');

test('build and release share the fixed pin and preflight', () => {
  for (const file of ['.github/workflows/ci.yaml', '.github/workflows/ota-release.yml']) {
    const text = readFileSync(path.join(ROOT, file), 'utf8');
    assert.ok(text.includes('ref: ' + COMMIT), file);
    assert.ok(text.includes('scripts/check-idf-security.py'), file);
    const build = file.endsWith('ota-release.yml') ? 'scripts/secure-build.mjs compile' : 'idf.py -C firmware';
    assert.ok(text.indexOf('scripts/check-idf-security.py') < text.indexOf(build), file);
  }
  const deps = JSON.parse(readFileSync(path.join(ROOT, 'tests/dependencies.json'), 'utf8'));
  assert.ok(deps.find((dep) => dep.name === 'embed.cmake').url.includes(COMMIT));
});

// The pinned parser comes from the dependency-preparation step (tests/dependencies.json),
// never from the network inside a unit test.
function pinnedParser() {
  const cache = process.env.TEMPO_TEST_CACHE || path.join(ROOT, 'build-host/dependencies');
  const file = path.join(cache, 'httpd_parse.c');
  assert.ok(existsSync(file), `${file} is missing: run "python3 scripts/prepare-tests.py" (scripts/test-all.sh does this first)`);
  const parser = readFileSync(file);
  assert.equal(sha256(parser), PARSER_SHA256, `${file} does not match the pinned PARSER_SHA256; rerun python3 scripts/prepare-tests.py`);
  return parser;
}

test('the pinned parser is a prepared dependency at the checked commit', () => {
  const deps = JSON.parse(readFileSync(path.join(ROOT, 'tests/dependencies.json'), 'utf8'));
  const parser = deps.find((dep) => dep.name === 'httpd_parse.c');
  assert.ok(parser, 'tests/dependencies.json must list httpd_parse.c');
  assert.equal(parser.sha256, PARSER_SHA256);
  assert.equal(parser.url, `https://raw.githubusercontent.com/espressif/esp-idf/${COMMIT}/${PARSER}`);
  assert.equal(parser.archive, false);
});

test('old SDK and tampered parser are rejected; the pinned SDK passes', (t) => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-idf-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const sdk = path.join(dir, 'sdk');
  const bin = path.join(dir, 'bin');
  mkdirSync(path.join(sdk, path.dirname(PARSER)), { recursive: true });
  mkdirSync(bin);
  writeFileSync(path.join(bin, 'git'), '#!/bin/sh\n[ "$1 $3 $4" = "-C rev-parse HEAD" ] || exit 64\necho "$FAKE_SDK_COMMIT"\n');
  chmodSync(path.join(bin, 'git'), 0o755);
  writeFileSync(path.join(sdk, PARSER), 'fixture');
  const check = (commit) => spawnSync('python3', [CHECKER, sdk], { encoding: 'utf8',
    env: { ...process.env, PATH: bin + path.delimiter + process.env.PATH, FAKE_SDK_COMMIT: commit } });
  const old = check('fff9895c82d744c7237be8847347bdd1b07c6643');
  assert.notEqual(old.status, 0);
  assert.match(old.stderr, /previous 6\.1/);
  const tampered = check(COMMIT);
  assert.notEqual(tampered.status, 0);
  assert.match(tampered.stderr, /differs/);
  writeFileSync(path.join(sdk, PARSER), pinnedParser());
  const pinned = check(COMMIT);
  assert.equal(pinned.status, 0, pinned.stderr);
  assert.match(pinned.stdout, /PASS: fixed ESP-IDF 6\.1\.1 commit and HTTP parser verified/);
});
