// Python is allowed only for Espressif's own tools and the 3D-printing CAD model. These checks
// keep project Python from coming back.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const ALLOWED = [
  'mechanical/cad/', // 3D printing (build123d)
  'firmware/vendor/', // Espressif's vendored component, unchanged
];

test('no Python file exists outside the allowed folders', () => {
  const files = execFileSync('git', ['ls-files', '*.py'], { cwd: ROOT, encoding: 'utf8' }).split('\n').filter(Boolean);
  assert.deepEqual(files.filter((file) => !ALLOWED.some((prefix) => file.startsWith(prefix))), []);
});

// Python manifests (the global rule): only the CAD model's and Espressif's esptool lock.
const MANIFESTS = ['mechanical/cad/pyproject.toml', 'mechanical/cad/uv.lock', 'tests/esptool-requirements.txt'];
test('no Python manifest exists outside the allowed ones', () => {
  const files = execFileSync('git', ['ls-files', '*requirements*.txt', '*requirements*.in', '*pyproject.toml',
    '*setup.py', '*setup.cfg', '*Pipfile', '*Pipfile.lock', '*uv.lock', '*poetry.lock'], { cwd: ROOT, encoding: 'utf8' })
    .split('\n').filter(Boolean);
  assert.deepEqual(files.filter((file) => !MANIFESTS.includes(file)), []);
});

test('the full suite runs no project Python', () => {
  const suite = readFileSync(path.join(ROOT, 'scripts/test-all.sh'), 'utf8');
  assert.doesNotMatch(suite, /\bpython3?\s/, 'scripts/test-all.sh must not run python or python3');
  assert.doesNotMatch(suite, /tests\/test_\*\.py/);
});

// The Python certificate service was replaced by the .NET backend (cutover C6b) and deleted.
test('the Python certificate service and everything that ran it are gone', () => {
  // The service's .py files are caught by the allowed-folders test above.
  assert.ok(!existsSync(path.join(ROOT, 'scripts/test-certificates.sh')), 'scripts/test-certificates.sh still exists');
  for (const file of ['.github/dependabot.yml', '.github/workflows/ci.yaml', '.github/workflows/security-audit.yaml', 'scripts/test-all.sh']) {
    assert.doesNotMatch(readFileSync(path.join(ROOT, file), 'utf8'), /services\/certificates|test-certificates|pip-audit|setup-python/, file);
  }
});
