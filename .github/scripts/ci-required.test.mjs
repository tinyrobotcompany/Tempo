import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { requiredFailures } from './ci-required.mjs';

const SCRIPT = fileURLToPath(new URL('./ci-required.mjs', import.meta.url));

function results({ firmware = 'true', infrastructure = 'false', security = 'true' } = {}) {
  const selected = flag => (flag === 'true' ? 'success' : 'skipped');
  return {
    changes: { result: 'success', outputs: { firmware, infrastructure, security } },
    'host-tests': { result: 'success', outputs: {} },
    firmware: { result: selected(firmware), outputs: {} },
    infrastructure: { result: selected(infrastructure), outputs: {} },
    security: { result: selected(security), outputs: {} },
  };
}

test('passes only when every selected job succeeded and every unselected job was skipped', () => {
  for (const firmware of ['true', 'false'])
    for (const infrastructure of ['true', 'false'])
      for (const security of ['true', 'false'])
        assert.deepEqual(requiredFailures(results({ firmware, infrastructure, security })), [],
          `${firmware}/${infrastructure}/${security}`);
});

test('always-selected jobs must succeed', () => {
  for (const job of ['changes', 'host-tests']) {
    for (const outcome of ['failure', 'cancelled', 'skipped']) {
      const input = results();
      input[job].result = outcome;
      assert.notDeepEqual(requiredFailures(input), [], `${job} ${outcome}`);
    }
  }
});

test('a selected job that was skipped, cancelled or failed blocks; so does an unselected job that ran', () => {
  for (const job of ['firmware', 'infrastructure', 'security']) {
    for (const outcome of ['skipped', 'cancelled', 'failure']) {
      const input = results({ [job]: 'true' });
      input[job].result = outcome;
      assert.deepEqual(requiredFailures(input), [job], `${job} selected, ${outcome}`);
    }
    for (const outcome of ['success', 'failure', 'cancelled']) {
      const input = results({ [job]: 'false' });
      input[job].result = outcome;
      assert.deepEqual(requiredFailures(input), [job], `${job} unselected, ${outcome}`);
    }
  }
});

test('missing jobs or unreadable selection flags fail closed', () => {
  for (const job of ['changes', 'host-tests', 'firmware', 'infrastructure', 'security']) {
    const input = results();
    delete input[job];
    assert.notDeepEqual(requiredFailures(input), [], job);
  }
  for (const flag of ['firmware', 'infrastructure', 'security']) {
    for (const value of [undefined, '', 'yes']) {
      const input = results();
      input.changes.outputs[flag] = value;
      assert.notDeepEqual(requiredFailures(input), [], `${flag}=${value}`);
    }
  }
  const noOutputs = results();
  delete noOutputs.changes.outputs;
  assert.notDeepEqual(requiredFailures(noOutputs), []);
});

test('the command exits non-zero and names the failing jobs', () => {
  const run = value => spawnSync(process.execPath, [SCRIPT],
    { env: { ...process.env, CHECK_RESULTS: value }, encoding: 'utf8' });
  assert.equal(run(JSON.stringify(results())).status, 0);
  const failing = results();
  failing.security.result = 'cancelled';
  const result = run(JSON.stringify(failing));
  assert.equal(result.status, 1);
  assert.match(result.stderr, /security/);
  for (const value of ['', 'not json', '[]', 'null']) assert.notEqual(run(value).status, 0, value);
});
