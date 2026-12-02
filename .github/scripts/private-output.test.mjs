import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdtempSync, readFileSync, rmSync, statSync, symlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const TESTS = fileURLToPath(new URL('../../tests', import.meta.url));
const run = (command, args) => spawnSync(command, args, { encoding: 'utf8' });
const mode = file => statSync(file).mode & 0o777;

test('private output is owner-only under a permissive umask, for existing files, and refuses symlinks', () => {
  const folder = mkdtempSync(path.join(os.tmpdir(), 'tempo-private-output-'));
  try {
    const source = path.join(folder, 'probe.c');
    writeFileSync(source, '#define _POSIX_C_SOURCE 200809L\n#include "private_output.h"\nint main(int argc,char **argv){(void)argc;umask(0);FILE *f=private_output(argv[1]);if(!f)return 2;fputs("fixture",f);return fclose(f);}\n');
    const program = path.join(folder, 'probe');
    const compiled = run('cc', ['-std=c11', '-Wall', '-Wextra', '-Werror', '-I', TESTS, source, '-o', program]);
    assert.equal(compiled.status, 0, compiled.stderr);
    const artifact = path.join(folder, 'artifact');
    assert.equal(run(program, [artifact]).status, 0);
    assert.equal(mode(artifact), 0o600);
    chmodSync(artifact, 0o666);
    assert.equal(run(program, [artifact]).status, 0);
    assert.equal(mode(artifact), 0o600);
    const link = path.join(folder, 'link');
    symlinkSync(artifact, link);
    assert.equal(run(program, [link]).status, 2);
    assert.equal(readFileSync(artifact, 'utf8'), 'fixture');
  } finally { rmSync(folder, { recursive: true, force: true }); }
});
