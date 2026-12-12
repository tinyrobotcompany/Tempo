#!/usr/bin/env node
// Prepare Tempo releases locally; never commit, tag, publish or flash.
// Node.js port of the former Python release tool with identical behaviour and exit codes:
// 0 success, 1 release or file error, 2 usage error.
import { existsSync, mkdirSync, readFileSync, readdirSync, realpathSync, statSync, unlinkSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const VERSION = /project\(weather_station VERSION (\d+\.\d+\.\d+)\)/;
const NOTE = /^---\s*\n["']?tempo["']?: (patch|minor|major)\s*\n---\s*\n([\s\S]+)$/;
const SEMVER = /^(0|[1-9]\d*)$/;
const BUMPS = ['patch', 'minor', 'major'];
const CHANGELOG_HEADER = '# Changelog\n';
const USAGE = 'usage: release.mjs {check,prepare} [--tag TAG]';
const HELP = `${USAGE}

Prepare Tempo releases locally; never commit, tag, publish or flash.

positional arguments:
  {check,prepare}

options:
  -h, --help  show this help message and exit
  --tag TAG   Validate release readiness for an exact vX.Y.Z tag
`;
const COMPATIBILITY = '## Compatibility and update status\n\n'
  + '- Target: Waveshare ESP32-P4-WIFI6-Touch-LCD-10.1, 32 MB flash/PSRAM.\n'
  + '- This is a source release. No distributable firmware image is attached.\n'
  + '- OTA delivery is not available; use the documented wired update procedure.\n'
  + '- Preparing these notes does not validate hardware or publish the release.\n'
  + '- Record breaking changes, migration steps and known issues in the change notes before release.\n';

const read = (file) => readFileSync(file, 'utf8');
// Reads a file that may be absent, without a separate existence check that could race the read.
const readOptional = (file) => {
  try {
    return read(file);
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  }
};
const escapeRegExp = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

export function versionTuple(value) {
  const parts = value.split('.');
  if (parts.length !== 3 || !parts.every((part) => SEMVER.test(part))) {
    throw new Error('Expected a stable version X.Y.Z without leading zeroes');
  }
  return parts.map(Number);
}

export function pending(root) {
  const folder = path.join(root, '.changeset');
  return readdirSync(folder)
    .filter((name) => name.endsWith('.md') && name !== 'README.md')
    .sort()
    .map((name) => {
      const file = path.join(folder, name);
      const match = NOTE.exec(read(file).trim());
      if (!match || !match[2].trim()) throw new Error(`Invalid change note: ${name}`);
      return { file, title: name.slice(0, -'.md'.length).replaceAll('-', ' '), bump: match[1], body: match[2].trim() };
    });
}

export function current(root) {
  const cmake = path.join(root, 'firmware/CMakeLists.txt');
  const text = read(cmake);
  const matches = [...text.matchAll(new RegExp(VERSION.source, 'g'))];
  if (matches.length !== 1) throw new Error('Expected exactly one firmware project version');
  const version = matches[0][1];
  versionTuple(version);
  return { cmake, text, version };
}

const isFile = (file) => existsSync(file) && statSync(file).isFile();

export function check(root, tag) {
  const { version } = current(root);
  const notes = pending(root);
  if (tag !== undefined) {
    if (tag !== `v${version}`) throw new Error('Release tag must match the firmware version');
    if (notes.length) throw new Error('Prepare the release first: pending change notes remain');
    const file = path.join(root, 'docs/releases', `${version}.md`);
    if (!isFile(file) || !read(file).startsWith(`# Tempo ${version}\n`)) {
      throw new Error('Missing or mismatched versioned release notes');
    }
    if (!read(path.join(root, 'CHANGELOG.md')).includes(`## ${version} — `)) {
      throw new Error('Release is missing from CHANGELOG.md');
    }
  }
  return { version, notes };
}

function nextVersion(version, bump) {
  const [major, minor, patch] = versionTuple(version);
  if (bump === 'major') return `${major + 1}.0.0`;
  if (bump === 'minor') return `${major}.${minor + 1}.0`;
  return `${major}.${minor}.${patch + 1}`;
}

function localDate() {
  const now = new Date();
  const pad = (value) => String(value).padStart(2, '0');
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

function updateReadme(root, version) {
  const readme = path.join(root, 'README.md');
  const text = readOptional(readme);
  if (text === null) return;
  writeFileSync(readme, text
    .replace(/firmware-\d+\.\d+\.\d+-blue/g, `firmware-${version}-blue`)
    .replace(/Current firmware: \*\*\d+\.\d+\.\d+\*\*/g, `Current firmware: **${version}**`));
}

export function prepare(root, today) {
  const { cmake, text, version } = current(root);
  const notes = pending(root);
  if (!notes.length) throw new Error('No pending change notes; no version bump performed');
  const bump = notes.map((note) => note.bump).reduce((a, b) => (BUMPS.indexOf(b) > BUMPS.indexOf(a) ? b : a));
  const next = nextVersion(version, bump);
  const stamp = today || localDate();
  const dest = path.join(root, 'docs/releases', `${next}.md`);
  const changelog = path.join(root, 'CHANGELOG.md');
  const old = readOptional(changelog) ?? CHANGELOG_HEADER;
  if (readOptional(dest) !== null || new RegExp(`^## ${escapeRegExp(next)}\\b`, 'm').test(old)) {
    throw new Error(`Release notes already exist for ${next}; refusing overwrite`);
  }
  if (!old.startsWith(CHANGELOG_HEADER)) throw new Error('Unexpected changelog format');
  const changes = notes.map((note) => `### ${note.title}\n\n${note.body}`).join('\n\n');
  const body = `Prepared: ${stamp}\n\n${changes}\n\n${COMPATIBILITY}`;
  // All validation precedes edits. Git provides the reviewable preparation diff.
  mkdirSync(path.dirname(dest), { recursive: true });
  writeFileSync(dest, `# Tempo ${next}\n\n${body}`, { flag: 'wx' });
  writeFileSync(changelog, `${CHANGELOG_HEADER}\n## ${next} — ${stamp}\n\n${body}\n`
    + old.slice(CHANGELOG_HEADER.length).trimStart());
  writeFileSync(cmake, text.replace(VERSION, `project(weather_station VERSION ${next})`));
  updateReadme(root, next);
  for (const note of notes) unlinkSync(note.file);
  return next;
}

class UsageError extends Error {}

function parseArguments(argv) {
  let action;
  let tag;
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === '-h' || argument === '--help') return { help: true };
    if (argument === '--tag') {
      if (index + 1 >= argv.length) throw new UsageError('argument --tag: expected one argument');
      tag = argv[++index];
    } else if (argument.startsWith('--tag=')) {
      tag = argument.slice('--tag='.length);
    } else if (argument.startsWith('-')) {
      throw new UsageError(`unrecognized arguments: ${argument}`);
    } else if (action === undefined) {
      if (argument !== 'check' && argument !== 'prepare') {
        throw new UsageError(`argument action: invalid choice: '${argument}' (choose from 'check', 'prepare')`);
      }
      action = argument;
    } else {
      throw new UsageError(`unrecognized arguments: ${argument}`);
    }
  }
  if (action === undefined) throw new UsageError('the following arguments are required: action');
  if (tag !== undefined && action !== 'check') throw new UsageError('--tag is only valid with check');
  return { action, tag };
}

const defaultIo = { stdout: (text) => process.stdout.write(text), stderr: (text) => process.stderr.write(text) };

export function main(argv, root, io = defaultIo) {
  let options;
  try {
    options = parseArguments(argv);
  } catch (error) {
    io.stderr(`${USAGE}\nrelease.mjs: error: ${error.message}\n`);
    return 2;
  }
  if (options.help) {
    io.stdout(HELP);
    return 0;
  }
  try {
    if (options.action === 'prepare') {
      io.stdout(`Prepared Tempo ${prepare(root)}; review and test before committing.\n`);
    } else {
      const { version, notes } = check(root, options.tag);
      io.stdout(`Tempo ${version}: ${notes.length} valid pending change notes.\n`);
    }
  } catch (error) {
    io.stderr(`${error.message}\n`);
    return 1;
  }
  return 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  const root = path.resolve(path.dirname(realpathSync(fileURLToPath(import.meta.url))), '..');
  process.exitCode = main(process.argv.slice(2), root);
}
