// Detect changes to files consumed by the ESP32 firmware build, including deletions,
// and evaluate the aggregate "CI Required" gate.
import { execFileSync, spawnSync } from 'node:child_process';
import { appendFileSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const FIRMWARE_INPUTS_OUTSIDE_FIRMWARE = new Set(['scripts/ota-release.py', 'scripts/generate_transport_config.py']);
const ALWAYS_REQUIRED_JOBS = ['changes', 'host-tests', 'changeset', 'certificates'];

export function affectsFirmware(path) {
  if (path.startsWith('firmware/'))
    return !(path.endsWith('.md') || path.endsWith('.log') || path.includes('/build/') || path.includes('/managed_components/'));
  return FIRMWARE_INPUTS_OUTSIDE_FIRMWARE.has(path);
}

function selectedJobSucceeded(selected, result) {
  return (selected === 'true' && result === 'success') || (selected === 'false' && result === 'skipped');
}

export function gate(results) {
  const infrastructure = results['infrastructure-changes'] ?? {};
  if (infrastructure.result !== 'success'
    || !selectedJobSucceeded(infrastructure.outputs?.infrastructure, results.infrastructure?.result))
    return false;
  if (ALWAYS_REQUIRED_JOBS.some(name => results[name]?.result !== 'success')) return false;
  return selectedJobSucceeded(results.changes.outputs?.firmware, results.firmware?.result);
}

function git(...args) {
  return execFileSync('git', args, { encoding: 'utf8' });
}

function lines(text) {
  return text.split('\n').filter(line => line !== '');
}

function changedPaths(event) {
  const pullRequest = event.pull_request;
  if (pullRequest) return lines(git('diff', '--name-only', `${pullRequest.base.sha}...${pullRequest.head.sha}`));
  const head = process.env.GITHUB_SHA;
  let base = event.before ?? '';
  if (!base || /^0+$/.test(base)) {
    // New tags: compare with the preceding release, or all files for the first release.
    const previous = spawnSync('git', ['describe', '--tags', '--abbrev=0', '--match', 'v*', `${head}^`], { encoding: 'utf8' });
    base = previous.status === 0 ? previous.stdout.trim() : '';
  }
  return lines(base ? git('diff', '--name-only', base, head) : git('ls-tree', '-r', '--name-only', head));
}

function main() {
  if (process.env.CHECK_RESULTS) {
    if (!gate(JSON.parse(process.env.CHECK_RESULTS))) {
      console.error('Required validation did not succeed');
      process.exit(1);
    }
    return;
  }
  const event = JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH, 'utf8'));
  const firmwarePaths = changedPaths(event).filter(affectsFirmware);
  const value = String(firmwarePaths.length > 0);
  appendFileSync(process.env.GITHUB_OUTPUT, `firmware=${value}\n`);
  console.log(`ESP32 build inputs changed: ${value}`);
  for (const path of firmwarePaths) console.log(path);
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main();
