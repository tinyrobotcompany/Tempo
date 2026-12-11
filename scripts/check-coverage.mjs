#!/usr/bin/env node
// Fail closed on missing first-party C instrumentation or <80% line coverage.
import { execFileSync } from 'node:child_process';
import { readdirSync, realpathSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const FLOOR = 80;
const ROOT = path.resolve(import.meta.dirname, '..');

export const EXCLUDED = {
  'firmware/components/station_core/cities.inc': 'Generated city data, not executable code.',
  'firmware/main/main.c': 'ESP-IDF/BSP startup, physical touch/display and reset watchdog; device acceptance required.',
  'firmware/components/station_core/timezones.c': 'Generated IANA table; tested but excluded from percentage to avoid inflating it.',
};
export const BINARIES = ['test_identity_store', 'test_device_identity', 'test_device_enrollment', 'test_phone_dns', 'test_phone_tls', 'test_pairing', 'test_credentials', 'test_update_policy', 'test_update_service', 'test_core', 'test_settings', 'test_network', 'test_weather', 'test_weather_service',
  'test_transport', 'test_transport_service', 'test_transport_json_filter',
  'test_phone_protocol', 'test_phone_server',
  'ui/test_ui', 'ui/test_map_tiles'];
const UNIT_PREFIXES = ['firmware/components/station_core/', 'firmware/components/station_weather/', 'firmware/components/station_transport/'];
const UNIT_FILES = ['firmware/main/phone_protocol.c'];

// Every expected file must have executable lines; returns rows sorted by path and the files below the floor.
export function evaluate(files, expected, threshold = FLOOR) {
  const rows = [...expected].sort().map(relative => {
    const lines = Object.hasOwn(files, relative) ? files[relative] : undefined;
    if (!lines || lines.count === 0) throw new Error(`Missing executable coverage for ${relative}`);
    return { path: relative, ...lines, percent: (100 * lines.covered) / lines.count };
  });
  return [rows, rows.filter(row => row.percent < threshold).map(row => row.path)];
}

// First-party .c/.inc files under firmware/main and firmware/components, minus fonts and documented exclusions.
export function expectedFiles(root) {
  const expected = new Set();
  for (const base of ['firmware/main', 'firmware/components']) {
    let entries;
    try {
      entries = readdirSync(path.join(root, base), { recursive: true });
    } catch (error) {
      if (error.code === 'ENOENT') continue;
      throw error;
    }
    for (const entry of entries) {
      const relative = path.posix.join(base, entry.split(path.sep).join('/'));
      if (!['.c', '.inc'].includes(path.extname(relative))) continue;
      if (relative.split('/').includes('fonts') || Object.hasOwn(EXCLUDED, relative)) continue;
      expected.add(relative);
    }
  }
  return expected;
}

function resolveLoosely(file) {
  try {
    return realpathSync(file);
  } catch {
    return path.resolve(file);
  }
}

// Line summaries keyed by repository-relative path; files outside the repository are ignored.
function firstPartyLines(exported, root) {
  const lines = {};
  for (const record of exported.data[0].files) {
    const relative = path.relative(root, resolveLoosely(record.filename));
    if (relative && !relative.startsWith('..') && !path.isAbsolute(relative)) {
      lines[relative.split(path.sep).join('/')] = record.summary.lines;
    }
  }
  return lines;
}

function totals(rows) {
  const count = rows.reduce((sum, row) => sum + row.count, 0);
  const covered = rows.reduce((sum, row) => sum + row.covered, 0);
  if (count === 0) throw new Error('No first-party firmware sources to measure; coverage cannot pass empty.');
  return { count, covered, percent: (100 * covered) / count };
}

const xcrun = (args, options = { encoding: 'utf8', maxBuffer: 1024 ** 3 }) => execFileSync('xcrun', args, options);
const writeReport = (file, report) => writeFileSync(file, `${JSON.stringify(report, null, 2)}\n`);

export function checkCoverage({ root = ROOT, run = xcrun, log = console.log } = {}) {
  const output = path.join(root, 'build-host/coverage');
  const objects = BINARIES.flatMap(name => ['-object', path.join(root, 'build-host', name)]);
  const exportArgs = profile => ['llvm-cov', 'export', `-instr-profile=${path.join(output, profile)}`, ...objects];

  const expected = expectedFiles(root);
  const [rows, failed] = evaluate(firstPartyLines(JSON.parse(run(exportArgs('coverage.profdata'))), root), expected);
  const { count, covered, percent } = totals(rows);
  writeReport(path.join(output, 'firmware.json'), {
    metric: 'executable line coverage (host unit and integration tests)',
    minimum_per_file: FLOOR, count, covered, percent, files: rows, exclusions: EXCLUDED,
    other_exclusions: ['generated fonts', 'third-party SDK/LVGL/cJSON', 'test code'],
  });
  for (const row of rows) log(`${row.percent.toFixed(2).padStart(6)}% ${row.path}`);
  log(`Firmware host coverage: ${percent.toFixed(2)}% (${covered}/${count}); minimum 80% for EVERY included file`);

  // llvm-cov show takes its first binary as a positional argument, so drop the first -object flag.
  const showArgs = exportArgs('coverage.profdata');
  showArgs[1] = 'show';
  showArgs.splice(3, 1);
  showArgs.push('-format=html', `-output-dir=${path.join(output, 'html')}`, ...[...expected].sort().map(relative => path.join(root, relative)));
  run(showArgs, { stdio: ['ignore', 'ignore', 'inherit'] });

  const unitExpected = [...expected].filter(relative => UNIT_PREFIXES.some(prefix => relative.startsWith(prefix)) || UNIT_FILES.includes(relative));
  const [unitRows, unitFailed] = evaluate(firstPartyLines(JSON.parse(run(exportArgs('unit.profdata'))), root), unitExpected);
  const unit = totals(unitRows);
  writeReport(path.join(output, 'unit.json'), {
    metric: 'core unit-test executable line coverage (integration profiles excluded)',
    minimum_per_file: FLOOR, percent: unit.percent, files: unitRows,
  });
  log(`Core unit-only coverage: ${unit.percent.toFixed(2)}%`);

  const allFailed = [...failed, ...unitFailed];
  if (allFailed.length) throw new Error(`Coverage below 80%: ${allFailed.join(', ')}`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  try {
    checkCoverage();
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
