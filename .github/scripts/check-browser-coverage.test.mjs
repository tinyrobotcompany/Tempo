import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';

import { check, checkBrowserCoverage } from '../../scripts/check-browser-coverage.mjs';

const root = path.resolve(import.meta.dirname, '../..');
const script = path.join(root, 'scripts/check-browser-coverage.mjs');

test('each module must be present once and at or above the floor', () => {
  check('app.js | 80.00 | 50.00 |', new Set(['app.js']));
  for (const report of ['', 'app.js | 79.99 | 90.00 |']) {
    assert.throws(() => check(report, new Set(['app.js'])), /Missing or below 80% browser line coverage: app\.js/);
  }
  assert.throws(() => check('app.js | 100.00 |', new Set(['app.js', 'new.js'])), /: new\.js$/);
});

test('a module reported twice or only as part of a longer name fails', () => {
  assert.throws(() => check('app.js | 90 |\napp.js | 90 |', ['app.js']), /app\.js/);
  assert.throws(() => check('myapp.js | 90 |', ['app.js']), /app\.js/);
  assert.throws(() => check('appxjs | 90 |', ['app.js']), /app\.js/);
});

test('node test-runner table rows are recognised and failures are listed in sorted order', () => {
  const report = [
    'ℹ start of coverage report',
    'ℹ file          | line % | branch % | funcs % | uncovered lines',
    'ℹ  phone.js     | 100.00 |    90.00 |  100.00 | ',
    'ℹ  editor.js    |  85.5 |    70.00 |   80.00 | 10-12',
  ].join('\n');
  check(report, ['phone.js', 'editor.js']);
  assert.throws(() => check(report, ['zeta.js', 'phone.js', 'alpha.js']), /: alpha\.js, zeta\.js$/);
});

function fakeRepo(dir, modules, report) {
  for (const name of modules) {
    mkdirSync(path.join(dir, 'firmware/main/web/nested'), { recursive: true });
    writeFileSync(path.join(dir, 'firmware/main/web', name), '');
  }
  writeFileSync(path.join(dir, 'firmware/main/web/nested/ignored.js'), '');
  writeFileSync(path.join(dir, 'firmware/main/web/index.html'), '');
  mkdirSync(path.join(dir, 'scripts'), { recursive: true });
  copyFileSync(script, path.join(dir, 'scripts/check-browser-coverage.mjs'));
  mkdirSync(path.join(dir, 'build-host/coverage'), { recursive: true });
  writeFileSync(path.join(dir, 'build-host/coverage/browser.txt'), report);
  return spawnSync(process.execPath, [path.join(dir, 'scripts/check-browser-coverage.mjs')], { encoding: 'utf8' });
}

test('the command line checks every shipped top-level module from the saved report', () => {
  const base = path.join(root, 'build-host');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'browser-gate-test-'));
  try {
    const pass = fakeRepo(path.join(dir, 'pass'), ['a.js', 'b.js'], 'a.js | 90 |\nb.js | 80.0 |\n');
    assert.equal(pass.status, 0, pass.stderr);
    assert.equal(pass.stdout, 'All shipped browser modules meet the 80% executable-line coverage floor.\n');
    const fail = fakeRepo(path.join(dir, 'fail'), ['a.js', 'b.js'], 'a.js | 90 |\n');
    assert.equal(fail.status, 1);
    assert.match(fail.stderr, /Missing or below 80% browser line coverage: b\.js/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('checkBrowserCoverage runs in process against a repository root', () => {
  const base = path.join(root, 'build-host');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'browser-gate-test-'));
  try {
    fakeRepo(dir, ['a.js'], 'a.js | 80 |\n');
    const lines = [];
    checkBrowserCoverage({ root: dir, log: line => lines.push(line) });
    assert.deepEqual(lines, ['All shipped browser modules meet the 80% executable-line coverage floor.']);
    writeFileSync(path.join(dir, 'build-host/coverage/browser.txt'), 'a.js | 79.9 |\n');
    assert.throws(() => checkBrowserCoverage({ root: dir, log: () => {} }), /: a\.js$/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
