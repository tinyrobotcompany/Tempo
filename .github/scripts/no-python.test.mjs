// Python is allowed only for Espressif's own tools and the 3D-printing CAD model. These checks
// keep project Python from coming back.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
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

test('the full suite runs no project Python', () => {
  const suite = readFileSync(path.join(ROOT, 'scripts/test-all.sh'), 'utf8');
  assert.doesNotMatch(suite, /\bpython3?\s/, 'scripts/test-all.sh must not run python or python3');
  assert.doesNotMatch(suite, /tests\/test_\*\.py/);
});

// The Python certificate service was replaced by the .NET backend (cutover C6b) and deleted.
test('the Python certificate service and everything that ran it are gone', () => {
  // Files on disk, so the hook's snapshot (no .git) is checked too. Ignored caches
  // (__pycache__, .pytest_cache) survive a pull in old checkouts and do not count.
  const services = path.join(ROOT, 'services');
  const left = existsSync(services)
    ? readdirSync(services, { recursive: true, withFileTypes: true })
      .filter((entry) => entry.isFile())
      .map((entry) => path.relative(ROOT, path.join(entry.parentPath, entry.name)))
      .filter((file) => !/(^|\/)(__pycache__|\.pytest_cache)\//.test(file))
    : [];
  assert.deepEqual(left, [], 'services/ still holds files');
  assert.ok(!existsSync(path.join(ROOT, 'scripts/test-certificates.sh')), 'scripts/test-certificates.sh still exists');
  for (const file of ['.github/dependabot.yml', '.github/workflows/ci.yaml', '.github/workflows/security-audit.yaml', 'scripts/test-all.sh']) {
    assert.doesNotMatch(readFileSync(path.join(ROOT, file), 'utf8'), /services\/certificates|test-certificates|pip-audit|setup-python/, file);
  }
});
