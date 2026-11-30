// Exercise the actual shell validator embedded in the PR workflow.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import test from 'node:test';

test('actual workflow validator accepts conventional and dependency branches only', () => {
  const workflow = readFileSync(new URL('../workflows/pr-checks.yaml', import.meta.url), 'utf8');
  const block = workflow.split('        run: |\n')[1].split('\n  pr-title:')[0];
  const script = block.split('\n').map(line => line.slice(10)).join('\n');
  const cases = {
    'feat/external-power-management': true,
    'feature/external-power-management': true,
    'fix/parser-validation': true,
    'ci/checks': true,
    'dependabot/github_actions/actions/setup-node-7.1.0': true,
    'dependabot/npm_and_yarn/package-1.2.3': true,
    main: false, 'unknown/name': false, 'feat/': false,
    'feat/Uppercase': false, 'feat/two words': false,
    'feature//invalid': false, 'feat/a/b/c': false,
    'dependabot/': false,
  };
  for (const [branch, expected] of Object.entries(cases)) {
    const result = spawnSync('bash', ['-e', '-c', script], { env: { ...process.env, BRANCH: branch }, encoding: 'utf8' });
    assert.equal(result.status === 0, expected, `${branch}\n${result.stdout}${result.stderr}`);
  }
});
