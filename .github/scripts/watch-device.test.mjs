import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';
import { buildAndFlash, fingerprint } from '../../scripts/watch-device.mjs';

let root;
let table;
let source;
const write = (name, text) => {
  mkdirSync(path.dirname(path.join(root, name)), { recursive: true });
  writeFileSync(path.join(root, name), text);
};
const quietly = action => {
  const log = console.log;
  console.log = () => {};
  try { return action(); } finally { console.log = log; }
};

beforeEach(() => {
  root = mkdtempSync(path.join(os.tmpdir(), 'tempo-watcher-'));
  table = path.join(root, 'firmware/build/partition_table/partition-table.bin');
  source = path.join(root, 'firmware/main/main.c');
  write('firmware/build/partition_table/partition-table.bin', 'original');
  write('firmware/main/main.c', 'initial');
});
afterEach(() => rmSync(root, { recursive: true, force: true }));

test('vendor patch changes are watched', () => {
  write('firmware/vendor/adapter/src/bridge.c', 'before');
  const before = fingerprint(root);
  write('firmware/vendor/adapter/src/bridge.c', 'after');
  assert.notEqual(fingerprint(root), before);
});

test('phone assets and installer are watched', () => {
  for (const name of ['firmware/main/web/app.js', 'firmware/main/web/index.html', 'firmware/main/web/style.css']) {
    let before = fingerprint(root);
    write(name, 'before');
    assert.notEqual(fingerprint(root), before, name);
    before = fingerprint(root);
    write(name, 'after');
    assert.notEqual(fingerprint(root), before, name);
  }
});

test('configuration, partitions and the private .env are watched; other files are not', () => {
  for (const name of ['firmware/sdkconfig', 'firmware/sdkconfig.defaults', 'firmware/CMakeLists.txt',
    'firmware/partitions.csv', '.env', 'firmware/components/core/x.cmake', 'firmware/main/idf_component.yml']) {
    const before = fingerprint(root);
    write(name, name);
    assert.notEqual(fingerprint(root), before, name);
  }
  for (const name of ['firmware/sdkconfig.old', 'firmware/README.md', 'firmware/build/x.c',
    'firmware/managed_components/lvgl/x.c', 'firmware/main/notes.md', 'firmware/main/.c']) {
    const before = fingerprint(root);
    write(name, name);
    assert.equal(fingerprint(root), before, name);
  }
});

function recorder(effect = () => {}, status = 0) {
  const calls = [];
  const run = (argv, options) => { calls.push({ argv, options }); effect(); return { status }; };
  return { calls, run };
}

test('failed build never flashes', () => {
  const { calls, run } = recorder(undefined, 1);
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(calls.length, 1);
});

test('changed partitions never flash', () => {
  const { calls, run } = recorder(() => writeFileSync(table, 'changed'));
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(calls.length, 1);
});

test('partition rejection survives retry', () => {
  const { run } = recorder(() => writeFileSync(table, 'changed'));
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(readFileSync(path.join(root, 'build-host/watch-partition-table.bin'), 'utf8'), 'original');
});

test('changed source never flashes a stale build', () => {
  const { calls, run } = recorder(() => writeFileSync(source, 'new'));
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(calls.length, 1);
});

test('success only flashes the application', () => {
  const { calls, run } = recorder();
  assert.equal(quietly(() => buildAndFlash('port', run, root)), true);
  assert.deepEqual(calls.map(call => call.argv), [
    [path.join(root, 'scripts/idf.sh'), 'build'],
    [path.join(root, 'scripts/idf.sh'), '-p', 'port', 'app-flash']]);
  assert.equal(calls[0].options.cwd, root);
});

test('a missing first-flash partition table refuses to build', () => {
  rmSync(table);
  const { calls, run } = recorder();
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(calls.length, 0);
});

test('a failed flash is reported as a failure', () => {
  let count = 0;
  const run = () => ({ status: count++ === 0 ? 0 : 2 });
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(count, 2);
});

test('an existing partition baseline is kept, not replaced by the current table', () => {
  write('build-host/watch-partition-table.bin', 'recorded');
  const { calls, run } = recorder();
  assert.equal(quietly(() => buildAndFlash('port', run, root)), false);
  assert.equal(calls.length, 1);
  assert.equal(readFileSync(path.join(root, 'build-host/watch-partition-table.bin'), 'utf8'), 'recorded');
});
