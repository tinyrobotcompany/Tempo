#!/usr/bin/env node
// Verify large transport snapshots are linked into external BSS, not internal RAM.
// Run after the firmware build; reads firmware/build and the toolchain's objdump.
import { readFileSync, realpathSync } from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const REQUIRED = ['search_result', 'line_result', 'station_search', 'line_map', 'summary_work',
  'summary_pending', 'summary_targets'];

// The first word of a shell command line, with POSIX quoting and backslash escapes.
export function firstWord(command) {
  const match = command.trimStart().match(/^(?:[^\s'"\\]+|'[^']*'|"(?:[^"\\]|\\.)*"|\\.)+/);
  if (!match) throw new Error('FAIL: empty compile command in compile_commands.json');
  return match[0].replace(/'([^']*)'|"((?:[^"\\]|\\.)*)"|\\(.)/g,
    (_, single, double, escaped) => single ?? escaped ?? double.replace(/\\(["\\$`])/g, '$1'));
}

export function objdumpFor(command) {
  const compiler = firstWord(command);
  const name = path.basename(compiler).replace(/gcc$/, '').replace(/g\+\+$/, '');
  return path.join(path.dirname(compiler), `${name}objdump`);
}

const quoted = (names) => `[${names.map((name) => `'${name}'`).join(', ')}]`;

// Returns the total snapshot size in bytes, or throws a FAIL message.
export function checkSymbols(table) {
  const found = new Set();
  let size = 0;
  for (const line of table.split('\n')) {
    const fields = line.split(/\s+/).filter(Boolean);
    const name = fields.at(-1);
    if (!REQUIRED.includes(name)) continue;
    if (!fields.some((field) => field.includes('ext_ram') && field.includes('bss'))) {
      throw new Error(`FAIL: ${name} is not in external BSS: ${line}`);
    }
    const hex = fields.at(-2);
    if (!/^[0-9a-f]+$/i.test(hex)) throw new Error(`FAIL: ${name} has an unreadable size: ${hex}`);
    found.add(name);
    size += parseInt(hex, 16);
  }
  const missing = REQUIRED.filter((name) => !found.has(name)).sort();
  if (missing.length) throw new Error(`FAIL: missing symbols: ${quoted(missing)}`);
  return size;
}

export function verifyBuild(root) {
  const build = path.join(root, 'firmware/build');
  const [entry] = JSON.parse(readFileSync(path.join(build, 'compile_commands.json'), 'utf8'));
  const objdump = objdumpFor(entry.command);
  let table;
  try {
    table = execFileSync(objdump, ['-t', path.join(build, 'weather_station.elf')],
      { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (error) {
    throw new Error(`FAIL: ${path.basename(objdump)} could not read the linked firmware: ${error.message}`);
  }
  return checkSymbols(table);
}

const consoleIo = { stdout: (text) => process.stdout.write(text), stderr: (text) => process.stderr.write(text) };

export function main(root = ROOT, io = consoleIo) {
  try {
    const size = verifyBuild(root);
    io.stdout(`PASS: all required transport snapshots in external BSS; ${size} bytes kept out of internal RAM.\n`);
    return 0;
  } catch (error) {
    io.stderr(`${error.message.startsWith('FAIL: ') ? '' : 'FAIL: '}${error.message}\n`);
    return 1;
  }
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  if (process.argv.length > 2) {
    console.error('Usage: node scripts/check-transport-memory.mjs (after the firmware build; takes no arguments)');
    process.exitCode = 2;
  } else {
    process.exitCode = main();
  }
}
