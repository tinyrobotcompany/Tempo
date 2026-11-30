// Generate current/future POSIX rules from installed IANA TZif footers (public-domain data).
// Run explicitly after OS tzdata updates; never part of an ordinary firmware build.
// Usage: node scripts/generate-timezones.mjs (writes firmware/components/station_core/timezones.c)
import { closeSync, openSync, readdirSync, readFileSync, readSync, statSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { compareCodePoints, jsonString } from './text-compat.mjs';

/** The zoneinfo search path Python's zoneinfo module uses on macOS and Linux. */
export const TZPATH = ['/usr/share/zoneinfo', '/usr/lib/zoneinfo', '/usr/share/lib/zoneinfo', '/etc/zoneinfo'];
const OUTPUT = fileURLToPath(new URL('../firmware/components/station_core/timezones.c', import.meta.url));
const MAXIMUM_RULE_LENGTH = 95;
const SUPPORTED_VERSIONS = new Set(['2', '3', '4']);

const isFile = file => { try { return statSync(file).isFile(); } catch { return false; } };
const isDirectory = file => { try { return statSync(file).isDirectory(); } catch { return false; } };

function startsWithMagic(file) {
  try {
    const descriptor = openSync(file, 'r');
    try {
      const magic = Buffer.alloc(4);
      return readSync(descriptor, magic, 0, 4, 0) === 4 && magic.toString('latin1') === 'TZif';
    } finally { closeSync(descriptor); }
  } catch { return false; }
}

// Walk like os.walk: symbolic links to directories are listed but not followed.
function filesBelow(folder, skip = new Set()) {
  let entries;
  try { entries = readdirSync(folder, { withFileTypes: true }); } catch { return []; }
  return entries.flatMap(entry => {
    const file = path.join(folder, entry.name);
    if (entry.isDirectory()) return skip.has(entry.name) ? [] : filesBelow(file);
    if (entry.isSymbolicLink() && isDirectory(file)) return [];
    return [file];
  });
}

/** Zone keys with a TZif file under any root, as zoneinfo.available_timezones() reports them. */
export function availableTimezones(roots = TZPATH) {
  const zones = new Set();
  for (const root of roots) {
    // right/ and posix/ hold alternative copies of every zone.
    for (const file of filesBelow(root, new Set(['right', 'posix']))) {
      const key = path.relative(root, file);
      if (key && !zones.has(key) && startsWithMagic(file)) zones.add(key);
    }
  }
  zones.delete('posixrules');
  return zones;
}

/** The POSIX TZ string in a TZif footer: the text between the last two newlines. */
export function posixRule(data) {
  const last = data.lastIndexOf(0x0a);
  if (last < 0) throw new Error('TZif data has no footer');
  const previous = last === 0 ? -1 : data.lastIndexOf(0x0a, last - 1);
  const footer = data.subarray(previous + 1, last);
  if (footer.some(byte => byte > 0x7f)) throw new Error('TZif footer is not ASCII');
  return footer.toString('latin1');
}

/** Sorted zone name to POSIX rule, from the first root that holds each zone. */
export function timezoneRules(roots = TZPATH) {
  const rules = new Map();
  for (const name of [...availableTimezones(roots)].sort(compareCodePoints)) {
    const file = roots.map(root => path.join(root, name)).find(isFile);
    if (!file) continue;
    const data = readFileSync(file);
    if (data.subarray(0, 4).toString('latin1') !== 'TZif' || !SUPPORTED_VERSIONS.has(data.subarray(4, 5).toString('latin1')))
      continue;
    const rule = posixRule(data);
    if (rule && rule.length <= MAXIMUM_RULE_LENGTH) rules.set(name, rule);
  }
  return rules;
}

export function renderTimezones(rules) {
  return [
    '/* Generated from installed IANA TZif footers; see scripts/generate-timezones.mjs. */',
    '#include "station_core.h"', '#include <string.h>',
    'const char *station_timezone_rule(const char *name) {',
    '    static const struct { const char *name, *rule; } zones[] = {',
    ...[...rules].map(([name, rule]) => `        {${jsonString(name)}, ${jsonString(rule)}},`),
    '    };', '    if (!name) return NULL;',
    '    for (unsigned i=0; i<sizeof(zones)/sizeof(zones[0]); ++i)',
    '        if (strcmp(name,zones[i].name)==0) return zones[i].rule;',
    '    return NULL;', '}',
  ].join('\n') + '\n';
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  const rules = timezoneRules();
  writeFileSync(OUTPUT, renderTimezones(rules));
  console.log(`Generated ${rules.size} time zones`);
}
