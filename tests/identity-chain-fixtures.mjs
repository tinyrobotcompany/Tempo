#!/usr/bin/env node
// Ephemeral CA fixtures for the real firmware installer test; never device provisioning.
// Usage: node tests/identity-chain-fixtures.mjs <dir> prepare|issue|check-csr [length]
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const USAGE = 'Usage: node tests/identity-chain-fixtures.mjs <dir> prepare|issue|check-csr [length]';
const EC_KEY = ['-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256', '-pkeyopt', 'ec_param_enc:named_curve', '-sha256', '-nodes'];

function fixtures(root) {
  const file = (name) => path.join(root, name);
  const run = (...args) => {
    const result = spawnSync('openssl', args, { cwd: root, encoding: 'utf8' });
    if (result.error || result.status !== 0) {
      throw new Error(`openssl ${args[0]} failed: ${result.error?.message ?? result.stderr}`);
    }
    return result.stdout;
  };
  const request = (name) => run('req', '-new', ...EC_KEY, '-keyout', `${name}.key`, '-out', `${name}.csr`, '-subj', `/CN=${name}`);
  const authority = (name) => run('req', '-x509', ...EC_KEY, '-keyout', `${name}.key`, '-out', `${name}.pem`, '-days', '7',
    '-subj', `/CN=${name}`, '-addext', 'basicConstraints=critical,CA:TRUE', '-addext', 'keyUsage=critical,keyCertSign,cRLSign');
  const sign = (name, issuer, csr, extensions, days = '3') => run('x509', '-sha256', '-req', '-in', csr, '-CA', `${issuer}.pem`,
    '-CAkey', `${issuer}.key`, '-CAcreateserial', '-days', days, '-extfile', extensions, '-out', `${name}.pem`);
  const hostname = () => readFileSync(file('hostname.txt'), 'utf8');

  // macOS ships LibreSSL as `openssl`; it cannot build or verify this chain the way the device does.
  const version = run('version').trim();
  if (!/^OpenSSL ([3-9]|[1-9]\d)\./.test(version)) {
    throw new Error(`identity fixtures need OpenSSL 3 or later on PATH; found: ${version}`);
  }

  function prepare() {
    authority('root');
    authority('rogue');
    request('intermediate');
    writeFileSync(file('intermediate.ext'), 'basicConstraints=critical,CA:TRUE,pathlen:0\nkeyUsage=critical,keyCertSign,cRLSign\n');
    sign('intermediate', 'root', 'intermediate.csr', 'intermediate.ext', '5');
    const section = process.platform === 'darwin' ? '.section __TEXT,__const' : '.section .rodata';
    const pem = file('root.pem').replaceAll('\\', '\\\\').replaceAll('"', '\\"');
    writeFileSync(file('roots.S'), `${section}\n.globl _binary_device_roots_pem_start\n_binary_device_roots_pem_start:\n`
      + `.incbin "${pem}"\n.byte 0\n.globl _binary_device_roots_pem_end\n_binary_device_roots_pem_end:\n`);
  }

  // Independent OpenSSL parsing plus signature verification of the actual CSR.
  function checkCsr(length) {
    const name = hostname();
    if (length !== undefined && name.length !== Number(length)) {
      throw new Error(`hostname length ${name.length}, expected ${length}: ${name}`);
    }
    const text = run('req', '-in', 'device.csr', '-verify', '-noout', '-text');
    const subject = run('req', '-in', 'device.csr', '-noout', '-subject', '-nameopt', 'RFC2253').trim();
    if (subject.replace(/^subject=/, '').trim() !== `CN=${name}`) throw new Error(`unexpected CSR subject: ${subject}`);
    const sans = [...text.matchAll(/X509v3 Subject Alternative Name:\s*([^\n]+)/g)].map((match) => match[1]);
    if (sans.length !== 1 || sans[0] !== `DNS:${name}`) throw new Error(`unexpected CSR SAN set: ${JSON.stringify(sans)}`);
    console.log(`PASS: OpenSSL verifies CSR signature and exact CN/single DNS SAN (${name.length} bytes)`);
  }

  function expired(csr, extensions, output) {
    writeFileSync(file('ca-index.txt'), '');
    writeFileSync(file('ca-serial.txt'), '1000\n');
    writeFileSync(file('ca.conf'), '[ca]\ndefault_ca=issuer\n[issuer]\ndatabase=ca-index.txt\nserial=ca-serial.txt\n'
      + 'new_certs_dir=.\ncertificate=intermediate.pem\nprivate_key=intermediate.key\ndefault_md=sha256\npolicy=names\n'
      + '[names]\ncommonName=supplied\n');
    run('ca', '-batch', '-notext', '-config', 'ca.conf', '-in', csr, '-out', `${output}.pem`, '-extfile', extensions,
      '-startdate', '20200101000000Z', '-enddate', '20200102000000Z');
  }

  function issue() {
    const name = hostname();
    const common = 'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\n';
    writeFileSync(file('leaf.ext'), `${common}subjectAltName=DNS:${name}\n`);
    writeFileSync(file('wrong.ext'), `${common}subjectAltName=DNS:wrong.tempo.test\n`);
    sign('leaf', 'intermediate', 'device.csr', 'leaf.ext');
    writeFileSync(file('fullchain.pem'), Buffer.concat([readFileSync(file('leaf.pem')), readFileSync(file('intermediate.pem'))]));
    request('wrong-key');
    for (const [output, issuer, csr, extensions, days] of [
      ['wrong-host', 'intermediate', 'device.csr', 'wrong.ext', '3'],
      ['wrong-key', 'intermediate', 'wrong-key.csr', 'leaf.ext', '3'],
      ['untrusted', 'rogue', 'device.csr', 'leaf.ext', '3'],
      ['expired', 'intermediate', 'device.csr', 'leaf.ext', '3'],
      ['replacement', 'intermediate', 'device.csr', 'leaf.ext', '4'],
    ]) {
      if (output === 'expired') expired(csr, extensions, output);
      else sign(output, issuer, csr, extensions, days);
      const pem = file(`${output}.pem`);
      writeFileSync(pem, Buffer.concat([readFileSync(pem), readFileSync(file(`${issuer}.pem`))]));
    }
    writeFileSync(file('malformed.pem'), 'not a certificate');
  }

  return { prepare, issue, 'check-csr': checkCsr };
}

const [folder, phase, length] = process.argv.slice(2);
try {
  if (!folder || !phase) throw new Error(USAGE);
  const root = path.resolve(folder);
  mkdirSync(root, { recursive: true });
  const phases = fixtures(root);
  if (!Object.hasOwn(phases, phase)) throw new Error(`Unknown fixture phase: ${phase}`);
  phases[phase](length);
} catch (error) {
  console.error(`FAIL: ${error.message}`);
  process.exitCode = 1;
}
