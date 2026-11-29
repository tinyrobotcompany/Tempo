// Exercise the real pre-commit hook in isolated repositories, without network or hardware.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const HOOK = fileURLToPath(new URL('../../.githooks/pre-commit', import.meta.url));
let repo;
const git = (...args) => {
  const result = spawnSync('git', ['-C', repo, ...args],
    { env: { ...process.env, HOOK_TEST_LOG: path.join(repo, 'ran.log') }, encoding: 'utf8' });
  return { status: result.status, output: result.stdout + result.stderr };
};

beforeEach(() => {
  repo = mkdtempSync(path.join(os.tmpdir(), 'tempo-hook-'));
  git('init', '-b', 'main');
  git('config', 'user.name', 'Hook Test');
  git('config', 'user.email', 'hook@example.invalid');
  mkdirSync(path.join(repo, '.githooks'));
  copyFileSync(HOOK, path.join(repo, '.githooks/pre-commit'));
  chmodSync(path.join(repo, '.githooks/pre-commit'), 0o755);
  git('config', 'core.hooksPath', '.githooks');
  mkdirSync(path.join(repo, 'scripts'));
  writeFileSync(path.join(repo, 'scripts/test-all.sh'),
    '#!/bin/bash\nset -eu\ncd "$(dirname "$0")/.."\ngrep -qx pass case.txt\necho ran >> "$HOOK_TEST_LOG"\n');
  writeFileSync(path.join(repo, 'case.txt'), 'pass\n');
  git('add', '.');
});
afterEach(() => rmSync(repo, { recursive: true, force: true }));

test('every commit runs the tests', () => {
  for (const index of [0, 1]) {
    const result = git('commit', '--allow-empty', '-m', `test: ${index}`);
    assert.equal(result.status, 0, result.output);
  }
  assert.equal(readFileSync(path.join(repo, 'ran.log'), 'utf8'), 'ran\nran\n');
});

test('an unstaged fix cannot hide a staged failure', () => {
  writeFileSync(path.join(repo, 'case.txt'), 'fail\n');
  git('add', 'case.txt');
  writeFileSync(path.join(repo, 'case.txt'), 'pass\n');
  assert.notEqual(git('commit', '-m', 'test: staged failure').status, 0);
  assert.equal(readFileSync(path.join(repo, 'case.txt'), 'utf8'), 'pass\n');
});

test('commit -a preserves the Git index environment', () => {
  assert.equal(git('commit', '-m', 'test: initial').status, 0);
  writeFileSync(path.join(repo, 'note.txt'), 'one');
  git('add', 'note.txt');
  assert.equal(git('commit', '-m', 'test: track').status, 0);
  writeFileSync(path.join(repo, 'note.txt'), 'two');
  const result = git('commit', '-a', '-m', 'test: automatic index');
  assert.equal(result.status, 0, result.output);
});

test('a missing runner blocks the commit', () => {
  git('rm', '--cached', 'scripts/test-all.sh');
  assert.notEqual(git('commit', '-m', 'test: missing runner').status, 0);
});
