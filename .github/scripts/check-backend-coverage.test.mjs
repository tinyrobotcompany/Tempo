import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';

const root = path.resolve(import.meta.dirname, '../..');
const script = path.join(root, '.github/scripts/check-backend-coverage.mjs');

function workspace() {
  const base = path.join(root, 'build-host');
  mkdirSync(base, { recursive: true });
  return mkdtempSync(path.join(base, 'coverage-test-'));
}

function trx(dir, name, project, total) {
  writeFileSync(path.join(dir, name), `<?xml version="1.0"?>
<TestRun><TestDefinitions><UnitTest name="t" storage="/x/${project}/bin/Release/net10.0/${project}.dll"/></TestDefinitions>
<ResultSummary outcome="Completed"><Counters total="${total}" executed="${total}" passed="${total}" failed="0"/></ResultSummary></TestRun>`);
}

// lines: [[number, hits, conditionCoverage?]]
function cobertura(dir, name, packages) {
  const body = Object.entries(packages).map(([pkg, lines]) => `<package name="${pkg}"><classes>
<class name="${pkg}.C" filename="src/${pkg}/C.cs"><lines>${lines.map(([n, hits, cond]) =>
    `<line number="${n}" hits="${hits}"${cond ? ` branch="True" condition-coverage="${cond}"` : ' branch="False"'}/>`).join('')}</lines></class>
</classes></package>`).join('');
  mkdirSync(path.join(dir, name), { recursive: true });
  writeFileSync(path.join(dir, name, 'coverage.cobertura.xml'), `<?xml version="1.0"?><coverage><packages>${body}</packages></coverage>`);
}

function thresholds(dir, value) {
  const file = path.join(dir, 'thresholds.json');
  writeFileSync(file, JSON.stringify(value));
  return file;
}

function run(dir, thresholdFile, projects) {
  return spawnSync(process.execPath, [script, dir, thresholdFile, ...projects], { encoding: 'utf8' });
}

function withWorkspace(body) {
  const dir = workspace();
  try { body(dir); } finally { rmSync(dir, { recursive: true, force: true }); }
}

const layer = 'Tempo.Certificates.Domain';
const tests = 'Tempo.Certificates.Domain.Tests';

test('passes when every test project ran tests and every layer meets its floor', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 3);
  cobertura(dir, 'one', { [layer]: [[1, 1], [2, 1], [3, 1, '100% (2/2)']] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /Tempo\.Certificates\.Domain: lines 100\.0% branches 100\.0%/);
}));

test('fails when a test project ran zero tests', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 0);
  cobertura(dir, 'one', { [layer]: [[1, 1]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Domain\.Tests ran no tests/);
}));

test('fails when a test project produced no results at all', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 2);
  cobertura(dir, 'one', { [layer]: [[1, 1]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests, 'Tempo.Certificates.Application.Tests']);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Application\.Tests ran no tests/);
}));

test('fails when line or branch coverage is below the layer floor', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'lines', { [layer]: [[1, 1], [2, 0]] });
  let result = run(dir, thresholds(dir, { overall: 0, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Domain lines 50\.0% < 95%/);
  rmSync(path.join(dir, 'lines'), { recursive: true });
  cobertura(dir, 'branches', { [layer]: [[1, 1, '50% (1/2)']] });
  result = run(dir, thresholds(dir, { overall: 0, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Domain branches 50\.0% < 95%/);
}));

test('merges coverage of the same line from several test projects', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1], [2, 0], [3, 1, '50% (1/2)']] });
  cobertura(dir, 'two', { [layer]: [[1, 0], [2, 1], [3, 1, '50% (1/2)']] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  // Branch hits merge per line as a maximum, never a sum: 50% stays 50%.
  assert.equal(result.status, 1);
  assert.match(result.stdout, /lines 100\.0% branches 50\.0%/);
}));

test('fails when the overall floor is missed even if each layer passes', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1]], 'Tempo.Certificates.Other': [[1, 0], [2, 0]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /overall lines 33\.3% < 80%/);
}));

test('a gated layer without coverage data fails unless it is declared pending', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1]] });
  const app = 'Tempo.Certificates.Application';
  let result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95, [app]: 90 } }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Application has no coverage data/);
  result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95, [app]: 90 }, pending: [app] }), [tests]);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /Tempo\.Certificates\.Application: pending \(no code yet\)/);
}));

test('a pending layer that now has code must be gated, not skipped', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 }, pending: [layer] }), [tests]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Tempo\.Certificates\.Domain is marked pending but has code/);
}));

test('test assemblies and generated files never count as covered code', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1]], [tests]: [[1, 0], [2, 0]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 0, result.stderr);
  assert.doesNotMatch(result.stdout, /Domain\.Tests:/);
}));

test('rejects missing arguments and unreadable thresholds', () => withWorkspace(dir => {
  assert.equal(spawnSync(process.execPath, [script], { encoding: 'utf8' }).status, 2);
  const result = run(dir, path.join(dir, 'missing.json'), [tests]);
  assert.equal(result.status, 2);
}));

test('matches test assemblies case-insensitively, as Microsoft.Testing.Platform lowercases TRX paths', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests.toLowerCase(), 2);
  cobertura(dir, 'one', { [layer]: [[1, 1]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 0, result.stderr);
}));

test('only first-party Tempo.Certificates code counts towards the overall floor', () => withWorkspace(dir => {
  trx(dir, 'a.trx', tests, 1);
  cobertura(dir, 'one', { [layer]: [[1, 1]], 'xunit.v3.core': [[1, 0], [2, 0]] });
  const result = run(dir, thresholds(dir, { overall: 80, layers: { [layer]: 95 } }), [tests]);
  assert.equal(result.status, 0, result.stderr);
}));
