// Python is allowed only for Espressif's own tools and the 3D-printing CAD model. These checks
// keep project Python from coming back.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const ALLOWED = [
  'mechanical/cad/', // 3D printing (build123d)
  'firmware/vendor/', // Espressif's vendored component, unchanged
  'services/certificates/', // Part B: replaced by the .NET backend, then deleted
];

test('no Python file exists outside the allowed folders', () => {
  const files = execFileSync('git', ['ls-files', '*.py'], { cwd: ROOT, encoding: 'utf8' }).split('\n').filter(Boolean);
  assert.deepEqual(files.filter((file) => !ALLOWED.some((prefix) => file.startsWith(prefix))), []);
});

test('the full suite runs no project Python', () => {
  const suite = readFileSync(path.join(ROOT, 'scripts/test-all.sh'), 'utf8');
  assert.doesNotMatch(suite, /\bpython3?\s/, 'scripts/test-all.sh must not run python or python3');
  assert.doesNotMatch(suite, /tests\/test_\*\.py/);
});
