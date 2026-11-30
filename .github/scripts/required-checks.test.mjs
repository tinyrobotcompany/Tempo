// Required contexts must be real PR job names, or merging main becomes impossible.
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import test from 'node:test';

const workflows = new URL('../workflows/', import.meta.url);
const read = file => readFileSync(new URL(file, workflows), 'utf8');
const jobNames = text => [...text.matchAll(/^ {4}name: (.+)$/gm)].map(([, name]) => name.replace(/^(['"])(.*)\1$/, '$2'));
const runsOnPullRequests = text => /^ {2}pull_request(_target)?:/m.test(text);

test('every required check is the name of a job that runs on pull requests', () => {
  const required = JSON.parse(readFileSync(new URL('../required-checks.json', import.meta.url), 'utf8'));
  assert.deepEqual(required, ['Required', 'Codex Review']);
  const prJobs = readdirSync(workflows).filter(file => /\.ya?ml$/.test(file)).map(read)
    .filter(runsOnPullRequests).flatMap(jobNames);
  for (const name of required) assert.equal(prJobs.filter(job => job === name).length, 1, name);
});

test('CI reports one job per concern on pull requests', () => {
  assert.deepEqual(jobNames(read('ci.yaml')),
    ['PR Rules', 'Unit Tests', 'Security', 'ESP32-P4 Build', 'Infrastructure', 'Required']);
  assert.deepEqual(jobNames(read('security-audit.yaml')), ['Security']);
  assert.ok(!readdirSync(workflows).includes('pr-checks.yaml'), 'PR rules now run inside CI');
});
