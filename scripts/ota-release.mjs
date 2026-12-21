#!/usr/bin/env node
// Plan and package immutable OTA releases from reviewed commits; never read .env.
// Node.js port of the former Python OTA release tool with identical behaviour.
import { createHash } from 'node:crypto';
import { closeSync, constants, fstatSync, mkdirSync, openSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { signatureBlock } from './secure-build.mjs';

export const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const TARGET = 'waveshare-p4-10.1-rev3-32mb';
export const LAYOUT = 'ab-8mb-secure-v1'; // Must equal secure-build.mjs LAYOUT and station_update.h.
export const ASSETS = ['tempo.bin', 'tempo-manifest.json', 'tempo-manifest.sig', 'SHA256SUMS', 'dependencies.lock', 'release.json', 'notes.md', 'tempo-factory-flash.tar'];
const BUMPS = ['patch', 'minor', 'major'];
const VERSION = /project\(weather_station VERSION (\d+\.\d+\.\d+)\)/g;
const NOTE = /^---\s*\n["']?tempo["']?: (patch|minor|major)\s*\n---\s*\n([\s\S]+)$/;
const SEMVER = /^(0|[1-9]\d*)$/;

// A failed external command (git, openssl): the equivalent of subprocess.CalledProcessError.
export class CommandError extends Error {
  constructor(command, args, result) {
    super(`${command} ${args.join(' ')} failed with exit status ${result.status}${result.stderr ? `: ${result.stderr.trim()}` : ''}`);
    this.name = 'CommandError';
  }
}

function run(command, args, cwd) {
  const result = spawnSync(command, args, { cwd, encoding: 'utf8' });
  if (result.status !== 0) throw new CommandError(command, args, result);
  return result.stdout;
}
const git = (root, ...args) => run('git', args, root).trim();
const sha256 = (data) => createHash('sha256').update(data).digest('hex');

export function versionTuple(value) {
  const parts = value.split('.');
  if (parts.length !== 3 || !parts.every((part) => SEMVER.test(part))) {
    throw new Error('Expected a stable version X.Y.Z without leading zeroes');
  }
  return parts.map(Number);
}
const compare = (a, b) => a[0] - b[0] || a[1] - b[1] || a[2] - b[2];
const maxBy = (items, key) => items.reduce((best, item) => (best === null || compare(key(item), key(best)) > 0 ? item : best), null);

export function pending(root) {
  const folder = path.join(root, '.changeset');
  let names = [];
  try { names = readdirSync(folder).filter((name) => name.endsWith('.md')).sort(); } catch (error) { if (error.code !== 'ENOENT') throw error; }
  return names.filter((name) => name !== 'README.md').map((name) => {
    const match = readFileSync(path.join(folder, name), 'utf8').trim().match(NOTE);
    if (!match || !match[2].trim()) throw new Error(`Invalid change note: ${name}`);
    return { path: path.join(folder, name), bump: match[1], body: match[2].trim() };
  });
}

export function current(root) {
  const matches = [...readFileSync(path.join(root, 'firmware/CMakeLists.txt'), 'utf8').matchAll(VERSION)];
  if (matches.length !== 1) throw new Error('Expected exactly one firmware project version');
  versionTuple(matches[0][1]);
  return matches[0][1];
}

export function plan(destination, { root = ROOT } = {}) {
  const head = git(root, 'rev-parse', 'HEAD');
  const tags = git(root, 'tag', '--list', 'v*').split('\n').filter((tag) => /^v\d+\.\d+\.\d+$/.test(tag));
  const key = (tag) => versionTuple(tag.slice(1));
  const latestTag = maxBy(tags, key);
  for (const tag of tags) run('git', ['merge-base', '--is-ancestor', tag, 'HEAD'], root);
  const headTags = tags.filter((tag) => git(root, 'rev-parse', `${tag}^{commit}`) === head);
  const retryTag = maxBy(headTags, key);
  if (retryTag !== null && retryTag !== latestTag) {
    throw new Error('Tagged source has an older version than an existing production release');
  }
  const notesBaseTag = maxBy(tags.filter((tag) => tag !== retryTag), key);
  // A retry uses the same predecessor range as the original allocation.
  let notes = pending(root);
  if (notesBaseTag !== null) {
    const changed = new Set(git(root, 'diff', '--name-only', notesBaseTag, 'HEAD', '--', '.changeset').split('\n'));
    notes = notes.filter((note) => changed.has(path.relative(root, note.path)));
  }
  let version;
  let allocatedTag;
  if (retryTag !== null) {
    allocatedTag = retryTag;
    version = retryTag.slice(1);
  } else {
    const fromCmake = versionTuple(current(root));
    const fromTag = latestTag ? versionTuple(latestTag.slice(1)) : [0, 0, 0];
    const [a, b, c] = compare(fromCmake, fromTag) >= 0 ? fromCmake : fromTag;
    const bump = notes.reduce((best, note) => (BUMPS.indexOf(note.bump) > BUMPS.indexOf(best) ? note.bump : best), 'patch');
    version = bump === 'major' ? `${a + 1}.0.0` : bump === 'minor' ? `${a}.${b + 1}.0` : `${a}.${b}.${c + 1}`;
    allocatedTag = 'v' + version;
  }
  versionTuple(version);
  let body = `# Tempo ${version}\n\nSource: \`${head}\`\n\n` + (notes.map((note) => note.body).join('\n\n') || 'Validated firmware and dependency updates.');
  body += '\n\n## Installation and compatibility\n\nWaveshare ESP32-P4 10.1-inch, revision 3, 32 MB flash. Locked boards (Secure Boot v2 + flash encryption) with the `ab-8mb-secure-v1` A/B 8 MB layout only. Initial lockdown and bootstrap require USB. Credentials and settings remain on the device.\n\nAutomated tests/build/security gates passed before publication. Physical hardware acceptance is recorded separately; CI does not claim a hardware test.\n';
  mkdirSync(destination, { recursive: true });
  // previous is the predecessor used for release notes, never this release's own tag.
  writeFileSync(path.join(destination, 'release.json'),
    JSON.stringify({ version, tag: allocatedTag, commit: head, previous: notesBaseTag }, null, 2) + '\n');
  writeFileSync(path.join(destination, 'notes.md'), body);
  return version;
}

const PRIVATE_KEY = /-----BEGIN (?:EC |RSA )?PRIVATE KEY-----[\r\n]+[A-Za-z0-9+/=\r\n]{64,}-----END (?:EC |RSA )?PRIVATE KEY-----/;

export function packageRelease(destination, image, version, key, publicKey, { root = ROOT } = {}) {
  versionTuple(version);
  const blob = readFileSync(image);
  if (blob.length < 1024 || blob.length > 0x800000 || blob[0] !== 0xe9) {
    throw new Error('Invalid ESP application image or OTA slot overflow');
  }
  // Locked boards reject unsigned images; never publish one. secure-build.mjs has
  // already verified the signature with espsecure against the signing key.
  signatureBlock(blob);
  // ESP-IDF app descriptor is first segment data: magic + secure version + reserved,
  // then 32-byte version and 32-byte project name. Reject packaging another build.
  const field = (start) => { const bytes = blob.subarray(start, start + 32); const end = bytes.indexOf(0); return end < 0 ? bytes : bytes.subarray(0, end); };
  if (blob.readUInt32LE(32) !== 0xabcd5432 || field(48).toString('utf8') !== version || !field(80).equals(Buffer.from('weather_station'))) {
    throw new Error('Application descriptor/version does not match release');
  }
  if (PRIVATE_KEY.test(blob.toString('latin1'))) throw new Error('Private key material in release image');
  for (const forbidden of ['tempo-ci-placeholder-not-a-credential', 'STATION_PRIM_API_KEY']) {
    if (blob.includes(forbidden)) throw new Error('Forbidden credential/build marker in release image');
  }
  const manifest = {
    dependency_lock_sha256: sha256(readFileSync(path.join(root, 'firmware/dependencies.lock'))),
    layout: LAYOUT,
    schema: 1,
    sha256: sha256(blob),
    size: blob.length,
    source_commit: git(root, 'rev-parse', 'HEAD'),
    target: TARGET,
    url: `https://github.com/tinyrobotcompany/Tempo/releases/download/v${version}/tempo.bin`,
    version,
  };
  mkdirSync(destination, { recursive: true });
  writeFileSync(path.join(destination, 'tempo.bin'), blob);
  const manifestPath = path.join(destination, 'tempo-manifest.json');
  writeFileSync(manifestPath, JSON.stringify(manifest) + '\n');
  const signature = path.join(destination, 'tempo-manifest.sig');
  run('openssl', ['dgst', '-sha256', '-sign', String(key), '-out', signature, manifestPath]);
  run('openssl', ['dgst', '-sha256', '-verify', String(publicKey), '-signature', signature, manifestPath]);
  writeFileSync(path.join(destination, 'SHA256SUMS'), ['tempo.bin', 'tempo-manifest.json', 'tempo-manifest.sig']
    .map((name) => `${sha256(readFileSync(path.join(destination, name)))}  ${name}\n`).join(''));
}

// Open once without following symlinks, check the descriptor is a regular file, and read
// from that same descriptor, so the checked file is the file that is hashed.
export function readRegularFile(file) {
  let fd;
  try {
    fd = openSync(file, constants.O_RDONLY | constants.O_NOFOLLOW);
  } catch {
    throw new Error(`${file} is not a regular file`);
  }
  try {
    if (!fstatSync(fd).isFile()) throw new Error(`${file} is not a regular file`);
    return readFileSync(fd);
  } finally {
    closeSync(fd);
  }
}

export function verifyAssets(expected, downloaded) {
  const names = readdirSync(downloaded);
  if (names.length !== ASSETS.length || !ASSETS.every((name) => names.includes(name))) {
    throw new Error('Draft asset set does not match release');
  }
  for (const name of ASSETS) {
    let actual;
    try {
      actual = readRegularFile(path.join(downloaded, name));
    } catch {
      throw new Error('Draft asset differs from validated local artifact: ' + name);
    }
    if (sha256(actual) !== sha256(readFileSync(path.join(expected, name)))) {
      throw new Error('Draft asset differs from validated local artifact: ' + name);
    }
  }
}

function parse(argv) {
  const [action, ...rest] = argv;
  if (!['plan', 'package', 'verify-assets'].includes(action)) throw new Error('Usage: ota-release.mjs plan|package|verify-assets [options]');
  const options = { output: path.join(ROOT, 'build-host/release') };
  for (let i = 0; i < rest.length; i += 2) {
    const name = rest[i];
    if (!['--output', '--downloaded', '--image', '--version', '--key'].includes(name) || rest[i + 1] === undefined) {
      throw new Error(`Unexpected argument: ${name}`);
    }
    options[name.slice(2)] = rest[i + 1];
  }
  return { action, options };
}

export function main(argv) {
  try {
    const { action, options } = parse(argv);
    if (action === 'plan') {
      console.log(plan(options.output));
    } else if (action === 'verify-assets') {
      if (!options.downloaded) throw new Error('verify-assets requires --downloaded');
      verifyAssets(options.output, options.downloaded);
    } else {
      if (!options.image || !options.version || !options.key) throw new Error('package requires --image, --version and --key');
      packageRelease(options.output, options.image, options.version, options.key, path.join(ROOT, 'firmware/main/ota_public.pem'));
    }
  } catch (error) {
    console.error(error.message);
    return 1;
  }
  return 0;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = main(process.argv.slice(2));
}
