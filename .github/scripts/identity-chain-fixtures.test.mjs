// tests/identity-chain-fixtures.mjs builds the ephemeral CA chain that scripts/test-identity-real.sh
// feeds to the real firmware installer test. Here OpenSSL plays the device: it writes the CSR
// that the firmware test would produce, so every phase runs offline in a scratch folder.
import assert from 'node:assert/strict';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const FIXTURES = path.join(ROOT, 'tests/identity-chain-fixtures.mjs');
const HOST = 'abcdef.tempo.test';

function scratch(t) {
  const base = path.join(ROOT, 'build-host/test-scratch');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'identity-chain-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

const fixtures = (dir, ...args) => spawnSync(process.execPath, [FIXTURES, dir, ...args], { encoding: 'utf8' });
const openssl = (dir, ...args) => {
  const result = spawnSync('openssl', args, { cwd: dir, encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
  return result.stdout;
};

function deviceCsr(dir, host, san = `DNS:${host}`) {
  writeFileSync(path.join(dir, 'hostname.txt'), host);
  openssl(dir, 'req', '-new', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256', '-nodes', '-keyout', 'device.key',
    '-out', 'device.csr', '-subj', `/CN=${host}`, '-addext', `subjectAltName=${san}`);
}

const certificates = (file) => readFileSync(file, 'utf8').match(/-----BEGIN CERTIFICATE-----/g)?.length ?? 0;

test('prepare, check-csr and issue build the full installer fixture set', (t) => {
  const dir = path.join(scratch(t), 'fixtures');
  const prepared = fixtures(dir, 'prepare');
  assert.equal(prepared.status, 0, prepared.stderr);
  for (const name of ['root.pem', 'root.key', 'rogue.pem', 'intermediate.pem', 'intermediate.key', 'roots.S']) {
    assert.ok(existsSync(path.join(dir, name)), name);
  }
  openssl(dir, 'verify', '-CAfile', 'root.pem', 'intermediate.pem');
  assert.match(openssl(dir, 'x509', '-in', 'intermediate.pem', '-noout', '-text'), /CA:TRUE, pathlen:0/);
  const section = process.platform === 'darwin' ? '.section __TEXT,__const' : '.section .rodata';
  assert.equal(readFileSync(path.join(dir, 'roots.S'), 'utf8'), `${section}\n.globl _binary_device_roots_pem_start\n`
    + `_binary_device_roots_pem_start:\n.incbin "${path.join(dir, 'root.pem')}"\n.byte 0\n`
    + '.globl _binary_device_roots_pem_end\n_binary_device_roots_pem_end:\n');

  deviceCsr(dir, HOST);
  const checked = fixtures(dir, 'check-csr', String(HOST.length));
  assert.equal(checked.status, 0, checked.stderr);
  assert.equal(checked.stdout, `PASS: OpenSSL verifies CSR signature and exact CN/single DNS SAN (${HOST.length} bytes)\n`);

  const issued = fixtures(dir, 'issue');
  assert.equal(issued.status, 0, issued.stderr);
  assert.equal(certificates(path.join(dir, 'fullchain.pem')), 2);
  openssl(dir, 'verify', '-CAfile', 'root.pem', '-untrusted', 'intermediate.pem', 'leaf.pem');
  for (const name of ['wrong-host', 'wrong-key', 'untrusted', 'expired', 'replacement']) {
    assert.equal(certificates(path.join(dir, `${name}.pem`)), 2, name);
  }
  assert.match(openssl(dir, 'x509', '-in', 'wrong-host.pem', '-noout', '-ext', 'subjectAltName'), /DNS:wrong\.tempo\.test/);
  assert.match(openssl(dir, 'x509', '-in', 'expired.pem', '-noout', '-enddate'), /Jan +2 00:00:00 2020 GMT/);
  assert.match(openssl(dir, 'x509', '-in', 'untrusted.pem', '-noout', '-issuer'), /CN ?= ?rogue/);
  const deviceKey = openssl(dir, 'req', '-in', 'device.csr', '-noout', '-pubkey');
  assert.equal(openssl(dir, 'x509', '-in', 'leaf.pem', '-noout', '-pubkey'), deviceKey);
  assert.notEqual(openssl(dir, 'x509', '-in', 'wrong-key.pem', '-noout', '-pubkey'), deviceKey);
  assert.equal(readFileSync(path.join(dir, 'malformed.pem'), 'utf8'), 'not a certificate');
});

test('check-csr rejects a wrong length, subject or SAN set', (t) => {
  const dir = scratch(t);
  deviceCsr(dir, HOST);
  const length = fixtures(dir, 'check-csr', '96');
  assert.equal(length.status, 1);
  assert.match(length.stderr, /hostname length 17, expected 96/);
  deviceCsr(dir, HOST, `DNS:${HOST},DNS:extra.tempo.test`);
  const sans = fixtures(dir, 'check-csr');
  assert.equal(sans.status, 1);
  assert.match(sans.stderr, /SAN/);
  writeFileSync(path.join(dir, 'hostname.txt'), 'other.tempo.test');
  const subject = fixtures(dir, 'check-csr');
  assert.equal(subject.status, 1);
  assert.match(subject.stderr, /subject/);
});

test('unknown phases, missing arguments and OpenSSL failures fail with exit 1', (t) => {
  const dir = scratch(t);
  const unknown = fixtures(dir, 'flash');
  assert.equal(unknown.status, 1);
  assert.match(unknown.stderr, /Unknown fixture phase/);
  const missing = spawnSync(process.execPath, [FIXTURES], { encoding: 'utf8' });
  assert.equal(missing.status, 1);
  assert.match(missing.stderr, /Usage: node tests\/identity-chain-fixtures\.mjs <dir> prepare\|issue\|check-csr \[length\]/);
  writeFileSync(path.join(dir, 'hostname.txt'), HOST);
  const noCsr = fixtures(dir, 'check-csr');
  assert.equal(noCsr.status, 1);
  assert.match(noCsr.stderr, /openssl req failed/);
});

test('LibreSSL or OpenSSL older than 3 is refused before any fixture is written', (t) => {
  const dir = scratch(t);
  const bin = path.join(dir, 'bin');
  mkdirSync(bin);
  for (const version of ['LibreSSL 3.3.6', 'OpenSSL 1.1.1w  11 Sep 2023']) {
    writeFileSync(path.join(bin, 'openssl'), `#!/bin/sh\necho '${version}'\n`);
    chmodSync(path.join(bin, 'openssl'), 0o755);
    const out = path.join(dir, 'fixtures');
    const result = spawnSync(process.execPath, [FIXTURES, out, 'prepare'],
      { encoding: 'utf8', env: { ...process.env, PATH: `${bin}${path.delimiter}${process.env.PATH}` } });
    assert.equal(result.status, 1);
    assert.equal(result.stderr, `FAIL: identity fixtures need OpenSSL 3 or later on PATH; found: ${version}\n`);
    assert.ok(!existsSync(path.join(out, 'root.pem')));
  }
});
