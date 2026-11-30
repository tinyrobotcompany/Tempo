// Regression coverage for content-based release notes and dependency PR names.
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { describe, test, beforeEach, afterEach } from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const CHECK = path.join(ROOT, '.github/scripts/changeset-check.sh');
const OLD = 'a'.repeat(40);
const NEW = 'b'.repeat(40);
const WORKFLOW = `name: Test
on: push
permissions:
  contents: read
jobs:
  test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@${OLD} # v6.1.0
        with:
          persist-credentials: false
      - run: echo tested
`;

describe('changeset policy', () => {
  let temp;
  let repo;
  const git = (...args) => execFileSync('git', args, { cwd: repo, stdio: 'pipe' });
  const write = (name, text) => {
    mkdirSync(path.dirname(path.join(repo, name)), { recursive: true });
    writeFileSync(path.join(repo, name), text);
  };
  const commit = () => { git('add', '.'); git('commit', '-qm', 'fixture'); };
  const check = (actor) => {
    commit();
    const env = { ...process.env, GITHUB_EVENT_NAME: 'pull_request', GITHUB_ACTOR: actor,
      GITHUB_BASE_REF: 'main', GITHUB_HEAD_REF: 'dependabot/github_actions/github-actions-123abc',
      GITHUB_REF_NAME: '123/merge' };
    return spawnSync('bash', [CHECK], { cwd: repo, env, encoding: 'utf8' });
  };
  const assertResult = (expected, actor = 'simonholmes001', label = '') => {
    const result = check(actor);
    assert.equal(result.status === 0, expected, `${label}\n${result.stdout}${result.stderr}`);
  };
  const resetMainToHead = () => { commit(); git('branch', '-f', 'main', 'HEAD'); };

  beforeEach(() => {
    temp = mkdtempSync(path.join(os.tmpdir(), 'tempo-ci-maintenance-'));
    repo = temp;
    git('init', '-q');
    git('config', 'user.email', 'test@example.com');
    git('config', 'user.name', 'test');
    git('branch', '-m', 'main');
    write('.github/workflows/ci.yaml', WORKFLOW);
    write('firmware/code.c', 'int value = 1;\n');
    write('.changeset/existing.md', 'Existing release note\n');
    commit();
    git('checkout', '-qb', 'dependabot/github_actions/github-actions-123abc');
  });
  afterEach(() => rmSync(temp, { recursive: true, force: true }));

  test('action pin update after human edit passes', () => {
    write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, NEW).replaceAll('v6.1.0', 'v7.0.1'));
    assertResult(true);
  });

  test('bot pin update passes', () => {
    write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, NEW));
    assertResult(true, 'dependabot[bot]');
  });

  test('grouped updates across workflows pass', () => {
    write('.github/workflows/security.yml', WORKFLOW);
    resetMainToHead();
    for (const name of ['ci.yaml', 'security.yml']) write(`.github/workflows/${name}`, WORKFLOW.replaceAll(OLD, NEW));
    assertResult(true);
  });

  test('application change on bot branch requires note', () => {
    write('firmware/code.c', 'int value = 2;\n');
    assertResult(false);
  });

  test('bot actor does not bypass application note', () => {
    write('firmware/code.c', 'int value = 2;\n');
    assertResult(false, 'dependabot[bot]');
  });

  test('mixed action and application changes require note', () => {
    write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, NEW));
    write('firmware/code.c', 'int value = 2;\n');
    assertResult(false);
  });

  test('workflow permissions, inputs and commands require notes', () => {
    for (const [before, after] of [['contents: read', 'contents: write'],
      ['persist-credentials: false', 'persist-credentials: true'],
      ['echo tested', 'echo changed'],
      ['actions/checkout', 'someone/checkout']]) {
      write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, NEW).replaceAll(before, after));
      assertResult(false, undefined, after);
    }
  });

  test('mutable action tag requires note', () => {
    write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, 'v7'));
    assertResult(false);
  });

  test('deleted application file requires note', () => {
    unlinkSync(path.join(repo, 'firmware/code.c'));
    assertResult(false);
  });

  test('deleted note does not satisfy application change', () => {
    unlinkSync(path.join(repo, '.changeset/existing.md'));
    write('firmware/code.c', 'int value = 2;\n');
    assertResult(false);
  });

  test('new workflow requires note', () => {
    write('.github/workflows/new.yaml', WORKFLOW.replaceAll(OLD, NEW));
    assertResult(false);
  });

  test('changed block scalar is not an action update', () => {
    for (const header of ['      - run: |', '      - run: >-']) {
      const baseline = `${WORKFLOW}${header}\n          - uses: actions/checkout@${OLD}\n`;
      write('.github/workflows/ci.yaml', baseline);
      resetMainToHead();
      write('.github/workflows/ci.yaml', baseline.replaceAll(OLD, NEW));
      assertResult(false, undefined, header);
    }
  });

  test('substantive change with note passes', () => {
    write('firmware/code.c', 'int value = 2;\n');
    write('.changeset/new.md', '---\n"tempo": patch\n---\nFix value.\n');
    assertResult(true);
  });

  test('multiline quoted script is not an action update', () => {
    const baseline = `${WORKFLOW}      - run: "echo start\n          - uses: actions/checkout@${OLD}\n          end"\n`;
    write('.github/workflows/ci.yaml', baseline);
    resetMainToHead();
    write('.github/workflows/ci.yaml', baseline.replaceAll(OLD, NEW));
    assertResult(false);
  });

  test('workflow mode change requires note', () => {
    write('.github/workflows/ci.yaml', WORKFLOW.replaceAll(OLD, NEW));
    chmodSync(path.join(repo, '.github/workflows/ci.yaml'), 0o755);
    assertResult(false);
  });
});

