#!/usr/bin/env node
// Restore pinned host dependencies; published and IDF-cache ZIP layouts differ.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, readFileSync, realpathSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import zlib from 'node:zlib';

// zlib.crc32 arrived in Node.js 22.2. A default import keeps older Node from failing to load
// this module with an unclear error, so the check below can explain what is needed.
export function requireCrc32(lib = zlib, version = process.version) {
  if (typeof lib.crc32 !== 'function') {
    throw new Error(`Tempo test preparation needs Node.js 22.2 or later (found ${version}).`);
  }
  return lib.crc32;
}
const { inflateRawSync } = zlib;

const ROOT = path.resolve(import.meta.dirname, '..');

export const digest = file => createHash('sha256').update(readFileSync(file)).digest('hex');

const END_OF_DIRECTORY = 0x06054b50;
const DIRECTORY_ENTRY = 0x02014b50;
const LOCAL_HEADER = 0x04034b50;
const UTF8_NAMES = 0x0800;
const ENCRYPTED = 0x0001;

function findEndOfDirectory(buffer) {
  const earliest = Math.max(0, buffer.length - 22 - 0xffff);
  for (let offset = buffer.length - 22; offset >= earliest; offset -= 1) {
    if (buffer.readUInt32LE(offset) === END_OF_DIRECTORY) return offset;
  }
  throw new Error('Dependency is not a ZIP archive');
}

function decodeName(bytes, flags) {
  if (flags & UTF8_NAMES) return bytes.toString('utf8');
  if (bytes.some(byte => byte > 0x7f)) throw new Error('Unsupported archive member name encoding');
  return bytes.toString('latin1');
}

// Reads a ZIP archive's members in central-directory order. Each member's data is
// inflated and CRC-checked only when read(); anything unsupported fails closed.
export function readZipEntries(buffer) {
  const end = findEndOfDirectory(buffer);
  const count = buffer.readUInt16LE(end + 10);
  const directoryOffset = buffer.readUInt32LE(end + 16);
  if (count === 0xffff || directoryOffset === 0xffffffff || buffer.readUInt32LE(end + 12) === 0xffffffff) {
    throw new Error('ZIP64 archives are not supported');
  }
  const entries = [];
  let offset = directoryOffset;
  for (let index = 0; index < count; index += 1) {
    if (buffer.readUInt32LE(offset) !== DIRECTORY_ENTRY) throw new Error('Corrupt ZIP central directory');
    const flags = buffer.readUInt16LE(offset + 8);
    const method = buffer.readUInt16LE(offset + 10);
    const crc = buffer.readUInt32LE(offset + 16);
    const compressedSize = buffer.readUInt32LE(offset + 20);
    const size = buffer.readUInt32LE(offset + 24);
    const nameLength = buffer.readUInt16LE(offset + 28);
    const extraLength = buffer.readUInt16LE(offset + 30);
    const commentLength = buffer.readUInt16LE(offset + 32);
    const localOffset = buffer.readUInt32LE(offset + 42);
    const nameBytes = buffer.subarray(offset + 46, offset + 46 + nameLength);
    if (flags & ENCRYPTED) throw new Error('Encrypted archive members are not supported');
    const name = decodeName(nameBytes, flags);
    entries.push({
      name,
      isDirectory: name.endsWith('/'),
      read: () => readMember(buffer, { name, nameBytes, method, crc, compressedSize, size, localOffset }),
    });
    offset += 46 + nameLength + extraLength + commentLength;
  }
  return entries;
}

function readMember(buffer, member) {
  const local = member.localOffset;
  if (buffer.readUInt32LE(local) !== LOCAL_HEADER) throw new Error(`Corrupt ZIP member: ${member.name}`);
  const nameLength = buffer.readUInt16LE(local + 26);
  const start = local + 30 + nameLength + buffer.readUInt16LE(local + 28);
  if (!buffer.subarray(local + 30, local + 30 + nameLength).equals(member.nameBytes)) {
    throw new Error(`File name in directory and header differ: ${member.name}`);
  }
  const stored = buffer.subarray(start, start + member.compressedSize);
  let data;
  if (member.method === 0) data = stored;
  else if (member.method === 8) data = inflateRawSync(stored);
  else throw new Error(`Unsupported compression method ${member.method}: ${member.name}`);
  if (data.length !== member.size || requireCrc32()(data) !== member.crc) throw new Error(`Bad CRC for archive member: ${member.name}`);
  return data;
}

