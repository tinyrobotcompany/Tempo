#!/usr/bin/env node
// Capture bounded PRIM contracts for transport integration, without exposing the key.
// Desktop diagnostic only: it never flashes or changes the display. Exit 0 when every
// contract checks out, 1 when the project .env has no single valid key, 2 otherwise.
import { closeSync, fchmodSync, mkdirSync, openSync, readFileSync, realpathSync, writeSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const BASE = 'https://prim.iledefrance-mobilites.fr/marketplace/';
export const LIMIT = 4 * 1024 * 1024;
const TIMEOUT_MS = 20_000;
const USAGE = 'Usage: node scripts/check-transport-services.mjs --latitude <deg> --longitude <deg> [--radius <m>]';
const CREDENTIAL_FIELDS = ['apikey', 'api_key', 'authorization', 'token'];
const REFERENCE_STOP = 'STIF:StopPoint:Q:463158:'; // Documented Châtelet example.
const REFERENCE_LINE = 'line:IDFM:C01727'; // Known RER C line.

const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);
const has = (object, key) => Object.hasOwn(object, key);
const count = (value) => (Array.isArray(value) || typeof value === 'string' ? value.length
  : isObject(value) ? Object.keys(value).length : 0);
// Python truthiness, so provider payloads are judged exactly as before.
const truthy = (value) => (isObject(value) || Array.isArray(value) ? count(value) > 0 : Boolean(value));

