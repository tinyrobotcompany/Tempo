import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { normalized } from './action-version-only.mjs';

const SCRIPT = fileURLToPath(new URL('./action-version-only.mjs', import.meta.url));
const OLD = 'a'.repeat(40);
const NEW = 'b'.repeat(40);

test('pinned action references and their version comments are normalized', () => {
  assert.equal(normalized(`      - uses: actions/checkout@${OLD} # v6.1.0\n`), '      - uses: actions/checkout@PIN\n');
  assert.equal(normalized(`  - uses: github/codeql-action/init@${NEW}\n`), '  - uses: github/codeql-action/init@PIN\n');
  assert.equal(normalized(`- uses: a/b@${OLD} #v1.2.3-rc.1 \n`), '- uses: a/b@PIN\n');
  assert.equal(normalized(`- uses: a/b@${OLD}`), '- uses: a/b@PIN\n');
});

test('mutable refs, other comments and inline keys are left unchanged', () => {
  for (const line of ['- uses: actions/checkout@v7\n', `- uses: actions/checkout@${OLD} # pinned\n`,
    `    uses: actions/checkout@${OLD}\n`, `- uses: a/b@${OLD} # v1 extra\n`, `- uses: a/b@${OLD.slice(1)}\n`])
    assert.equal(normalized(line), line);
});

test('block scalar content is never normalized and the block ends at its own indent', () => {
  const pin = `- uses: a/b@${OLD}`;
  for (const header of ['run: |', 'run: >-', 'run: |+ # note', 'key:   >  ']) {
    const text = `${header}\n  ${pin}\n\n  ${pin}\n${pin}\n`;
    assert.equal(normalized(text), `${header}\n  ${pin}\n\n  ${pin}\n- uses: a/b@PIN\n`, header);
  }
  // Content of a sequence key starts after '- ', so it is two columns deeper.
  assert.equal(normalized(`- run: |2\n    ${pin}\n  ${pin}\n`), `- run: |2\n    ${pin}\n  - uses: a/b@PIN\n`);
});

test('unterminated quoted scalars make the comparison inconclusive', () => {
  assert.equal(normalized('- run: "echo start\n'), null);
  assert.equal(normalized("key: 'value\n"), null);
  assert.equal(normalized('- run: "closed"\nkey: \'closed\'\n'), '- run: "closed"\nkey: \'closed\'\n');
});

test('line handling matches the original splitlines semantics', () => {
  // CRLF keeps the carriage return, so the pin is not normalized.
  assert.equal(normalized(`- uses: a/b@${OLD}\r\n`), `- uses: a/b@${OLD}\r\n`);
  // A lone carriage return or other Unicode line break still ends a line.
  assert.equal(normalized(`x: 1\r- uses: a/b@${OLD} `), `x: 1\r- uses: a/b@${OLD} `);
  assert.equal(normalized(`x: 1 - uses: a/b@${OLD}\n`), 'x: 1 - uses: a/b@PIN\n');
  // A block header followed by a carriage return still opens a block.
  assert.equal(normalized(`run: | # c\r\n  - uses: a/b@${OLD}\n`), `run: | # c\r\n  - uses: a/b@${OLD}\n`);
  // Unicode word characters belong to the action name as in Python's \w.
  assert.equal(normalized(`- uses: ä/b@${OLD}\n`), '- uses: ä/b@PIN\n');
  assert.equal(normalized(''), '');
});

function repository() {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-action-version-'));
  const git = (...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8' }).trim();
  const write = (name, text) => {
    mkdirSync(path.dirname(path.join(dir, name)), { recursive: true });
    writeFileSync(path.join(dir, name), text);
  };
  const commit = () => { git('add', '-A'); git('commit', '-qm', 'change'); return git('rev-parse', 'HEAD'); };
  git('init', '-q'); git('config', 'user.email', 'tests@example.invalid'); git('config', 'user.name', 'Tests');
  return { dir, git, write, commit };
}

function run(cwd, ...args) {
  return spawnSync(process.execPath, [SCRIPT, ...args], { cwd, encoding: 'utf8' }).status;
}

test('command exits 0 only when every changed workflow differs by pinned versions alone', () => {
  const repo = repository();
  try {
    repo.write('.github/workflows/ci.yml', `- uses: a/b@${OLD} # v1\n`);
    repo.write('README.md', 'docs\n');
    const base = repo.commit();
    repo.git('checkout', '-qb', 'feature');
    assert.equal(run(repo.dir, base, 'HEAD'), 1, 'no changes');
    repo.write('.github/workflows/ci.yml', `- uses: a/b@${NEW} # v2\n`);
    const pinned = repo.commit();
    assert.equal(run(repo.dir, base, pinned), 0);
    // The base is resolved through the merge base, so later main commits are ignored.
    repo.git('checkout', '-q', base);
    repo.write('README.md', 'main moved\n');
    const advancedMain = repo.commit();
    assert.equal(run(repo.dir, advancedMain, pinned), 0);
    repo.git('checkout', '-q', 'feature');
    repo.write('README.md', 'other\n');
    assert.equal(run(repo.dir, base, repo.commit()), 1, 'non-workflow file');
    assert.equal(run(repo.dir, 'missing-ref', 'HEAD'), 1, 'git failure');
    assert.equal(run(repo.dir, base), 1, 'missing argument');
  } finally { rmSync(repo.dir, { recursive: true, force: true }); }
});

test('command rejects added files, invalid UTF-8 and inconclusive YAML', () => {
  const repo = repository();
  try {
    repo.write('.github/workflows/ci.yml', `- run: "x\n- uses: a/b@${OLD}\n`);
    repo.write('.github/workflows/bytes.yml', `- uses: a/b@${OLD}\n`);
    const base = repo.commit();
    repo.write('.github/workflows/ci.yml', `- run: "x\n- uses: a/b@${NEW}\n`);
    assert.equal(run(repo.dir, base, repo.commit()), 1, 'quoted');
    repo.git('reset', '-q', '--hard', base);
    writeFileSync(path.join(repo.dir, '.github/workflows/bytes.yml'), Buffer.from([0x2d, 0x20, 0xff, 0x0a]));
    assert.equal(run(repo.dir, base, repo.commit()), 1, 'invalid UTF-8');
    repo.git('reset', '-q', '--hard', base);
    repo.write('.github/workflows/new.yml', `- uses: a/b@${NEW}\n`);
    assert.equal(run(repo.dir, base, repo.commit()), 1, 'added workflow');
  } finally { rmSync(repo.dir, { recursive: true, force: true }); }
});