function isInside(parent, child) {
  const relative = path.relative(parent, child);
  return relative !== '' && !relative.startsWith('..') && !path.isAbsolute(relative);
}

// Verify a downloaded or locally cached blob, then copy it or extract it into target.
export function restore(dep, blob, target) {
  const actual = digest(blob);
  if (actual !== dep.sha256 && actual !== (dep.local_sha256 ?? dep.sha256)) {
    throw new Error(`Dependency checksum mismatch: ${dep.name}`);
  }
  if (!dep.archive) {
    copyFileSync(blob, target);
    return;
  }
  const prefix = actual === dep.sha256 ? (dep.archive_prefix ?? '') : '';
  const root = path.resolve(target);
  const files = [];
  for (const entry of readZipEntries(readFileSync(blob))) {
    if (prefix && !entry.name.startsWith(prefix)) throw new Error('Unexpected archive layout');
    const name = entry.name.slice(prefix.length);
    if (!name || entry.isDirectory) continue;
    const destination = path.resolve(root, name);
    if (!isInside(root, destination)) throw new Error('Unsafe archive member');
    files.push([entry, destination]);
  }
  // Decompress and CRC-check every member before touching the target, so a corrupt member
  // leaves the previous dependency folder intact.
  const contents = files.map(([entry, destination]) => [destination, entry.read()]);
  // Clear only this generated dependency to prevent stale source files.
  rmSync(root, { recursive: true, force: true });
  for (const [destination, data] of contents) {
    mkdirSync(path.dirname(destination), { recursive: true });
    writeFileSync(destination, data);
  }
}

// POSIX shell quoting with the same rules as Python's shlex.quote.
export function shellQuote(value) {
  if (value === '') return "''";
  if (/^[\w@%+=:,./-]+$/.test(value)) return value;
  return `'${value.replaceAll("'", `'"'"'`)}'`;
}

function curlDownload(url, destination) {
  const result = spawnSync('curl', ['--fail', '--location', '--silent', '--show-error', '--retry', '3', '--max-time', '300',
    '--proto', '=https', '--proto-redir', '=https', url, '-o', destination], { stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`curl failed with status ${result.status ?? result.signal} for ${url}`);
}

function isFile(file) {
  try {
    return statSync(file).isFile();
  } catch {
    return false;
  }
}

function fetchBlob(dep, blob, { home, download }) {
  const local = path.join(home, dep.local);
  if (isFile(local) && digest(local) === (dep.local_sha256 ?? dep.sha256)) {
    copyFileSync(local, blob);
    return;
  }
  const temporary = blob.replace(/\.download$/, '.partial');
  download(dep.url, temporary);
  if (digest(temporary) !== dep.sha256) throw new Error(`Downloaded dependency checksum mismatch: ${dep.name}`);
  renameSync(temporary, blob);
}

export function prepare({ root = ROOT, env = process.env, home = homedir(), download = curlDownload, log = console.log } = {}) {
  const requested = path.resolve(env.TEMPO_TEST_CACHE ?? path.join(root, 'build-host/dependencies'));
  mkdirSync(requested, { recursive: true });
  const cache = realpathSync(requested);
  for (const dep of JSON.parse(readFileSync(path.join(root, 'tests/dependencies.json'), 'utf8'))) {
    const blob = path.join(cache, `${dep.sha256}.download`);
    if (!existsSync(blob)) fetchBlob(dep, blob, { home, download });
    restore(dep, blob, path.join(cache, dep.name));
  }
  mkdirSync(path.join(root, 'build-host'), { recursive: true });
  const variables = {
    LVGL_SOURCE_DIR: path.join(cache, 'lvgl'),
    CJSON_SOURCE_DIR: path.join(cache, 'cjson/cJSON'),
    IDF_EMBED_SCRIPT: path.join(cache, 'embed.cmake'),
  };
  writeFileSync(path.join(root, 'build-host/test-env.sh'),
    Object.entries(variables).map(([name, value]) => `export ${name}=${shellQuote(value)}\n`).join(''));
  log('Pinned host dependencies ready.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  try {
    requireCrc32();
    prepare();
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
