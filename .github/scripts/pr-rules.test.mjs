// The branch-name and PR-title rules that the "PR Rules" job runs.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const script = name => fileURLToPath(new URL(name, import.meta.url));
const passes = (name, env) =>
  spawnSync('bash', ['-e', script(name)], { env: { ...process.env, ...env }, encoding: 'utf8' }).status === 0;

test('branch names follow the type/description convention or the Dependabot pattern', () => {
  const cases = {
    'feat/external-power-management': true, 'feature/external-power-management': true,
    'fix/parser-validation': true, 'ci/checks': true, 'feature/ci-maintenance': true,
    'hardening/tls': true, 'docs/a/b': true,
    'dependabot/github_actions/actions/setup-node-7.1.0': true,
    'dependabot/github_actions/actions/checkout-7.0.1': true,
    'dependabot/github_actions/github-actions-123abc': true,
    'dependabot/github_actions/codeql-security-123abc': true,
    'dependabot/npm_and_yarn/package-1.2.3': true,
    main: false, 'unknown/name': false, 'feat/': false, 'feat/Uppercase': false,
    'feat/two words': false, 'bad branch': false, 'feature//invalid': false, 'feat/a/b/c': false,
    'dependabot/': false, 'dependabot//bad': false, '': false,
  };
  for (const [branch, expected] of Object.entries(cases))
    assert.equal(passes('check-branch-name.sh', { BRANCH: branch }), expected, branch);
});

test('PR titles follow Conventional Commits within 100 characters', () => {
  const cases = {
    'ci: simplify PR checks': true, 'feat(phone): add local mode': true, 'fix!: drop legacy flag': true,
    'refactor(scripts/dev-tools): port': true, 'revert: undo change': true,
    [`docs: ${'x'.repeat(100)}`]: true, [`docs: ${'x'.repeat(101)}`]: false,
    'Fix: capitalised type': false, 'feature: unknown type': false, 'ci simplify': false,
    'ci:missing space': false, 'feat(Scope): uppercase scope': false, 'ci: ': false, '': false,
  };
  for (const [title, expected] of Object.entries(cases))
    assert.equal(passes('check-pr-title.sh', { PR_TITLE: title }), expected, title);
});
