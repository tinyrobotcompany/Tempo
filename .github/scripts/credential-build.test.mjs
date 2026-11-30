import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import test from 'node:test';

const read = name => readFileSync(new URL(`../../${name}`, import.meta.url), 'utf8');

test('firmware never reads .env or compiles the transport key', () => {
  const cmake = read('firmware/main/CMakeLists.txt');
  assert.ok(!cmake.includes('.env'));
  assert.ok(!cmake.includes('generate_transport_config'));
  const source = read('firmware/main/transport_service.c');
  assert.ok(!source.includes('STATION_PRIM_API_KEY'));
  assert.ok(source.includes('station_credential_get'));
  assert.equal(existsSync(new URL('../../scripts/generate_transport_config.py', import.meta.url)), false);
});
