import assert from 'node:assert/strict';
import { chmodSync, copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';

import { BINARIES, EXCLUDED, checkCoverage, evaluate, expectedFiles } from '../../scripts/check-coverage.mjs';

const root = path.resolve(import.meta.dirname, '../..');
const script = path.join(root, 'scripts/check-coverage.mjs');

function workspace() {
  const base = path.join(root, 'build-host');
  mkdirSync(base, { recursive: true });
  return mkdtempSync(path.join(base, 'coverage-gate-test-'));
}

test('exact threshold passes but below fails', () => {
  assert.deepEqual(evaluate({ a: { count: 100, covered: 80 } }, ['a'])[1], []);
  assert.deepEqual(evaluate({ a: { count: 100, covered: 79 } }, ['a'])[1], ['a']);
});

test('missing or empty instrumentation fails', () => {
  for (const data of [{}, { a: { count: 0, covered: 0 } }]) {
    assert.throws(() => evaluate(data, ['a']), /Missing executable coverage for a/);
  }
});

test('rows are sorted by path and carry the computed percentage', () => {
  const [rows] = evaluate({ b: { count: 4, covered: 4, percent: 1 }, a: { count: 2, covered: 1 } }, new Set(['b', 'a']));
  assert.deepEqual(rows, [
    { path: 'a', count: 2, covered: 1, percent: 50 },
    { path: 'b', count: 4, covered: 4, percent: 100 },
  ]);
});

test('the gated binaries and exclusions are unchanged', () => {
  assert.deepEqual(BINARIES, ['test_identity_store', 'test_device_identity', 'test_device_enrollment', 'test_phone_dns', 'test_phone_tls', 'test_pairing', 'test_credentials', 'test_update_policy', 'test_update_service', 'test_core', 'test_settings', 'test_network', 'test_weather', 'test_weather_service',
    'test_transport', 'test_transport_service', 'test_transport_json_filter', 'test_phone_protocol', 'test_phone_server', 'ui/test_ui', 'ui/test_map_tiles']);
  assert.deepEqual(Object.keys(EXCLUDED), ['firmware/components/station_core/cities.inc', 'firmware/main/main.c', 'firmware/components/station_core/timezones.c']);
});

function file(fixture, relative, content = '') {
  mkdirSync(path.dirname(path.join(fixture, relative)), { recursive: true });
  writeFileSync(path.join(fixture, relative), content);
}

test('expected files are first-party C sources outside fonts and exclusions', () => {
  const dir = workspace();
  try {
    for (const relative of ['firmware/main/a.c', 'firmware/main/main.c', 'firmware/main/fonts/f.c', 'firmware/main/web/x.js', 'firmware/main/h.h',
      'firmware/components/station_core/cities.inc', 'firmware/components/station_core/timezones.c', 'firmware/components/station_core/core.c',
      'firmware/components/station_core/table.inc', 'firmware/components/station_weather/w.c', 'firmware/other/o.c']) {
      file(dir, relative);
    }
    assert.deepEqual([...expectedFiles(dir)].sort(), [
      'firmware/components/station_core/core.c', 'firmware/components/station_core/table.inc',
      'firmware/components/station_weather/w.c', 'firmware/main/a.c',
    ]);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

const UNIT_PATHS = ['firmware/components/station_core/core.c', 'firmware/main/phone_protocol.c'];
const ALL_PATHS = [...UNIT_PATHS, 'firmware/main/other.c'];

function exportJson(fixture, lines) {
  return JSON.stringify({ data: [{ files: [
    ...Object.entries(lines).map(([relative, [count, covered]]) => ({ filename: path.join(fixture, relative), summary: { lines: { count, covered, percent: 0 } } })),
    { filename: '/elsewhere/lvgl.c', summary: { lines: { count: 10, covered: 0, percent: 0 } } },
  ] }] });
}

function fakeRepo(dir, full, unit) {
  const fixture = path.join(dir, 'repo');
  for (const relative of ALL_PATHS) file(fixture, relative);
  mkdirSync(path.join(fixture, 'scripts'), { recursive: true });
  copyFileSync(script, path.join(fixture, 'scripts/check-coverage.mjs'));
  mkdirSync(path.join(fixture, 'build-host/coverage'), { recursive: true });
  writeFileSync(path.join(dir, 'full.json'), exportJson(fixture, full));
  writeFileSync(path.join(dir, 'unit.json'), exportJson(fixture, unit));
  const bin = path.join(dir, 'bin');
  mkdirSync(bin, { recursive: true });
  writeFileSync(path.join(bin, 'xcrun'), `#!/bin/sh
printf '%s\\n' "$*" >> "${dir}/xcrun.log"
case "$2" in
  export) case "$3" in *unit.profdata) cat "${dir}/unit.json";; *) cat "${dir}/full.json";; esac;;
  show) echo html-noise;;
esac
`);
  chmodSync(path.join(bin, 'xcrun'), 0o755);
  return { fixture, run: () => spawnSync(process.execPath, [path.join(fixture, 'scripts/check-coverage.mjs')], { cwd: dir, env: { ...process.env, PATH: `${bin}:${process.env.PATH}` }, encoding: 'utf8' }) };
}

const GOOD = { 'firmware/components/station_core/core.c': [10, 9], 'firmware/main/phone_protocol.c': [5, 4], 'firmware/main/other.c': [4, 4] };

test('the command line writes both reports and passes when every file meets the floor', () => {
  const dir = workspace();
  try {
    const { fixture, run } = fakeRepo(dir, GOOD, GOOD);
    const result = run();
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.stdout, [
      ' 90.00% firmware/components/station_core/core.c',
      '100.00% firmware/main/other.c',
      ' 80.00% firmware/main/phone_protocol.c',
      'Firmware host coverage: 89.47% (17/19); minimum 80% for EVERY included file',
      'Core unit-only coverage: 86.67%',
      '',
    ].join('\n'));
    const report = JSON.parse(readFileSync(path.join(fixture, 'build-host/coverage/firmware.json'), 'utf8'));
    assert.equal(report.metric, 'executable line coverage (host unit and integration tests)');
    assert.equal(report.minimum_per_file, 80);
    assert.equal(report.count, 19);
    assert.equal(report.covered, 17);
    assert.deepEqual(report.files.map(row => row.path), ['firmware/components/station_core/core.c', 'firmware/main/other.c', 'firmware/main/phone_protocol.c']);
    assert.deepEqual(report.exclusions, EXCLUDED);
    assert.deepEqual(report.other_exclusions, ['generated fonts', 'third-party SDK/LVGL/cJSON', 'test code']);
    const unit = JSON.parse(readFileSync(path.join(fixture, 'build-host/coverage/unit.json'), 'utf8'));
    assert.equal(unit.metric, 'core unit-test executable line coverage (integration profiles excluded)');
    assert.deepEqual(unit.files.map(row => row.path), UNIT_PATHS);

    const calls = readFileSync(path.join(dir, 'xcrun.log'), 'utf8').trim().split('\n');
    const objects = BINARIES.map(name => `-object ${path.join(fixture, 'build-host', name)}`).join(' ');
    const profile = path.join(fixture, 'build-host/coverage/coverage.profdata');
    assert.deepEqual(calls, [
      `llvm-cov export -instr-profile=${profile} ${objects}`,
      `llvm-cov show -instr-profile=${profile} ${objects.replace('-object ', '')} -format=html -output-dir=${path.join(fixture, 'build-host/coverage/html')} ${[...ALL_PATHS].sort().map(p => path.join(fixture, p)).join(' ')}`,
      `llvm-cov export -instr-profile=${path.join(fixture, 'build-host/coverage/unit.profdata')} ${objects}`,
    ]);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the command line fails when a combined or unit-only file is below the floor', () => {
  const dir = workspace();
  try {
    const low = { ...GOOD, 'firmware/main/other.c': [4, 3] };
    const unitLow = { ...GOOD, 'firmware/main/phone_protocol.c': [5, 3] };
    const result = fakeRepo(dir, low, unitLow).run();
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Coverage below 80%: firmware\/main\/other\.c, firmware\/main\/phone_protocol\.c/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the command line fails when a unit-gated file has no unit-only coverage', () => {
  const dir = workspace();
  try {
    const result = fakeRepo(dir, GOOD, { 'firmware/main/other.c': [4, 4] }).run();
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Missing executable coverage for firmware\/components\/station_core\/core\.c/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the command line fails closed when no first-party source is found', () => {
  const dir = workspace();
  try {
    const { fixture, run } = fakeRepo(dir, GOOD, GOOD);
    rmSync(path.join(fixture, 'firmware'), { recursive: true });
    const result = run();
    assert.equal(result.status, 1);
    assert.match(result.stderr, /No first-party firmware sources/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('checkCoverage runs in process with an injected llvm-cov and reports failures in combined then unit order', () => {
  const dir = workspace();
  try {
    const { fixture } = fakeRepo(dir, GOOD, GOOD);
    const calls = [];
    const run = (args, options) => {
      calls.push([args[1], options]);
      if (args[1] === 'show') return '';
      const low = args[2].endsWith('unit.profdata') ? { ...GOOD, 'firmware/main/phone_protocol.c': [5, 3] } : { ...GOOD, 'firmware/main/other.c': [4, 3] };
      return exportJson(fixture, low);
    };
    const lines = [];
    assert.throws(() => checkCoverage({ root: fixture, run, log: line => lines.push(line) }),
      /^Error: Coverage below 80%: firmware\/main\/other\.c, firmware\/main\/phone_protocol\.c$/);
    assert.deepEqual(calls.map(([command]) => command), ['export', 'show', 'export']);
    assert.deepEqual(calls[1][1], { stdio: ['ignore', 'ignore', 'inherit'] });
    assert.equal(lines.at(-1), 'Core unit-only coverage: 80.00%');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
