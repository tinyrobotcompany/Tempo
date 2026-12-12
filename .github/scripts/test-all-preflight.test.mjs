// scripts/test-all.sh must name every tool it needs before any test starts, so a missing tool
// fails at once with a clear message instead of deep inside a suite.
import assert from 'node:assert/strict';
import { chmodSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const TOOLS = ['cc', 'cmake', 'node', 'python3.14', 'openssl', 'actionlint'];

function fakeBin(t, tools) {
  const bin = mkdtempSync(path.join(os.tmpdir(), 'tempo-preflight-'));
  t.after(() => rmSync(bin, { recursive: true, force: true }));
  // The few system commands test-all.sh runs before its tool check.
  for (const system of ['/bin/date', '/bin/mkdir', '/usr/bin/dirname', '/usr/bin/tee']) {
    symlinkSync(system, path.join(bin, path.basename(system)));
  }
  for (const name of tools) {
    writeFileSync(path.join(bin, name), '#!/bin/sh\nexit 0\n');
    chmodSync(path.join(bin, name), 0o755);
  }
  return bin;
}

test('every required tool is checked before the suite starts', (t) => {
  for (const missing of TOOLS) {
    const bin = fakeBin(t, TOOLS.filter((name) => name !== missing));
    const result = spawnSync('/bin/bash', [path.join(ROOT, 'scripts/test-all.sh')],
      { encoding: 'utf8', env: { PATH: bin, TEMPO_TEST_LOGGING: '1' } });
    assert.equal(result.status, 1, missing);
    assert.match(result.stderr, new RegExp(`^Missing required test tool: ${missing.replace('.', '\\.')} `, 'm'), missing);
  }
});

test('LibreSSL as openssl is refused before the suite starts', (t) => {
  const bin = fakeBin(t, TOOLS.filter((name) => name !== 'openssl'));
  writeFileSync(path.join(bin, 'openssl'), "#!/bin/sh\necho 'LibreSSL 3.3.6'\n");
  chmodSync(path.join(bin, 'openssl'), 0o755);
  const result = spawnSync('/bin/bash', [path.join(ROOT, 'scripts/test-all.sh')],
    { encoding: 'utf8', env: { PATH: bin, TEMPO_TEST_LOGGING: '1' } });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /^openssl must be OpenSSL 3 or later \(found: LibreSSL 3\.3\.6\)/m);
});
