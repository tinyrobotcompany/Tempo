// Tests scripts/test-device.mjs, the throwaway identity for the live smoke test
// (design decision 5): keys stay private, the device ID and signatures follow
// docs/DEVICE_CERTIFICATE_SERVICE.md exactly. No network: a local server stands in.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash, createPublicKey, verify } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, statSync } from 'node:fs';
import { createServer } from 'node:http';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { create, deviceIdOf, signedRequest, send } from '../../scripts/test-device.mjs';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
const CONTEXT = 'TEMPO-DEVICE-V1\nPOST\n/v1/device\n';

function scratch(t) {
  const dir = mkdtempSync(path.join(ROOT, 'build-host', 'test-device-test-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

test('create keeps both keys private and prints only the factory inputs', (t) => {
  const dir = scratch(t);
  const out = create(dir, 'smoke-test-1');
  for (const name of ['identity.pem', 'tls.pem']) assert.equal(statSync(path.join(dir, name)).mode & 0o777, 0o600);
  const pem = Buffer.from(out.public_key_base64, 'base64').toString();
  assert.match(pem, /^-----BEGIN PUBLIC KEY-----\n/);
  assert.doesNotMatch(JSON.stringify(out), /PRIVATE/i);
  assert.deepEqual(Object.keys(out).sort(), ['device_id', 'public_key_base64', 'serial']);
  assert.equal(out.serial, 'smoke-test-1');
});

test('the device ID is what scripts/factory-register.sh derives with openssl', (t) => {
  const dir = scratch(t);
  const out = create(dir, 'smoke-test-1');
  const pem = Buffer.from(out.public_key_base64, 'base64').toString();
  const der = execFileSync('openssl', ['pkey', '-pubin', '-outform', 'DER'], { input: pem });
  assert.equal(out.device_id, createHash('sha256').update(der).digest('hex').slice(0, 32));
  assert.equal(deviceIdOf(dir), out.device_id);
});

test('a signed request carries exactly the contract fields and verifies over the context', (t) => {
  const dir = scratch(t);
  const { device_id: id, public_key_base64: b64 } = create(dir, 'smoke-test-1');
  const { body, signature } = signedRequest(dir, 'address', { address: '10.0.0.7' }, 1_800_000_000);
  const fields = JSON.parse(body);
  assert.deepEqual(Object.keys(fields).sort(), ['action', 'address', 'device_id', 'issued_at', 'nonce']);
  assert.equal(fields.device_id, id);
  assert.equal(fields.issued_at, 1_800_000_000);
  assert.match(fields.nonce, /^[0-9a-f]{64}$/);
  const key = createPublicKey(Buffer.from(b64, 'base64').toString());
  assert.ok(verify('sha256', Buffer.from(CONTEXT + body), key, Buffer.from(signature, 'base64')));
  assert.ok(!verify('sha256', Buffer.from(body), key, Buffer.from(signature, 'base64')));
});

test('every request uses a fresh nonce', (t) => {
  const dir = scratch(t);
  create(dir, 'smoke-test-1');
  const nonces = new Set(Array.from({ length: 5 }, () => JSON.parse(signedRequest(dir, 'status').body).nonce));
  assert.equal(nonces.size, 5);
});

test('a certificate request carries a CSR for the TLS key with exactly the assigned name', (t) => {
  const dir = scratch(t);
  const { device_id: id } = create(dir, 'smoke-test-1');
  const { csr } = JSON.parse(signedRequest(dir, 'certificate').body);
  const text = execFileSync('openssl', ['req', '-noout', '-text', '-verify'], { input: csr, stdio: ['pipe', 'pipe', 'pipe'] }).toString();
  const name = `d-${id}.tempo.tinyrobotcompany.io`;
  assert.match(text, new RegExp(`Subject: CN ?= ?${name.replaceAll('.', '\\.')}\\n`));
  assert.match(text, new RegExp(`DNS:${name.replaceAll('.', '\\.')}\\n`));
  assert.match(text, /prime256v1|P-256/);
  const tlsPublic = execFileSync('openssl', ['pkey', '-in', path.join(dir, 'tls.pem'), '-pubout']).toString();
  assert.equal(execFileSync('openssl', ['req', '-pubkey', '-noout'], { input: csr }).toString(), tlsPublic);
});

test('unknown actions and missing addresses are refused before anything is signed', (t) => {
  const dir = scratch(t);
  create(dir, 'smoke-test-1');
  assert.throws(() => signedRequest(dir, 'delete'), /action/);
  assert.throws(() => signedRequest(dir, 'address'), /address/);
});

test('send posts the signed bytes with the signature header and returns the reply', async (t) => {
  const dir = scratch(t);
  const { public_key_base64: b64 } = create(dir, 'smoke-test-1');
  let seen;
  const server = createServer((request, response) => {
    let data = '';
    request.on('data', (chunk) => { data += chunk; });
    request.on('end', () => {
      seen = { method: request.method, url: request.url, type: request.headers['content-type'], signature: request.headers['x-tempo-signature'], data };
      response.writeHead(200, { 'content-type': 'application/json' }).end('{"status":"ok"}');
    });
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(() => server.close());
  const reply = await send(dir, 'status', {}, `http://127.0.0.1:${server.address().port}/v1/device`);
  assert.deepEqual(reply, { status: 200, body: '{"status":"ok"}' });
  assert.equal(seen.method, 'POST');
  assert.equal(seen.url, '/v1/device');
  assert.equal(seen.type, 'application/json');
  const key = createPublicKey(Buffer.from(b64, 'base64').toString());
  assert.ok(verify('sha256', Buffer.from(CONTEXT + seen.data), key, Buffer.from(seen.signature, 'base64')));
  assert.equal(JSON.parse(seen.data).action, 'status');
});

test('create refuses to overwrite an existing identity', (t) => {
  const dir = scratch(t);
  create(dir, 'smoke-test-1');
  const before = readFileSync(path.join(dir, 'identity.pem'));
  assert.throws(() => create(dir, 'smoke-test-1'), /exists/);
  assert.deepEqual(readFileSync(path.join(dir, 'identity.pem')), before);
});
