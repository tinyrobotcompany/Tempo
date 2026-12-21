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
  'services/certificates/tempo_certificates/', // the replaced Python service, deleted in the next PR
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

// The Python certificate service was replaced by the .NET backend (cutover C6b). Its tests,
// lock files and test runner are gone, and nothing in CI runs or audits it any more.
test('nothing tests, locks or runs the Python certificate service', () => {
  const left = execFileSync('git', ['ls-files', 'services/certificates'], { cwd: ROOT, encoding: 'utf8' }).split('\n').filter(Boolean);
  const kept = (file) => file.startsWith('services/certificates/tempo_certificates/')
    || ['services/certificates/Dockerfile', 'services/certificates/.dockerignore'].includes(file);
  assert.deepEqual(left.filter((file) => !kept(file)), []);
  assert.ok(!existsSync(path.join(ROOT, 'scripts/test-certificates.sh')), 'scripts/test-certificates.sh still exists');
  for (const file of ['.github/dependabot.yml', '.github/workflows/ci.yaml', '.github/workflows/security-audit.yaml', 'scripts/test-all.sh']) {
    assert.doesNotMatch(readFileSync(path.join(ROOT, file), 'utf8'), /services\/certificates|test-certificates|pip-audit|setup-python/, file);
  }
});
