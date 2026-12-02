// The "Required" aggregate gate. Input: CHECK_RESULTS, the JSON of the job's `needs`.
// It passes only when every selected job succeeded and every unselected job was skipped;
// a cancelled, failed or unexpectedly skipped job blocks, as does an unreadable selection.
import { pathToFileURL } from 'node:url';

const ALWAYS_SELECTED = ['changes', 'host-tests'];
// Jobs that "PR Rules" (job id `changes`) selects through an output of the same name.
const CONDITIONAL = ['firmware', 'infrastructure', 'security'];

function conditionalJobPassed(selected, result) {
  return (selected === 'true' && result === 'success') || (selected === 'false' && result === 'skipped');
}

/** Names of the jobs that keep the gate closed; empty when it may pass. */
export function requiredFailures(results) {
  const failures = ALWAYS_SELECTED.filter(job => results?.[job]?.result !== 'success');
  const selection = results?.changes?.outputs ?? {};
  for (const job of CONDITIONAL)
    if (!conditionalJobPassed(selection[job], results?.[job]?.result)) failures.push(job);
  return failures;
}

function main() {
  const results = JSON.parse(process.env.CHECK_RESULTS ?? '');
  if (results === null || typeof results !== 'object' || Array.isArray(results))
    throw new Error('CHECK_RESULTS must be the JSON object of job results');
  const failures = requiredFailures(results);
  if (failures.length > 0) {
    console.error(`Required validation did not succeed: ${failures.join(', ')}`);
    process.exit(1);
  }
  console.log('Every selected validation job succeeded.');
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main();