export function parseKey(contents) {
  const values = [];
  for (const raw of contents.split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith('#') || !line.includes('=')) continue;
    const at = line.indexOf('=');
    const name = line.slice(0, at).trim().replace(/^export /, '');
    if (name === 'IDFM_PRIM_API_KEY') values.push(line.slice(at + 1).trim().replace(/^["']+|["']+$/g, ''));
  }
  if (values.length !== 1 || !values[0] || /\s/.test(values[0])) {
    throw new Error('Expected one non-empty IDFM_PRIM_API_KEY without whitespace.');
  }
  return values[0];
}

export const loadKey = (root, read = readFileSync) => parseKey(read(path.join(root, '.env'), 'utf8'));

export function scrub(value, key) {
  if (Array.isArray(value)) return value.map((item) => scrub(item, key));
  if (isObject(value)) {
    return Object.fromEntries(Object.entries(value)
      .filter(([name]) => !CREDENTIAL_FIELDS.includes(name.toLowerCase()))
      .map(([name, item]) => [name.split(key).join('[REDACTED]'), scrub(item, key)]));
  }
  return typeof value === 'string' ? value.split(key).join('[REDACTED]') : value;
}

// Fixtures stay local and owner-readable; no credential or full URL logging.
function saveJson(file, value) {
  const fd = openSync(file, 'w', 0o600);
  try {
    fchmodSync(fd, 0o600);
    writeSync(fd, JSON.stringify(value, null, 2) + '\n');
  } finally {
    closeSync(fd);
  }
}

export function nearbyStops(data) {
  const stops = [];
  for (const place of Array.isArray(data.places_nearby) ? data.places_nearby : []) {
    if (!isObject(place) || place.embedded_type !== 'stop_point') continue;
    const stop = truthy(place.stop_point) ? place.stop_point : {};
    const identifier = has(stop, 'id') ? stop.id : (place.id ?? '');
    // Numeric platform identifiers have a documented SIRI StopPoint mapping.
    const match = typeof identifier === 'string' && identifier.match(/^stop_point:IDFM:(\d+)$/);
    if (!match || stops.some((existing) => existing.id === identifier)) continue;
    stops.push({ id: identifier, monitoring_ref: `STIF:StopPoint:Q:${match[1]}:`,
      name: has(stop, 'name') ? stop.name : (place.name ?? ''), lines: stop.lines ?? [] });
  }
  return stops;
}

export function siriSummary(data) {
  const siri = [data.Siri, data.siri].find(truthy) ?? {};
  const delivery = truthy(siri.ServiceDelivery) ? siri.ServiceDelivery : {};
  let deliveries = delivery.StopMonitoringDelivery ?? [];
  if (isObject(deliveries)) deliveries = [deliveries];
  return {
    delivery_count: deliveries.length,
    visits: deliveries.reduce((sum, item) => sum + count(item.MonitoredStopVisit ?? []), 0),
    provider_errors: deliveries.filter((item) => truthy(item.ErrorCondition) || item.Status === false).length,
  };
}

async function readBounded(body, limit) {
  const chunks = [];
  let size = 0;
  const reader = body.getReader();
  while (size <= limit) {
    const { done, value } = await reader.read();
    if (done) break;
    chunks.push(value);
    size += value.length;
  }
  await reader.cancel().catch(() => {});
  return Buffer.concat(chunks).subarray(0, limit + 1);
}

class UsageError extends Error {}

function parseOptions(argv) {
  let values;
  try {
    ({ values } = parseArgs({ args: argv, strict: true, allowPositionals: false, options: {
    latitude: { type: 'string' }, longitude: { type: 'string' }, radius: { type: 'string', default: '2000' } } }));
  } catch (error) {
    throw new UsageError(error.message);
  }
  const number = (text) => (text?.trim() ? Number(text) : NaN);
  const latitude = number(values.latitude);
  const longitude = number(values.longitude);
  const radius = /^[+-]?\d+$/.test(values.radius.trim()) ? Number(values.radius) : NaN;
  if (!(Number.isFinite(latitude) && latitude >= -90 && latitude <= 90 && Number.isFinite(longitude)
      && longitude >= -180 && longitude <= 180 && radius >= 100 && radius <= 3000)) {
    throw new UsageError('Invalid coordinates or radius (100–3000 metres).');
  }
  return { latitude, longitude, radius };
}

export async function main(argv, { root = ROOT, fetch = globalThis.fetch, print = console.log,
  loadKey: readKey = loadKey } = {}) {
  const args = parseOptions(argv);
  let key;
  try {
    key = readKey(root);
  } catch {
    print('Check the project .env contains exactly one valid IDFM_PRIM_API_KEY.');
    return 1;
  }
  const destination = path.join(root, 'build-host/transport-preflight');
  mkdirSync(destination, { recursive: true });
  const report = { checks: [] };

  async function request(label, route, parameters) {
    const entry = { service: label };
    report.checks.push(entry);
    const url = `${BASE}${route}?${new URLSearchParams(Object.entries(parameters).map(([k, v]) => [k, String(v)]))}`;
    try {
      const response = await fetch(url, { redirect: 'manual', signal: AbortSignal.timeout(TIMEOUT_MS),
        headers: { apikey: key, Accept: 'application/json', 'Accept-Encoding': 'identity' } });
      if (response.status < 200 || response.status > 299) {
        await response.body?.cancel().catch(() => {});
        entry.http = response.status;
        print(`${label}: HTTP ${response.status}. Access/quota/endpoint needs checking.`);
        return null;
      }
      entry.http = response.status;
      const raw = response.body ? await readBounded(response.body, LIMIT) : Buffer.alloc(0);
      entry.bytes = raw.length;
      if (raw.length > LIMIT) {
        entry.error = 'response_over_4MiB';
        print(`${label}: HTTP ${response.status}, exceeds 4 MiB; stopped safely.`);
        return null;
      }
      const data = JSON.parse(raw.toString('utf8'));
      if (!isObject(data)) {
        entry.error = 'unexpected_json_shape';
        return null;
      }
      entry.json = true;
      // Raw content is never printed. Redact credentials before local capture.
      saveJson(path.join(destination, `${label}.json`), scrub(data, key));
      print(`${label}: HTTP ${response.status}, ${raw.length} bytes, JSON saved.`);
      return data;
    } catch (error) {
      entry.error = error.name;
      print(`${label}: ${error.name}; no secret or response contents printed.`);
      return null;
    }
  }

  const nearby = await request('nearby',
    `v2/navitia/coord/${args.longitude.toFixed(6)};${args.latitude.toFixed(6)}/places_nearby`,
    { 'type[]': 'stop_point', count: 8, distance: args.radius, depth: 2, disable_geojson: 'true', disable_disruption: 'true' });
  const stops = truthy(nearby) ? nearbyStops(nearby) : [];
  report.nearby_mappable_platforms = stops.length;
  print(`Nearby platforms with documented SIRI identifiers: ${stops.length}`);
  for (const [index, stop] of stops.slice(0, 2).entries()) {
    const data = await request(`departures-${index + 1}`, 'stop-monitoring', { MonitoringRef: stop.monitoring_ref });
    if (truthy(data)) {
      const summary = siriSummary(data);
      Object.assign(report.checks.at(-1), summary);
      print(`Departures ${index + 1}: ${summary.visits} visits; ${summary.provider_errors} provider errors.`);
    }
  }
  // If discovery cannot map a platform, independently check the documented
  // Châtelet example to distinguish API permission from identifier issues.
  if (!stops.length) {
    const data = await request('departures-reference', 'stop-monitoring', { MonitoringRef: REFERENCE_STOP });
    if (truthy(data)) Object.assign(report.checks.at(-1), siriSummary(data));
  }
  const lineId = stops.flatMap((stop) => (Array.isArray(stop.lines) ? stop.lines : []))
    .find((line) => isObject(line) && typeof line.id === 'string' && /^line:IDFM:C\d+$/.test(line.id))?.id;
  report.traffic_uses_nearby_line = Boolean(lineId);
  // Known RER C endpoint tests compact responses even if nearby discovery fails.
  const selectedLine = lineId ?? REFERENCE_LINE;
  const traffic = await request('traffic-compact',
    `v2/navitia/line_reports/lines/${encodeURIComponent(selectedLine)}/line_reports`,
    { count: 1, depth: 0, disable_geojson: 'true' });
  if (truthy(traffic)) {
    const lines = (traffic.line_reports ?? []).map((item) => item.line?.id);
    report.traffic_line_matches_request = lines.includes(selectedLine);
    report.traffic_report_count = lines.length;
    report.disruption_count = count(traffic.disruptions ?? []);
  }
  saveJson(path.join(destination, 'report.json'), report);
  print('Diagnostic capture complete: build-host/transport-preflight/report.json');
  print('This checks access and payload contracts; it does not flash or change the display.');
  const departuresOk = report.checks.filter((check) => check.service.startsWith('departures-'))
    .every((check) => check.http === 200 && (check.delivery_count ?? 0) > 0 && (check.provider_errors ?? 0) === 0);
  return truthy(nearby) && stops.length && truthy(traffic) && departuresOk && report.traffic_line_matches_request ? 0 : 2;
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    process.exitCode = await main(process.argv.slice(2));
  } catch (error) {
    if (!(error instanceof UsageError)) throw error;
    console.error(`${USAGE}\n${error.message}`);
    process.exitCode = 2;
  }
}
