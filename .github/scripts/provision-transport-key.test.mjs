// scripts/provision-transport-key.mjs: every case of the former Python test, plus
// the refusal cases, hidden prompts and a real loopback TLS exchange with an ephemeral test CA.
// Only placeholder credentials are used; no output may contain them.
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import https from 'node:https';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { createPrompter, destination, keyFromEnv, main, postCredential } from '../../scripts/provision-transport-key.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const SCRIPT = path.join(ROOT, 'scripts/provision-transport-key.mjs');
const TOKEN = 'a'.repeat(32);
const KEY = 'placeholder-key-do-not-print';
const QR = `https://device.tempo.example.com/#token=${TOKEN}`;
const FAILURE = 'Provisioning failed. Verify the device firmware, current pairing QR and trusted LAN; no credential values logged.';

function scratch(t) {
  const base = path.join(ROOT, 'build-host/test-scratch');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'provision-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

test('pairing destination accepts only the HTTPS DNS setup QR', () => {
  assert.deepEqual(destination(QR), ['https://device.tempo.example.com/api/credential', TOKEN]);
  assert.deepEqual(destination(`https://device.tempo.example.com#token=${TOKEN}`), ['https://device.tempo.example.com/api/credential', TOKEN]);
  assert.deepEqual(destination(`https://device.tempo.example.com:443/#token=${TOKEN}`), ['https://device.tempo.example.com/api/credential', TOKEN]);
  for (const bad of [`https://192.168.1.2/#token=${TOKEN}`, `https://[::1]/#token=${TOKEN}`, `http://tempo.local/#token=${TOKEN}`,
    `http://192.168.1.2/#token=${TOKEN}`, `https://example.com:444/#token=${TOKEN}`, `http://8.8.8.8/#token=${TOKEN}`,
    `http://user@192.168.1.2/#token=${TOKEN}`, 'https://192.168.1.2/#token=x', `https://user:pw@example.com/#token=${TOKEN}`,
    `https://example.com/?a=1#token=${TOKEN}`, `https://example.com/setup#token=${TOKEN}`, 'https://example.com/#token=x',
    `https://example.com/#token=${'A'.repeat(32)}`, 'https://example.com/', 'not a url', '']) {
    assert.throws(() => destination(bad), /Use the|Invalid pairing token/, bad);
  }
  assert.throws(() => destination(`https://10.0.0.1/#token=${TOKEN}`), /not an IP address/);
});

test('key from .env: one valid printable value or a withheld refusal', (t) => {
  const env = path.join(scratch(t), '.env');
  writeFileSync(env, 'IDFM_PRIM_API_KEY=fixture');
  assert.equal(keyFromEnv(env), 'fixture');
  writeFileSync(env, '# comment\nexport IDFM_PRIM_API_KEY = "fixture"\nOTHER=1\n');
  assert.equal(keyFromEnv(env), 'fixture');
  for (const contents of ['IDFM_PRIM_API_KEY=fixture\nIDFM_PRIM_API_KEY=duplicate', '', 'IDFM_PRIM_API_KEY=',
    'IDFM_PRIM_API_KEY=has space', 'IDFM_PRIM_API_KEY=café', `IDFM_PRIM_API_KEY=${'k'.repeat(513)}`]) {
    writeFileSync(env, contents);
    assert.throws(() => keyFromEnv(env), (error) => error.message === 'Expected one valid IDFM_PRIM_API_KEY; credential withheld.'
      && !error.message.includes('duplicate'));
  }
  writeFileSync(env, `IDFM_PRIM_API_KEY=${'k'.repeat(512)}`);
  assert.equal(keyFromEnv(env).length, 512);
});

function capture() {
  const out = { stdout: '', stderr: '' };
  return [out, { stdout: (text) => { out.stdout += text; }, stderr: (text) => { out.stderr += text; } }];
}

test('main posts the prompted key to the QR destination and confirms the save', async () => {
  const asked = [];
  const posts = [];
  const answers = [QR, KEY];
  const prompt = async (question) => { asked.push(question); return answers.shift(); };
  const post = async (...args) => { posts.push(args); return { saved: true }; };
  const [out, io] = capture();
  assert.equal(await main([], { prompt, post, ...io }), 0);
  assert.deepEqual(asked, ['Current setup QR URL (hidden): ', 'PRIM API key (hidden): ']);
  assert.deepEqual(posts, [['https://device.tempo.example.com/api/credential', TOKEN, KEY, { ca: undefined }]]);
  assert.equal(out.stdout, 'Transport credential saved on the device. No firmware key was generated.\n');
  assert.equal(out.stderr, '');
});

test('main reads --env and --ca locally and never prompts for the key', async (t) => {
  const dir = scratch(t);
  writeFileSync(path.join(dir, '.env'), `IDFM_PRIM_API_KEY=${KEY}\n`);
  writeFileSync(path.join(dir, 'ca.pem'), 'CA PEM');
  const asked = [];
  let posted;
  const [out, io] = capture();
  const code = await main(['--env', path.join(dir, '.env'), '--ca', path.join(dir, 'ca.pem')], {
    prompt: async (question) => { asked.push(question); return QR; },
    post: async (...args) => { posted = args; return { saved: true }; }, ...io });
  assert.equal(code, 0, out.stderr);
  assert.deepEqual(asked, ['Current setup QR URL (hidden): ']);
  assert.equal(posted[2], KEY);
  assert.equal(posted[3].ca.toString(), 'CA PEM');
});

test('every refusal exits 1 with one message and no credential value', async (t) => {
  const dir = scratch(t);
  const cases = [
    { answers: [`http://tempo.local/#token=${TOKEN}`, KEY], refusedBeforeSending: true },
    { answers: [QR, KEY], post: async () => ({ saved: false }) },
    { answers: [QR, KEY], post: async () => [] },
    { answers: [QR, KEY], post: async () => null },
    { answers: [QR, KEY], post: async () => { throw new Error(`HTTP 500 ${KEY}`); } },
    { answers: [QR], args: ['--env', path.join(dir, 'missing.env')], refusedBeforeSending: true },
    { answers: [QR, KEY], args: ['--ca', path.join(dir, 'missing.pem')], refusedBeforeSending: true },
    { answers: [], refusedBeforeSending: true },
  ];
  for (const { answers, args = [], post = async () => ({ saved: true }), refusedBeforeSending = false } of cases) {
    let posted = false;
    const [out, io] = capture();
    const prompt = async () => { if (!answers.length) throw new Error('No input'); return answers.shift(); };
    const code = await main(args, { prompt, post: async (...a) => { posted = true; return post(...a); }, ...io });
    assert.equal(code, 1, JSON.stringify(args));
    assert.equal(out.stderr, FAILURE + '\n');
    assert.equal(out.stdout, '');
    assert.ok(!out.stderr.includes(KEY) && !out.stderr.includes(TOKEN));
    assert.equal(posted, !refusedBeforeSending);
  }
});

test('the command line rejects unknown options and refuses bad QR input from stdin', () => {
  const usage = spawnSync(process.execPath, [SCRIPT, '--bogus'], { encoding: 'utf8' });
  assert.equal(usage.status, 2);
  assert.match(usage.stderr, /Usage: node scripts\/provision-transport-key\.mjs \[--ca <pem>\] \[--env <\.env>\]/);
  const refused = spawnSync(process.execPath, [SCRIPT], { encoding: 'utf8', input: `http://tempo.local/#token=${TOKEN}\n${KEY}\n` });
  assert.equal(refused.status, 1);
  assert.ok(refused.stderr.endsWith(FAILURE + '\n'));
  assert.ok(!refused.stderr.includes(KEY) && !refused.stdout.includes(KEY) && !refused.stderr.includes(TOKEN));
  const empty = spawnSync(process.execPath, [SCRIPT], { encoding: 'utf8', input: '' });
  assert.equal(empty.status, 1);
  assert.ok(empty.stderr.endsWith(FAILURE + '\n'));
});

test('prompts on a terminal do not echo the typed value', async () => {
  const input = new PassThrough();
  input.isTTY = true;
  input.setRawMode = () => input;
  let echoed = '';
  const output = new PassThrough();
  output.on('data', (chunk) => { echoed += chunk; });
  const prompter = createPrompter({ input, output });
  const first = prompter.ask('Current setup QR URL (hidden): ');
  input.write(`${QR}\r`);
  assert.equal(await first, QR);
  const second = prompter.ask('PRIM API key (hidden): ');
  input.write(`${KEY}\r`);
  assert.equal(await second, KEY);
  prompter.close();
  assert.equal(echoed, 'Current setup QR URL (hidden): \nPRIM API key (hidden): \n');
});

test('prompts reject on end of input and on Ctrl-C', async () => {
  const piped = new PassThrough();
  const ended = createPrompter({ input: piped, output: new PassThrough() });
  const pending = ended.ask('Q: ');
  piped.end();
  await assert.rejects(pending, /No input/);
  const terminal = new PassThrough();
  terminal.isTTY = true;
  terminal.setRawMode = () => terminal;
  const interrupted = createPrompter({ input: terminal, output: new PassThrough() });
  const cancelled = interrupted.ask('Q: ');
  terminal.write('\x03');
  await assert.rejects(cancelled, /Cancelled/);
});

// Real TLS: a test-only CA signs a loopback server certificate for a DNS name.
function testAuthority(dir) {
  const openssl = (...args) => {
    const result = spawnSync('openssl', args, { cwd: dir, encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout;
  };
  // macOS ships LibreSSL as `openssl`; its certificates fail Node's TLS verification.
  assert.match(openssl('version'), /^OpenSSL ([3-9]|[1-9]\d)\./, 'the TLS tests need OpenSSL 3 or later as openssl on PATH');
  const ec = ['-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:P-256', '-nodes'];
  openssl('req', '-x509', ...ec, '-keyout', 'ca.key', '-out', 'ca.pem', '-days', '1', '-subj', '/CN=Tempo Test CA',
    '-addext', 'basicConstraints=critical,CA:TRUE', '-addext', 'keyUsage=critical,keyCertSign');
  openssl('req', '-new', ...ec, '-keyout', 'server.key', '-out', 'server.csr', '-subj', '/CN=device.tempo.test');
  writeFileSync(path.join(dir, 'server.ext'), 'subjectAltName=DNS:device.tempo.test\nextendedKeyUsage=serverAuth\n');
  openssl('x509', '-req', '-in', 'server.csr', '-CA', 'ca.pem', '-CAkey', 'ca.key', '-CAcreateserial', '-days', '1',
    '-extfile', 'server.ext', '-out', 'server.pem');
  const read = (name) => readFileSync(path.join(dir, name));
  return { ca: read('ca.pem'), key: read('server.key'), cert: read('server.pem') };
}

async function loopbackServer(t, tls, handler) {
  const server = https.createServer({ key: tls.key, cert: tls.cert }, handler);
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  t.after(() => server.close());
  return `https://device.tempo.test:${server.address().port}/api/credential`;
}

const loopback = (hostname, options, callback) => {
  if (options?.all) callback(null, [{ address: '127.0.0.1', family: 4 }]);
  else callback(null, '127.0.0.1', 4);
};

test('postCredential sends the bearer token and key over verified TLS', async (t) => {
  const tls = testAuthority(scratch(t));
  const seen = [];
  const target = await loopbackServer(t, tls, (request, response) => {
    let body = '';
    request.on('data', (chunk) => { body += chunk; });
    request.on('end', () => {
      seen.push({ method: request.method, url: request.url, auth: request.headers.authorization,
        type: request.headers['content-type'], body: JSON.parse(body) });
      response.end(request.url === '/api/credential' ? '{"saved":true}' : '{}');
    });
  });
  assert.deepEqual(await postCredential(target, TOKEN, KEY, { ca: tls.ca, lookup: loopback }), { saved: true });
  assert.deepEqual(seen, [{ method: 'POST', url: '/api/credential', auth: `Bearer ${TOKEN}`, type: 'application/json', body: { key: KEY } }]);
  await assert.rejects(postCredential(target, TOKEN, KEY, { lookup: loopback }), /certificate/i);
  await assert.rejects(postCredential(target.replace('device.tempo.test', 'other.tempo.test'), TOKEN, KEY,
    { ca: tls.ca, lookup: loopback }), /altnames|Hostname/i);
});

test('postCredential refuses redirects, errors, oversized and slow replies', async (t) => {
  const tls = testAuthority(scratch(t));
  const replies = new Map(Object.entries({
    '/redirect': (response) => { response.writeHead(302, { location: 'https://elsewhere.test/' }); response.end(); },
    '/error': (response) => { response.writeHead(500); response.end('{"saved":true}'); },
    '/large': (response) => response.end(`{"saved":true,"pad":"${'x'.repeat(2048)}"}`),
    '/slow': () => {},
  }));
  const base = (await loopbackServer(t, tls, (request, response) => {
    request.resume();
    const reply = replies.get(request.url);
    if (typeof reply !== 'function') throw new Error(`unexpected test request ${request.url}`);
    reply(response);
  })).replace('/api/credential', '');
  const options = { ca: tls.ca, lookup: loopback };
  await assert.rejects(postCredential(`${base}/redirect`, TOKEN, KEY, options), /HTTP 302/);
  await assert.rejects(postCredential(`${base}/error`, TOKEN, KEY, options), /HTTP 500/);
  await assert.rejects(postCredential(`${base}/large`, TOKEN, KEY, options), /Reply too large/);
  await assert.rejects(postCredential(`${base}/slow`, TOKEN, KEY, { ...options, timeout: 50 }), /timed out/);
});

test('postCredential refuses a reply over 1 KiB even when its start is valid JSON', async (t) => {
  const tls = testAuthority(scratch(t));
  const base = (await loopbackServer(t, tls, (request, response) => {
    request.resume();
    response.end(`{"saved":true}${' '.repeat(2048)}`);
  })).replace('/api/credential', '');
  await assert.rejects(postCredential(`${base}/padded`, TOKEN, KEY, { ca: tls.ca, lookup: loopback }), /Reply too large/);
});
