// Summarize a serial capture without copying raw lines, credentials or locations.
// Usage: node scripts/summarize-log.mjs <capture>
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { SPACE, compareCodePoints, decimalValue, pythonJson, readText } from './text-compat.mjs';

const D = '\\p{Nd}';
const pattern = source => new RegExp(source.replaceAll('\\d', D).replaceAll('\\s', `[${SPACE}]`), 'gu');

const ANSI_COLOUR = /\x1b\[[0-9;]*m/g;
const HEALTH = pattern('Display health: heartbeat=(\\d+), submitted_frames=(\\d+), uptime=(\\d+) s');
const MEMORY = pattern('Internal memory: free=(\\d+), largest=(\\d+), minimum=(\\d+)');
const WEATHER = pattern('weather: Fetch complete: HTTP (\\d+), (\\d+) bytes, [^\\r\\n]*?reason=(ok|http|parse|overflow|transport), elapsed=(\\d+) ms');
const TRANSPORT = pattern('transport: [^\\r\\n]*?HTTP (\\d+), (\\d+) bytes, complete=([01]), oversized=([01]), elapsed=(\\d+) ms');
const VERSION = pattern('App version:\\s*(\\d+\\.\\d+\\.\\d+)');
const RESET_REASON = pattern('Reset reason: (\\d+)');
const PANIC = pattern('Guru Meditation Error|Stack smashing protect failure|assert failed:');
const WIFI_DISCONNECT = pattern('Wi-Fi disconnected: reason=(\\d+)');
const WIFI_SCAN_COMPLETE = pattern('Wi-Fi scan: received \\d+ access points');
const LIMITATIONS = 'Only observed log events are reported. Missing events do not prove health. '
  + 'Keep the private original capture for backtrace decoding.';

const groups = (text, regex) => [...text.matchAll(regex)].map(match => match.slice(1));
const occurrences = (text, literal) => text.split(literal).length - 1;

function counts(text, regex) {
  const result = new Map();
  for (const [value] of groups(text, regex)) result.set(value, (result.get(value) ?? 0) + 1);
  return result;
}

function last(text, regex, names) {
  const values = groups(text, regex).at(-1);
  return values ? Object.fromEntries(names.map((name, index) => [name, decimalValue(values[index])])) : null;
}

/**
 * Integers are BigInt and counted values are Maps in first-seen order, so the
 * printed JSON matches the original tool exactly.
 */
export function summarize(capture) {
  const text = capture.replace(ANSI_COLOUR, '');
  return {
    versions: [...new Set(groups(text, VERSION).map(([version]) => version))].sort(compareCodePoints),
    reset_reasons_numeric: counts(text, RESET_REASON),
    ui_watchdog_restarts: occurrences(text, 'UI stopped responding; restart'),
    panic_markers: groups(text, PANIC).length,
    wifi_disconnect_reasons: counts(text, WIFI_DISCONNECT),
    wifi_scan_starts: occurrences(text, 'Wi-Fi scan: starting'),
    wifi_scans_completed: groups(text, WIFI_SCAN_COMPLETE).length,
    time_syncs: occurrences(text, 'Time synchronised'),
    last_display_health: last(text, HEALTH, ['heartbeat', 'submitted_frames', 'uptime_seconds']),
    last_internal_memory: last(text, MEMORY, ['free', 'largest', 'minimum']),
    weather_requests: groups(text, WEATHER).map(([http, bytes, reason, elapsed]) => (
      { http: decimalValue(http), bytes: decimalValue(bytes), reason, elapsed_ms: decimalValue(elapsed) })),
    transport_requests: groups(text, TRANSPORT).map(([http, bytes, complete, oversized, elapsed]) => (
      { http: decimalValue(http), bytes: decimalValue(bytes), complete: complete === '1',
        oversized: oversized === '1', elapsed_ms: decimalValue(elapsed) })),
    limitations: LIMITATIONS,
  };
}

export function formatSummary(summary) {
  return pythonJson(summary, 2);
}

const USAGE = 'usage: summarize-log [-h] capture';

function main(argv) {
  let parsed;
  try {
    parsed = parseArgs({ args: argv, allowPositionals: true, options: { help: { type: 'boolean', short: 'h' } } });
  } catch (error) {
    console.error(`${USAGE}\nsummarize-log: error: ${error.message}`);
    process.exit(2);
  }
  if (parsed.values.help) {
    console.log(`${USAGE}\n\nSummarize a serial capture without copying raw lines, credentials or locations.\n\n`
      + 'positional arguments:\n  capture\n\noptions:\n  -h, --help  show this help message and exit');
    return;
  }
  if (parsed.positionals.length !== 1) {
    console.error(`${USAGE}\nsummarize-log: error: expected exactly one capture file`);
    process.exit(2);
  }
  const capture = readText(readFileSync(parsed.positionals[0]), { lenient: true });
  console.log(formatSummary(summarize(capture)));
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv.slice(2));
