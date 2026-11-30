#!/usr/bin/env node
// Backend coverage and test-count gate.
// Usage: check-backend-coverage.mjs <results-dir> <thresholds.json> <TestProject>...
// - every named test project must have run at least one test (TRX counters);
// - coverage from all cobertura files is merged per source line (max hits,
//   max covered branches), then each gated layer must meet its floor for both
//   lines and branches, and all non-test code must meet the overall floor;
// - a layer listed in "pending" must have no code yet; any other gated layer
//   must have coverage data.
import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';

function usage(message) {
  console.error(message);
  process.exit(2);
}

const [resultsDir, thresholdFile, ...testProjects] = process.argv.slice(2);
if (!resultsDir || !thresholdFile || testProjects.length === 0) {
  usage('usage: check-backend-coverage.mjs <results-dir> <thresholds.json> <TestProject>...');
}
let thresholds;
try {
  thresholds = JSON.parse(readFileSync(thresholdFile, 'utf8'));
} catch {
  usage(`cannot read thresholds: ${thresholdFile}`);
}
const layers = thresholds.layers ?? {};
const pending = new Set(thresholds.pending ?? []);
const overallFloor = Number(thresholds.overall ?? 0);

function files(dir, predicate) {
  const found = [];
  for (const entry of readdirSync(dir)) {
    const full = path.join(dir, entry);
    if (statSync(full).isDirectory()) found.push(...files(full, predicate));
    else if (predicate(entry)) found.push(full);
  }
  return found;
}

const attribute = (tag, name) => tag.match(new RegExp(`\\b${name}="([^"]*)"`))?.[1];
const failures = [];

// Test counts: a project counts only when a TRX names its assembly and ran tests.
const ran = new Map(testProjects.map(project => [project, 0]));
for (const file of files(resultsDir, name => name.endsWith('.trx'))) {
  const text = readFileSync(file, 'utf8');
  const lowered = text.toLowerCase();
  const total = Number(attribute(text.match(/<Counters\b[^>]*>/)?.[0] ?? '', 'total') ?? 0);
  for (const project of testProjects) {
    if (lowered.includes(`${project.toLowerCase()}.dll`)) ran.set(project, ran.get(project) + total);
  }
}
for (const [project, total] of ran) {
  if (!(total > 0)) failures.push(`${project} ran no tests`);
}

// Coverage, merged per package and source line.
const packages = new Map();
for (const file of files(resultsDir, name => name.endsWith('.cobertura.xml'))) {
  const text = readFileSync(file, 'utf8');
  for (const pkg of text.matchAll(/<package\b([^>]*)>([\s\S]*?)<\/package>/g)) {
    const name = attribute(pkg[1], 'name');
    if (!name || !name.startsWith('Tempo.Certificates.') || name.endsWith('.Tests')) continue;
    const lines = packages.get(name) ?? new Map();
    packages.set(name, lines);
    for (const cls of pkg[2].matchAll(/<class\b([^>]*)>([\s\S]*?)<\/class>/g)) {
      const source = attribute(cls[1], 'filename') ?? '';
      if (/\.g\.cs$/.test(source)) continue;
      for (const line of cls[2].matchAll(/<line\b[^>]*\/?>/g)) {
        const key = `${source}:${attribute(line[0], 'number')}`;
        const hits = Number(attribute(line[0], 'hits') ?? 0);
        const condition = attribute(line[0], 'condition-coverage')?.match(/\((\d+)\/(\d+)\)/);
        const previous = lines.get(key) ?? { hits: 0, covered: 0, branches: 0 };
        lines.set(key, {
          hits: Math.max(previous.hits, hits),
          covered: Math.max(previous.covered, condition ? Number(condition[1]) : 0),
          branches: Math.max(previous.branches, condition ? Number(condition[2]) : 0),
        });
      }
    }
  }
}

function measure(entries) {
  let lines = 0, coveredLines = 0, branches = 0, coveredBranches = 0;
  for (const line of entries) {
    lines += 1;
    if (line.hits > 0) coveredLines += 1;
    branches += line.branches;
    coveredBranches += line.covered;
  }
  const percent = (part, whole) => (whole === 0 ? 100 : (100 * part) / whole);
  return { lines, line: percent(coveredLines, lines), branch: percent(coveredBranches, branches) };
}

for (const [name, floor] of Object.entries(layers)) {
  const lines = packages.get(name);
  const hasCode = lines !== undefined && lines.size > 0;
  if (pending.has(name)) {
    if (hasCode) failures.push(`${name} is marked pending but has code; gate it`);
    else console.log(`${name}: pending (no code yet)`);
    continue;
  }
  if (!hasCode) {
    failures.push(`${name} has no coverage data`);
    continue;
  }
  const result = measure(lines.values());
  console.log(`${name}: lines ${result.line.toFixed(1)}% branches ${result.branch.toFixed(1)}% (floor ${floor}%)`);
  if (result.line < floor) failures.push(`${name} lines ${result.line.toFixed(1)}% < ${floor}%`);
  if (result.branch < floor) failures.push(`${name} branches ${result.branch.toFixed(1)}% < ${floor}%`);
}

const all = [...packages.values()].flatMap(lines => [...lines.values()]);
const overall = measure(all);
console.log(`overall: lines ${overall.line.toFixed(1)}% branches ${overall.branch.toFixed(1)}% (floor ${overallFloor}%)`);
if (overall.line < overallFloor) failures.push(`overall lines ${overall.line.toFixed(1)}% < ${overallFloor}%`);
if (overall.branch < overallFloor) failures.push(`overall branches ${overall.branch.toFixed(1)}% < ${overallFloor}%`);

if (failures.length > 0) {
  for (const failure of failures) console.error(`FAIL: ${failure}`);
  process.exit(1);
}
console.log('PASS: backend tests ran and coverage floors hold');
