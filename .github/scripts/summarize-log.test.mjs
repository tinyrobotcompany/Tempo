import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { formatSummary, summarize } from '../../scripts/summarize-log.mjs';

const SCRIPT = fileURLToPath(new URL('../../scripts/summarize-log.mjs', import.meta.url));

test('reset, failure and latency are summarized without sensitive lines', () => {
  const text = `App version: 0.8.16
station: Reset reason: 3
station: UI stopped responding; restart
network_time: Wi-Fi disconnected: reason=201
station: Display health: heartbeat=20, submitted_frames=20, uptime=60 s
station: Internal memory: free=123, largest=100, minimum=90
weather: Fetch complete: HTTP 503, 0 bytes, FAIL, reason=http, elapsed=12000 ms, generation=4
transport: Departures HTTP 200, 400 bytes, complete=1, oversized=0, elapsed=30 ms
password=SECRET token=PRIVATE http://192.168.1.2 latitude=48.7
`;
  const data = summarize(text);
  assert.equal(data.ui_watchdog_restarts, 1);
  assert.equal(data.weather_requests[0].elapsed_ms, 12000n);
  assert.equal(data.transport_requests[0].complete, true);
  assert.equal(data.last_internal_memory.minimum, 90n);
  for (const secret of ['SECRET', 'PRIVATE', '192.168', '48.7']) assert.doesNotMatch(formatSummary(data), new RegExp(secret.replace('.', '\\.')));
});

test('an empty capture does not claim health', () => {
  const data = summarize('');
  assert.equal(data.last_display_health, null);
  assert.match(data.limitations, /do not prove health/);
});

test('every reported field follows the original JSON layout', () => {
  const text = '\x1b[0;32mApp version:  1.2.3\x1b[0m\nApp version: 0.9.0\nApp version: 1.2.3\n'
    + 'Reset reason: 12\nReset reason: 3\nReset reason: 12\n'
    + 'Wi-Fi disconnected: reason=8\nWi-Fi scan: starting\nWi-Fi scan: received 4 access points\n'
    + 'Time synchronised\nGuru Meditation Error\nassert failed: x\n'
    + 'Display health: heartbeat=1, submitted_frames=2, uptime=3 s\nDisplay health: heartbeat=4, submitted_frames=5, uptime=6 s\n'
    + 'transport: x HTTP 200, 007 bytes, complete=0, oversized=1, elapsed=99999999999999999999 ms\n';
  assert.equal(formatSummary(summarize(text)), `{
  "versions": [
    "0.9.0",
    "1.2.3"
  ],
  "reset_reasons_numeric": {
    "12": 2,
    "3": 1
  },
  "ui_watchdog_restarts": 0,
  "panic_markers": 2,
  "wifi_disconnect_reasons": {
    "8": 1
  },
  "wifi_scan_starts": 1,
  "wifi_scans_completed": 1,
  "time_syncs": 1,
  "last_display_health": {
    "heartbeat": 4,
    "submitted_frames": 5,
    "uptime_seconds": 6
  },
  "last_internal_memory": null,
  "weather_requests": [],
  "transport_requests": [
    {
      "http": 200,
      "bytes": 7,
      "complete": false,
      "oversized": true,
      "elapsed_ms": 99999999999999999999
    }
  ],
  "limitations": "Only observed log events are reported. Missing events do not prove health. Keep the private original capture for backtrace decoding."
}`);
});

test('Unicode decimal digits and whitespace are read as before', () => {
  const data = summarize('App version:\u3000١.٢.٣\nReset reason: ٣\nweather: Fetch complete: HTTP ٢٠٠, 𝟗 bytes, reason=ok, elapsed=5 ms\n');
  assert.deepEqual(data.versions, ['١.٢.٣']);
  assert.deepEqual([...data.reset_reasons_numeric], [['٣', 1]]);
  assert.deepEqual(data.weather_requests, [{ http: 200n, bytes: 9n, reason: 'ok', elapsed_ms: 5n }]);
  assert.match(formatSummary(data), /"\\u0661\.\\u0662\.\\u0663"/);
});

test('command prints the summary of a capture and rejects bad arguments', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-log-summary-'));
  try {
    const capture = path.join(dir, 'capture.log');
    writeFileSync(capture, Buffer.from('Time synchronised\n\xff\n', 'latin1'));
    const result = spawnSync(process.execPath, [SCRIPT, capture], { encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(JSON.parse(result.stdout).time_syncs, 1);
    assert.equal(spawnSync(process.execPath, [SCRIPT], { encoding: 'utf8' }).status, 2);
    assert.equal(spawnSync(process.execPath, [SCRIPT, capture, 'extra'], { encoding: 'utf8' }).status, 2);
    assert.equal(spawnSync(process.execPath, [SCRIPT, '--unknown', capture], { encoding: 'utf8' }).status, 2);
    assert.notEqual(spawnSync(process.execPath, [SCRIPT, path.join(dir, 'missing.log')], { encoding: 'utf8' }).status, 0);
    const help = spawnSync(process.execPath, [SCRIPT, '--help'], { encoding: 'utf8' });
    assert.equal(help.status, 0);
    assert.match(help.stdout, /usage: summarize-log/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
