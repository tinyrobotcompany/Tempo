#!/usr/bin/env node
// One-time paired LAN provisioning. Read the key privately; never compile it into firmware.
// The setup QR URL and the key are read at hidden prompts (or the key from --env) and are
// never printed, logged or written anywhere.
import { readFileSync, realpathSync } from 'node:fs';
import https from 'node:https';
import { isIP } from 'node:net';
import readline from 'node:readline';
import { Writable } from 'node:stream';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const USAGE = 'Usage: node scripts/provision-transport-key.mjs [--ca <pem>] [--env <.env>]\n'
  + '  --ca   Explicit development CA PEM; otherwise use system trust\n'
  + '  --env  Existing private .env, read locally only';
const FAILURE = 'Provisioning failed. Verify the device firmware, current pairing QR and trusted LAN; no credential values logged.';
const QR_ERROR = 'Use the HTTPS setup QR URL on your display.';
const REPLY_LIMIT = 1024;

export function keyFromEnv(file, read = readFileSync) {
  const found = [];
  for (const raw of read(file, 'utf8').split(/\r?\n/)) {
    const line = raw.trim().replace(/^export /, '');
    const at = line.indexOf('=');
    if (at >= 0 && line.slice(0, at).trim() === 'IDFM_PRIM_API_KEY') {
      found.push(line.slice(at + 1).trim().replace(/^["']+|["']+$/g, ''));
    }
  }
  const [key] = found;
  if (found.length !== 1 || !key || key.length > 512 || !/^[\x21-\x7e]+$/.test(key)) {
    throw new Error('Expected one valid IDFM_PRIM_API_KEY; credential withheld.');
  }
  return key;
}

// Returns [credential endpoint, pairing token] for the HTTPS setup QR shown on the display.
export function destination(qr) {
  let url;
  try {
    url = new URL(qr);
  } catch {
    throw new Error(QR_ERROR);
  }
  const explicitPath = qr.replace(/^[^:]*:\/\/[^/?#]*/, '').replace(/[?#].*$/s, '');
  if (url.protocol !== 'https:' || url.username || url.password || url.search
      || !url.hostname || !['', '/'].includes(explicitPath) || !['', '443'].includes(url.port)) {
    throw new Error(QR_ERROR);
  }
  if (isIP(url.hostname.replace(/^\[|\]$/g, ''))) {
    throw new Error('Use the DNS hostname from the HTTPS setup QR, not an IP address.');
  }
  const token = new URLSearchParams(url.hash.slice(1)).get('token') ?? '';
  if (!/^[0-9a-f]{32}$/.test(token)) throw new Error('Invalid pairing token.');
  return [`https://${url.host}/api/credential`, token];
}

// POSTs the key with the pairing token over verified TLS 1.2+, without proxies or redirects.
export function postCredential(target, token, key, { ca, lookup, timeout = 10_000 } = {}) {
  const body = JSON.stringify({ key });
  const agent = new https.Agent({ ca, minVersion: 'TLSv1.2', keepAlive: false });
  return new Promise((resolve, reject) => {
    const request = https.request(target, { method: 'POST', agent, lookup, headers: {
      Authorization: `Bearer ${token}`, 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body) } },
    (response) => {
      if (response.statusCode < 200 || response.statusCode > 299) {
        response.resume();
        reject(new Error(`HTTP ${response.statusCode}`));
        return;
      }
      const chunks = [];
      let size = 0;
      const finish = () => {
        try {
          resolve(JSON.parse(Buffer.concat(chunks).toString('utf8')));
        } catch (error) {
          reject(error);
        }
      };
      response.on('data', (chunk) => {
        chunks.push(chunk);
        size += chunk.length;
        // A reply longer than the limit is refused, never parsed from a truncated prefix.
        if (size > REPLY_LIMIT) {
          response.removeAllListeners('data');
          response.removeAllListeners('end');
          response.destroy();
          reject(new Error('Reply too large'));
        }
      });
      response.on('end', finish);
      response.on('error', reject);
    });
    request.setTimeout(timeout, () => request.destroy(new Error('Device request timed out')));
    request.on('error', reject);
    request.on('close', () => agent.destroy());
    request.end(body);
  });
}

// Reads answers without echoing them on a terminal; piped input is read line by line.
export function createPrompter({ input = process.stdin, output = process.stderr } = {}) {
  const terminal = Boolean(input.isTTY);
  const silent = new Writable({ write: (chunk, encoding, done) => done() });
  const rl = readline.createInterface({ input, output: silent, terminal });
  const lines = [];
  const waiting = [];
  let closed = false;
  const settle = () => {
    while (waiting.length && (lines.length || closed)) {
      const { resolve, reject } = waiting.shift();
      if (lines.length) resolve(lines.shift());
      else reject(new Error('No input'));
    }
  };
  rl.on('line', (line) => { lines.push(line); settle(); });
  rl.on('close', () => { closed = true; settle(); });
  rl.on('SIGINT', () => {
    for (const { reject } of waiting.splice(0)) reject(new Error('Cancelled'));
    rl.close();
  });
  return {
    ask(question) {
      output.write(question);
      return new Promise((resolve, reject) => {
        waiting.push({ resolve: (answer) => { output.write('\n'); resolve(answer); }, reject });
        settle();
      });
    },
    close: () => rl.close(),
  };
}

class UsageError extends Error {}

function parseOptions(argv) {
  try {
    return parseArgs({ args: argv, strict: true, allowPositionals: false,
      options: { ca: { type: 'string' }, env: { type: 'string' } } }).values;
  } catch (error) {
    throw new UsageError(error.message);
  }
}

const consoleIo = { stdout: (text) => process.stdout.write(text), stderr: (text) => process.stderr.write(text) };

export async function main(argv, { prompt, post = postCredential, ...io } = {}) {
  const { stdout, stderr } = { ...consoleIo, ...io };
  const options = parseOptions(argv);
  try {
    const [target, token] = destination(await prompt('Current setup QR URL (hidden): '));
    const key = options.env ? keyFromEnv(options.env) : await prompt('PRIM API key (hidden): ');
    const ca = options.ca ? readFileSync(options.ca) : undefined;
    const result = await post(target, token, key, { ca });
    if (!result || typeof result !== 'object' || result.saved !== true) throw new Error('Save was not confirmed.');
    stdout('Transport credential saved on the device. No firmware key was generated.\n');
    return 0;
  } catch {
    stderr(`${FAILURE}\n`);
    return 1;
  }
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const prompter = createPrompter();
  try {
    process.exitCode = await main(process.argv.slice(2), { prompt: prompter.ask });
  } catch (error) {
    if (!(error instanceof UsageError)) throw error;
    console.error(`${USAGE}\n${error.message}`);
    process.exitCode = 2;
  } finally {
    prompter.close();
  }
}
