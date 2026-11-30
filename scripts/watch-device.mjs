// Build and app-flash changed firmware from a normal local Terminal session.
// Usage: node scripts/watch-device.mjs [--port /dev/cu.usbmodem…]
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const DEFAULT_PORT = '/dev/cu.usbmodem5C940599581';
const WATCHED_FOLDERS = ['main', 'components', 'vendor'];
const WATCHED_SUFFIXES = new Set(['.c', '.h', '.inc', '.txt', '.yml', '.cmake', '.html', '.js', '.css']);
const SETTLE_MILLISECONDS = 2000;
const POLL_MILLISECONDS = 1000;

const isFile = file => { try { return statSync(file).isFile(); } catch { return false; } };

// Recurse like pathlib's rglob: symbolic links to directories are not followed.
function filesBelow(folder) {
  let entries;
  try { entries = readdirSync(folder, { withFileTypes: true }); } catch { return []; }
  return entries.flatMap(entry => {
    const file = path.join(folder, entry.name);
    return entry.isDirectory() ? filesBelow(file) : isFile(file) ? [file] : [];
  });
}

// Python orders paths by their components, so 'a/b' sorts before 'a-b'.
function comparePathParts(left, right) {
  const [a, b] = [left.split('/'), right.split('/')];
  for (let index = 0; index < Math.min(a.length, b.length); index += 1)
    if (a[index] !== b[index]) return a[index] < b[index] ? -1 : 1;
  return a.length - b.length;
}

export function fingerprint(root = ROOT) {
  const firmware = path.join(root, 'firmware');
  const files = WATCHED_FOLDERS.flatMap(folder => filesBelow(path.join(firmware, folder)))
    .filter(file => WATCHED_SUFFIXES.has(path.extname(file)));
  let topLevel = [];
  try { topLevel = readdirSync(firmware); } catch { /* No firmware folder yet. */ }
  files.push(...topLevel.map(name => path.join(firmware, name)).filter(file => {
    const name = path.basename(file);
    return isFile(file) && ((name.startsWith('sdkconfig') && path.extname(name) !== '.old')
      || name === 'CMakeLists.txt' || name === 'partitions.csv');
  }));
  const credential = path.join(root, '.env');
  if (existsSync(credential)) files.push(credential);
  const digest = createHash('sha256');
  for (const file of files.map(item => path.relative(root, item)).sort(comparePathParts)) {
    digest.update(file);
    digest.update(readFileSync(path.join(root, file)));
  }
  return digest.digest('hex');
}

function runCommand(argv, options) {
  const result = spawnSync(argv[0], argv.slice(1), { ...options, stdio: 'inherit' });
  if (result.error) throw result.error;
  return result;
}

export function buildAndFlash(port, run = runCommand, root = ROOT) {
  // App-only updates must retain the partition table used by the previous build.
  const table = path.join(root, 'firmware/build/partition_table/partition-table.bin');
  if (!existsSync(table)) {
    console.log('No existing partition table: complete the documented first flash before using the watcher.');
    return false;
  }
  const baseline = path.join(root, 'build-host/watch-partition-table.bin');
  mkdirSync(path.dirname(baseline), { recursive: true });
  try {
    // Exclusive create: record the first table once and never replace an existing baseline.
    writeFileSync(baseline, readFileSync(table), { flag: 'wx' });
  } catch (error) {
    if (error.code !== 'EEXIST') throw error;
  }
  const originalTable = readFileSync(baseline);
  const before = fingerprint(root);
  const idf = path.join(root, 'scripts/idf.sh');
  if (run([idf, 'build'], { cwd: root }).status !== 0) {
    console.log('Build failed; nothing flashed.');
    return false;
  }
  if (fingerprint(root) !== before) {
    console.log('Sources/configuration changed during build; rebuilding before any flash.');
    return false;
  }
  if (!readFileSync(table).equals(originalTable)) {
    console.log('Partition layout changed; app-only flashing refused. A deliberate full flash is required.');
    return false;
  }
  if (run([idf, '-p', port, 'app-flash'], { cwd: root }).status !== 0) {
    console.log('Flash failed. Close other serial monitors and check the USB connection; press Enter to retry.');
    return false;
  }
  console.log('Updated device successfully. Watching for further changes. Ctrl+C stops.');
  return true;
}

const sleep = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

async function watch(port) {
  console.log('Close any existing serial monitor. Build/flash output is shown here.');
  let previous = null;
  // Enter explicitly retries a failed build/flash without editing files.
  createInterface({ input: process.stdin }).on('line', () => { previous = null; });
  process.on('SIGINT', () => {
    console.log('\nWatcher stopped.');
    process.exit(0);
  });
  for (;;) {
    const current = fingerprint();
    if (current !== previous) {
      await sleep(SETTLE_MILLISECONDS);
      if (fingerprint() !== current) continue;
      buildAndFlash(port);
      // sdkconfig can be updated by a successful configure; recheck once.
      previous = current;
    }
    await sleep(POLL_MILLISECONDS);
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { values } = parseArgs({ options: { port: { type: 'string', default: DEFAULT_PORT } } });
  await watch(values.port);
}
