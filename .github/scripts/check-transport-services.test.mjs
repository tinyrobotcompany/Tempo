// scripts/check-transport-services.mjs: every case of the former Python preflight test, plus more.
// No network: fetch is injected. Credentials are in-memory placeholders only.
import assert from 'node:assert/strict';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { LIMIT, loadKey, main, nearbyStops, parseKey, scrub, siriSummary } from '../../scripts/check-transport-services.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const PROBE = path.join(ROOT, 'scripts/check-transport-services.mjs');
const SECRET = 'test-secret-do-not-print';

function scratch(t) {
  const base = path.join(ROOT, 'build-host/test-scratch');
  mkdirSync(base, { recursive: true });
  const dir = mkdtempSync(path.join(base, 'transport-services-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

function capture() {
  const out = { text: '' };
  return [out, (line) => { out.text += line + '\n'; }];
}

function jsonResponse(value, status = 200) {
  return new Response(JSON.stringify(value), { status });
}

function fakeFetch(replies) {
  const requests = [];
  const fetch = async (url, options) => {
    requests.push({ url, options });
    const reply = replies.shift();
    if (reply instanceof Error) throw reply;
    return reply instanceof Response ? reply : jsonResponse(reply);
  };
  return { fetch, requests };
}

const ARGS = ['--latitude', '48.8', '--longitude', '2.2'];
const departures = (visits = 1, extra = {}) => ({ Siri: { ServiceDelivery: { StopMonitoringDelivery: [
  { Status: true, MonitoredStopVisit: Array.from({ length: visits }, () => ({})), ...extra }] } } });

test('platform mapping rejects ambiguous ids', () => {
  const result = nearbyStops({ places_nearby: [
    { embedded_type: 'stop_point', stop_point: { id: 'stop_point:IDFM:123', name: 'École' } },
    { embedded_type: 'stop_point', stop_point: { id: 'stop_point:IDFM:123' } },
    { embedded_type: 'stop_point', stop_point: { id: 'stop_point:IDFM:monomodalStopPlace:456' } },
    { embedded_type: 'stop_area', stop_area: { id: 'stop_area:IDFM:789' } },
    'not a place',
    { embedded_type: 'stop_point', id: 'stop_point:IDFM:77', name: 'Fallback' },
    { embedded_type: 'stop_point', stop_point: { id: 42 } },
  ] });
  assert.equal(result.length, 2);
  assert.deepEqual(result[0], { id: 'stop_point:IDFM:123', monitoring_ref: 'STIF:StopPoint:Q:123:', name: 'École', lines: [] });
  assert.deepEqual(result[1], { id: 'stop_point:IDFM:77', monitoring_ref: 'STIF:StopPoint:Q:77:', name: 'Fallback', lines: [] });
  assert.deepEqual(nearbyStops({}), []);
});

test('provider error is not mistaken for empty service', () => {
  assert.deepEqual(siriSummary({ Siri: { ServiceDelivery: { StopMonitoringDelivery: [
    { Status: false, ErrorCondition: {} }, { MonitoredStopVisit: [{}] }] } } }),
  { delivery_count: 2, visits: 1, provider_errors: 1 });
  assert.deepEqual(siriSummary({ siri: { ServiceDelivery: { StopMonitoringDelivery:
    { ErrorCondition: { reason: 'x' }, MonitoredStopVisit: [{}, {}] } } } }),
  { delivery_count: 1, visits: 2, provider_errors: 1 });
  assert.deepEqual(siriSummary({}), { delivery_count: 0, visits: 0, provider_errors: 0 });
});

test('key loading parses in-memory configuration from the project .env', () => {
  const contents = '# comment\nOTHER=value\nexport IDFM_PRIM_API_KEY="test-only-placeholder"\n';
  assert.equal(parseKey(contents), 'test-only-placeholder');
  const reads = [];
  assert.equal(loadKey('/project', (file, encoding) => { reads.push([file, encoding]); return contents; }), 'test-only-placeholder');
  assert.deepEqual(reads, [[path.join('/project', '.env'), 'utf8']]);
});

test('key loading rejects missing, empty, duplicate and whitespace values', () => {
  for (const contents of ['', 'IDFM_PRIM_API_KEY=', 'IDFM_PRIM_API_KEY=one\nIDFM_PRIM_API_KEY=two',
    'IDFM_PRIM_API_KEY=contains whitespace']) {
    assert.throws(() => parseKey(contents), /Expected one non-empty IDFM_PRIM_API_KEY without whitespace\./, contents);
  }
});

test('scrub drops credential fields and redacts the key everywhere', () => {
  assert.deepEqual(scrub({ ApiKey: 'x', Token: 'y', authorization: 'z', api_key: 'w', nested: [`a${SECRET}b${SECRET}`, 3, null, true] }, SECRET),
    { nested: ['a[REDACTED]b[REDACTED]', 3, null, true] });
});

test('successful capture is filtered, bounded and redacted', async (t) => {
  const root = scratch(t);
  const nearby = { places_nearby: [{ embedded_type: 'stop_point', stop_point: {
    id: 'stop_point:IDFM:123', lines: [{ id: 'line:IDFM:C00123' }] } }], apikey: SECRET };
  const traffic = { line_reports: [{ line: { id: 'line:IDFM:C00123' } }], disruptions: [], diagnostic: SECRET };
  const { fetch, requests } = fakeFetch([nearby, departures(), traffic]);
  const [out, print] = capture();
  assert.equal(await main(ARGS, { root, fetch, print, loadKey: () => SECRET }), 0);
  assert.ok(!out.text.includes(SECRET));
  assert.ok(!existsSync(path.join(root, '.env')));
  const folder = path.join(root, 'build-host/transport-preflight');
  assert.deepEqual(readdirSync(folder).sort(), ['departures-1.json', 'nearby.json', 'report.json', 'traffic-compact.json']);
  for (const name of readdirSync(folder)) {
    assert.ok(!readFileSync(path.join(folder, name), 'utf8').includes(SECRET), name);
    assert.equal(statSync(path.join(folder, name)).mode & 0o777, 0o600, name);
  }
  assert.equal(requests.length, 3);
  assert.ok(requests[0].url.startsWith('https://prim.iledefrance-mobilites.fr/marketplace/v2/navitia/coord/2.200000;48.800000/places_nearby?'));
  assert.ok(requests[0].url.includes('type%5B%5D=stop_point&count=8&distance=2000&depth=2'));
  assert.ok(requests[0].url.includes('disable_geojson=true'));
  assert.ok(requests[0].url.includes('disable_disruption=true'));
  assert.ok(requests[1].url.includes('STIF%3AStopPoint%3AQ%3A123%3A'));
  assert.ok(requests[2].url.includes('line%3AIDFM%3AC00123'));
  assert.ok(requests[2].url.includes('depth=0'));
  for (const { options } of requests) {
    assert.equal(options.headers.apikey, SECRET);
    assert.equal(options.headers['Accept-Encoding'], 'identity');
    assert.equal(options.redirect, 'manual');
    assert.ok(options.signal instanceof AbortSignal);
  }
  const report = JSON.parse(readFileSync(path.join(folder, 'report.json'), 'utf8'));
  assert.deepEqual(report, { checks: [
    { service: 'nearby', http: 200, bytes: JSON.stringify(nearby).length, json: true },
    { service: 'departures-1', http: 200, bytes: JSON.stringify(departures()).length, json: true,
      delivery_count: 1, visits: 1, provider_errors: 0 },
    { service: 'traffic-compact', http: 200, bytes: JSON.stringify(traffic).length, json: true }],
  nearby_mappable_platforms: 1, traffic_uses_nearby_line: true, traffic_line_matches_request: true,
  traffic_report_count: 1, disruption_count: 0 });
  assert.match(out.text, /^nearby: HTTP 200, \d+ bytes, JSON saved\.\nNearby platforms with documented SIRI identifiers: 1\n/);
  assert.match(out.text, /Departures 1: 1 visits; 0 provider errors\.\n/);
  assert.match(out.text, /Diagnostic capture complete: build-host\/transport-preflight\/report\.json\n/);
});

test('without a mapped platform the reference stop and fallback line are checked; exit 2', async (t) => {
  const root = scratch(t);
  const { fetch, requests } = fakeFetch([{ places_nearby: [] }, departures(0),
    { line_reports: [{ line: { id: 'line:IDFM:C99999' } }], disruptions: [{}] }]);
  const [out, print] = capture();
  assert.equal(await main(ARGS, { root, fetch, print, loadKey: () => SECRET }), 2);
  assert.ok(requests[1].url.includes('MonitoringRef=STIF%3AStopPoint%3AQ%3A463158%3A'));
  assert.ok(requests[2].url.includes('lines/line%3AIDFM%3AC01727/line_reports'));
  const report = JSON.parse(readFileSync(path.join(root, 'build-host/transport-preflight/report.json'), 'utf8'));
  assert.equal(report.checks[1].service, 'departures-reference');
  assert.equal(report.checks[1].visits, 0);
  assert.equal(report.traffic_uses_nearby_line, false);
  assert.equal(report.traffic_line_matches_request, false);
  assert.equal(report.disruption_count, 1);
  assert.match(out.text, /Nearby platforms with documented SIRI identifiers: 0/);
});

test('HTTP errors, redirects, oversize, bad JSON and network errors never print secrets', async (t) => {
  const root = scratch(t);
  const huge = new Response(new ReadableStream({
    start(controller) { controller.enqueue(new Uint8Array(LIMIT)); controller.enqueue(new Uint8Array(10)); controller.close(); },
  }), { status: 200 });
  const stops = { places_nearby: [1, 2, 3].map((n) => ({ embedded_type: 'stop_point', stop_point: { id: `stop_point:IDFM:${n}` } })) };
  const failure = new TypeError(`fetch failed for ${SECRET}`);
  const { fetch, requests } = fakeFetch([stops, huge, new Response('[1]'), failure]);
  const [out, print] = capture();
  assert.equal(await main(ARGS, { root, fetch, print, loadKey: () => SECRET }), 2);
  assert.equal(requests.length, 4, 'two departures at most, then traffic');
  assert.match(out.text, /departures-1: HTTP 200, exceeds 4 MiB; stopped safely\./);
  assert.match(out.text, /traffic-compact: TypeError; no secret or response contents printed\./);
  assert.ok(!out.text.includes(SECRET));
  const report = JSON.parse(readFileSync(path.join(root, 'build-host/transport-preflight/report.json'), 'utf8'));
  assert.deepEqual(report.checks.slice(1), [
    { service: 'departures-1', http: 200, bytes: LIMIT + 1, error: 'response_over_4MiB' },
    { service: 'departures-2', http: 200, bytes: 3, error: 'unexpected_json_shape' },
    { service: 'traffic-compact', error: 'TypeError' }]);

  const redirect = fakeFetch([new Response('', { status: 302, headers: { location: 'https://elsewhere.example/' } }),
    new Response('not json'), jsonResponse({}, 403)]);
  const [second, printSecond] = capture();
  assert.equal(await main(ARGS, { root, fetch: redirect.fetch, print: printSecond, loadKey: () => SECRET }), 2);
  assert.match(second.text, /nearby: HTTP 302\. Access\/quota\/endpoint needs checking\./);
  assert.match(second.text, /departures-reference: SyntaxError; no secret/);
  assert.match(second.text, /traffic-compact: HTTP 403\./);
});

test('a missing or invalid key stops before any request with exit 1', async (t) => {
  const root = scratch(t);
  const { fetch, requests } = fakeFetch([]);
  const [out, print] = capture();
  assert.equal(await main(ARGS, { root, fetch, print }), 1);
  assert.equal(out.text, 'Check the project .env contains exactly one valid IDFM_PRIM_API_KEY.\n');
  writeFileSync(path.join(root, '.env'), 'IDFM_PRIM_API_KEY=two words\n');
  assert.equal(await main(ARGS, { root, fetch, print }), 1);
  assert.equal(requests.length, 0);
});

test('invalid or missing arguments exit 2 without reading the key', () => {
  for (const args of [[], ['--latitude', '48.8'], ['--latitude', '91', '--longitude', '2'],
    ['--latitude', 'nan', '--longitude', '2'], ['--latitude', '48', '--longitude', '2', '--radius', '99'],
    ['--latitude', '48', '--longitude', '2', '--radius', '3001'], ['--latitude', '48', '--longitude', '2', '--radius', '2.5'],
    ['--latitude', '48', '--longitude', '-181'], ['--latitude', '', '--longitude', '2'], ['--unknown']]) {
    const result = spawnSync(process.execPath, [PROBE, ...args], { encoding: 'utf8', cwd: path.join(ROOT, 'docs') });
    assert.equal(result.status, 2, args.join(' '));
    assert.match(result.stderr, /Usage: node scripts\/check-transport-services\.mjs --latitude <deg> --longitude <deg> \[--radius <m>\]/);
    assert.equal(result.stdout, '');
  }
});

test('scrub also redacts the key when it appears in a property name', () => {
  assert.deepEqual(scrub({ [`bad-${SECRET}`]: { [SECRET]: 'v' } }, SECRET),
    { 'bad-[REDACTED]': { '[REDACTED]': 'v' } });
});
