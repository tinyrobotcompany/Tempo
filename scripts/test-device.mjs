#!/usr/bin/env node
// Throwaway test identity for the live smoke test (design decision 5), following
// docs/DEVICE_CERTIFICATE_SERVICE.md. It never touches a real device.
//
//   node scripts/test-device.mjs create [serial]   new identity; prints the factory workflow inputs
//   node scripts/test-device.mjs status            signed status request
//   node scripts/test-device.mjs certificate       signed request with a CSR for the TLS key
//   node scripts/test-device.mjs address 10.0.0.7  signed RFC1918 address change
//
// Keys stay in the git-ignored build-host/test-device/ (mode 0600). Only public values are printed.
import { execFileSync } from 'node:child_process';
import { createHash, createPrivateKey, createPublicKey, generateKeyPairSync, randomBytes, sign } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const CONTEXT = 'TEMPO-DEVICE-V1\nPOST\n/v1/device\n';
const SUFFIX = 'tempo.tinyrobotcompany.io';
const URL_DEFAULT = `https://enroll.${SUFFIX}/v1/device`;
const ROOT = fileURLToPath(new URL('..', import.meta.url));
const DIR_DEFAULT = path.join(ROOT, 'build-host', 'test-device');

const identity = (dir) => createPrivateKey(readFileSync(path.join(dir, 'identity.pem')));
const publicPem = (key) => createPublicKey(key).export({ type: 'spki', format: 'pem' });

export function deviceIdOf(dir) {
  const der = createPublicKey(identity(dir)).export({ type: 'spki', format: 'der' });
  return createHash('sha256').update(der).digest('hex').slice(0, 32);
}

export function create(dir, serial) {
  if (existsSync(path.join(dir, 'identity.pem'))) throw new Error(`${dir} already exists; reuse it or remove it first`);
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  for (const name of ['identity.pem', 'tls.pem']) {
    const { privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
    writeFileSync(path.join(dir, name), privateKey.export({ type: 'pkcs8', format: 'pem' }), { mode: 0o600, flag: 'wx' });
  }
  return { public_key_base64: Buffer.from(publicPem(identity(dir))).toString('base64'), serial, device_id: deviceIdOf(dir) };
}

// The server accepts exactly one requested extension, the SAN. macOS ships LibreSSL as
// openssl, and a local config can add extensions, so require OpenSSL 3 and use our own config.
function csrFor(dir, id) {
  const version = execFileSync('openssl', ['version']).toString().trim();
  if (!/^OpenSSL ([3-9]|[1-9][0-9])\./.test(version))
    throw new Error(`openssl must be OpenSSL 3 or later (found: ${version}); put Homebrew's openssl@3 first on PATH`);
  const name = `d-${id}.${SUFFIX}`;
  const config = path.join(dir, 'csr.cnf');
  writeFileSync(config, `[req]\ndistinguished_name = dn\nprompt = no\n[dn]\nCN = ${name}\n[ext]\nsubjectAltName = DNS:${name}\n`);
  return execFileSync('openssl', ['req', '-new', '-config', config, '-reqexts', 'ext', '-key', path.join(dir, 'tls.pem')],
    { stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, OPENSSL_CONF: config } }).toString();
}

export function signedRequest(dir, action, extra = {}, now = Math.floor(Date.now() / 1000)) {
  if (!['status', 'certificate', 'address'].includes(action)) throw new Error(`Unknown action ${action}: use status, certificate or address`);
  if (action === 'address' && typeof extra.address !== 'string') throw new Error('address needs an RFC1918 IPv4 address');
  const id = deviceIdOf(dir);
  const fields = { device_id: id, nonce: randomBytes(32).toString('hex'), issued_at: now, action };
  if (action === 'certificate') fields.csr = csrFor(dir, id);
  if (action === 'address') fields.address = extra.address;
  const body = JSON.stringify(fields);
  const signature = sign('sha256', Buffer.from(CONTEXT + body), identity(dir)).toString('base64');
  return { body, signature };
}

export async function send(dir, action, extra = {}, url = URL_DEFAULT) {
  const { body, signature } = signedRequest(dir, action, extra);
  const response = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Tempo-Signature': signature }, body });
  return { status: response.status, body: await response.text() };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [command, argument] = process.argv.slice(2);
  try {
    if (command === 'create') console.log(JSON.stringify(create(DIR_DEFAULT, argument ?? 'smoke-test-1'), null, 2));
    else {
      const reply = await send(DIR_DEFAULT, command, { address: argument });
      console.log(`HTTP ${reply.status}\n${reply.body}`);
      process.exitCode = reply.status < 300 ? 0 : 1;
    }
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
