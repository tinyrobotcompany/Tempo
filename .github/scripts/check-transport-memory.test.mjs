// scripts/check-transport-memory.mjs: the large transport snapshots must be linked into
// external (PSRAM) BSS. CI runs it after the firmware build; its exit code gates the job.
import assert from 'node:assert/strict';
import { chmodSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { REQUIRED, checkSymbols, firstWord, main, objdumpFor, verifyBuild } from '../../scripts/check-transport-memory.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const CHECKER = path.join(ROOT, 'scripts/check-transport-memory.mjs');

function scratch(t) {
  const base = path.join(ROOT, 'build-host/test-scratch');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'transport-memory-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

const symbol = (name, section = '.ext_ram.bss', size = '00000010') =>
  `4ff00000 l     O ${section}\t${size} ${name}`;
const table = (overrides = {}) => [
  'weather_station.elf:     file format elf32-littleriscv', '', 'SYMBOL TABLE:',
  ...REQUIRED.map((name) => overrides[name] ?? symbol(name)),
  '40000000 g     F .flash.text\t00000020 app_main',
].join('\n');

test('the required snapshot list is unchanged', () => {
  assert.deepEqual([...REQUIRED].sort(), ['line_map', 'line_result', 'search_result', 'station_search',
    'summary_pending', 'summary_targets', 'summary_work']);
});

test('all snapshots in external BSS pass and report the summed size', () => {
  assert.equal(checkSymbols(table({ line_map: symbol('line_map', '.ext_ram.bss', '00000100') })), 6 * 16 + 256);
});

test('a snapshot in internal RAM fails and names the symbol and line', () => {
  const line = symbol('summary_work', '.dram0.bss');
  assert.throws(() => checkSymbols(table({ summary_work: line })),
    (error) => error.message === `FAIL: summary_work is not in external BSS: ${line}`);
});

test('missing snapshots fail with the sorted missing names', () => {
  assert.throws(() => checkSymbols(table({ line_map: '', search_result: '' })),
    { message: "FAIL: missing symbols: ['line_map', 'search_result']" });
});

test('objdump is derived from the compiler in compile_commands.json', () => {
  assert.equal(objdumpFor('/opt/riscv/bin/riscv32-esp-elf-gcc -c x.c'), '/opt/riscv/bin/riscv32-esp-elf-objdump');
  assert.equal(objdumpFor('"/opt/my tools/riscv32-esp-elf-g++" -c x.cpp'), '/opt/my tools/riscv32-esp-elf-objdump');
  assert.equal(firstWord("'/a b/c'd -x"), '/a b/cd');
  assert.equal(firstWord('/a\\ b/gcc -x'), '/a b/gcc');
  assert.throws(() => firstWord('   '), /compile command/);
});

function fakeBuild(dir, output) {
  const build = path.join(dir, 'firmware/build');
  mkdirSync(build, { recursive: true });
  const objdump = path.join(dir, 'tool chain', 'riscv32-esp-elf-objdump');
  mkdirSync(path.dirname(objdump), { recursive: true });
  writeFileSync(path.join(dir, 'table.txt'), output);
  writeFileSync(objdump, `#!/bin/sh\n[ "$1" = -t ] && [ "$2" = "${build}/weather_station.elf" ] || exit 64\ncat "${dir}/table.txt"\n`);
  chmodSync(objdump, 0o755);
  const compiler = JSON.stringify(path.join(dir, 'tool chain', 'riscv32-esp-elf-gcc'));
  writeFileSync(path.join(build, 'compile_commands.json'), JSON.stringify([{ command: `${compiler} -c main.c` }]));
}

test('verifyBuild runs the derived objdump on the linked ELF', (t) => {
  const dir = scratch(t);
  fakeBuild(dir, table());
  assert.equal(verifyBuild(dir), 7 * 16);
  fakeBuild(dir, table({ station_search: symbol('station_search', '.bss') }));
  assert.throws(() => verifyBuild(dir), /FAIL: station_search is not in external BSS/);
});

test('verifyBuild fails when objdump fails', (t) => {
  const dir = scratch(t);
  fakeBuild(dir, table());
  writeFileSync(path.join(dir, 'firmware/build/compile_commands.json'),
    JSON.stringify([{ command: `${JSON.stringify(path.join(dir, 'missing-gcc'))} -c main.c` }]));
  assert.throws(() => verifyBuild(dir), /objdump/);
});

test('main reports PASS on stdout, or FAIL on stderr with exit 1', (t) => {
  const dir = scratch(t);
  const io = () => { const out = { stdout: '', stderr: '' };
    return [out, { stdout: (text) => { out.stdout += text; }, stderr: (text) => { out.stderr += text; } }]; };
  fakeBuild(dir, table());
  const [passed, passIo] = io();
  assert.equal(main(dir, passIo), 0);
  assert.equal(passed.stdout, 'PASS: all required transport snapshots in external BSS; 112 bytes kept out of internal RAM.\n');
  assert.equal(passed.stderr, '');
  fakeBuild(dir, table({ line_result: '' }));
  const [failed, failIo] = io();
  assert.equal(main(dir, failIo), 1);
  assert.equal(failed.stderr, "FAIL: missing symbols: ['line_result']\n");
  assert.equal(failed.stdout, '');
});

test('the command line takes no arguments and prints usage with exit 2', () => {
  const result = spawnSync(process.execPath, [CHECKER, '--help'], { encoding: 'utf8' });
  assert.equal(result.status, 2);
  assert.match(result.stderr, /Usage: node scripts\/check-transport-memory\.mjs/);
});

test('a snapshot size that is not hexadecimal fails instead of passing', () => {
  for (const size of ['10zz', 'zz', '-10']) {
    assert.throws(() => checkSymbols(table({ line_map: symbol('line_map', '.ext_ram.bss', size) })),
      { message: `FAIL: line_map has an unreadable size: ${size}` });
  }
});