describe('CodeQL policy', () => {
  test('mixed CodeQL versions fail the real workflow check', () => {
    const root = mkdtempSync(path.join(os.tmpdir(), 'tempo-codeql-'));
    try {
      mkdirSync(path.join(root, 'scripts'));
      mkdirSync(path.join(root, 'workflows'));
      copyFileSync(path.join(ROOT, '.github/scripts/codeql-version.test.mjs'), path.join(root, 'scripts/codeql-version.test.mjs'));
      writeFileSync(path.join(root, 'workflows/security.yaml'),
        `      - uses: github/codeql-action/init@${OLD}\n      - uses: github/codeql-action/analyze@${NEW}\n`);
      // A nested runner inheriting NODE_TEST_CONTEXT reports to this runner and exits 0.
      const { NODE_TEST_CONTEXT, ...env } = process.env;
      const result = spawnSync(process.execPath, ['--test', path.join(root, 'scripts/codeql-version.test.mjs')], { env, encoding: 'utf8' });
      assert.notEqual(result.status, 0);
      assert.match(result.stdout, /update all CodeQL steps together/);
    } finally { rmSync(root, { recursive: true, force: true }); }
  });
});

describe('branch policy', () => {
  test('real branch check accepts dependency groups and rejects invalid names', () => {
    const workflow = readFileSync(path.join(ROOT, '.github/workflows/pr-checks.yaml'), 'utf8');
    const block = /        run: \|\n((?:          .*\n|\n)+)/.exec(workflow)[1];
    const script = block.split('\n').map(line => line.slice(10)).join('\n');
    const cases = { 'feature/ci-maintenance': true,
      'dependabot/github_actions/actions/checkout-7.0.1': true,
      'dependabot/github_actions/github-actions-123abc': true,
      'dependabot/github_actions/codeql-security-123abc': true,
      'dependabot/': false, 'dependabot//bad': false,
      'bad branch': false, main: false };
    for (const [branch, expected] of Object.entries(cases)) {
      const result = spawnSync('bash', ['-c', script], { env: { ...process.env, BRANCH: branch }, encoding: 'utf8' });
      assert.equal(result.status === 0, expected, `${branch}\n${result.stdout}`);
    }
  });
});

describe('repository automation language', () => {
  test('CI helper scripts are Node.js or shell, never Python', () => {
    const python = readdirSync(path.join(ROOT, '.github/scripts')).filter(name => name.endsWith('.py'));
    assert.deepEqual(python, []);
    for (const workflow of ['ci.yaml', 'security-audit.yaml']) {
      const text = readFileSync(path.join(ROOT, '.github/workflows', workflow), 'utf8');
      assert.doesNotMatch(text, /python3? (-c|\.github\/scripts\/)/, workflow);
    }
  });
});
