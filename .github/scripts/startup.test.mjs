// Guard the adapter's task-notification contract at application startup.
//
// The DOUBLE_FULL rotated flush waits on the current task's notification, but
// VSYNC wakes the adapter task. main must never render synchronously, nor gate
// backlight restoration on frame completion. Host LVGL's immediate flush stub
// cannot reproduce this FreeRTOS/ISR mismatch.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const read = name => readFileSync(path.join(ROOT, name), 'utf8');

/** Python str.index: the position of a substring, failing when it is absent. */
function indexOf(text, part, from = 0) {
  const position = text.indexOf(part, from);
  assert.notEqual(position, -1, `missing: ${part}`);
  return position;
}

/** Python str.split(separator, 1)[1]: the text after the first separator, failing when absent. */
const after = (text, separator) => text.slice(indexOf(text, separator) + separator.length);

test('real trial health policy', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'tempo-trial-health-'));
  try {
    const binary = path.join(directory, 'trial-health');
    const compiled = spawnSync('cc', ['-std=c11', '-Wall', '-Wextra', '-Werror', `-I${path.join(ROOT, 'firmware/main')}`,
      path.join(ROOT, 'tests/test_trial_health.c'), '-o', binary], { encoding: 'utf8' });
    assert.equal(compiled.status, 0, compiled.stderr);
    const result = spawnSync(binary, { encoding: 'utf8' });
    assert.equal(result.status, 0, result.stdout + result.stderr);
  } finally { rmSync(directory, { recursive: true, force: true }); }
});

test('main uses the local trial policy without a phone gate', () => {
  const source = read('firmware/main/main.c');
  const call = /station_trial_health\(([\s\S]*?)\);/.exec(source)[1];
  assert.ok(!call.includes('phone_err'));
  assert.ok(!call.includes('enrollment_err'));
  assert.ok(call.includes('update_err==ESP_OK'));
  assert.ok(call.includes('station_update_validate_trial'));
  assert.ok(source.includes('if (trial == STATION_TRIAL_ROLLBACK)'));
  assert.ok(source.includes('esp_ota_mark_app_invalid_rollback_and_reboot()'));
  const ui = read('firmware/components/station_ui/station_ui.c');
  assert.ok(ui.includes('lv_timer_create(tick,100,NULL)'));
  assert.ok(after(ui, 'static void tick(').includes('atomic_fetch_add(&heartbeat,1)'));
});

test('main defers rendering and restores the backlight', () => {
  const source = read('firmware/main/main.c').replace(/\/\*[\s\S]*?\*\/|\/\/[^\n]*/g, '');
  const startup = after(source, 'void app_main(void)');
  assert.doesNotMatch(startup, /\b(?:lv_refr_now|lv_timer_handler)\s*\(/);
  const create = indexOf(startup, 'station_ui_start(');
  const unlock = indexOf(startup, 'bsp_display_unlock()', create);
  assert.ok(create < unlock);
  // app_main must never override the UI's policy/tracked brightness.
  assert.ok(!startup.includes('bsp_display_brightness_set('));
  assert.ok(!startup.includes('bsp_display_backlight_on('));
  assert.ok(startup.slice(unlock).includes('UI stopped responding'));
  const init = after(read('firmware/components/station_ui/station_ui.c'), 'void station_ui_start(');
  assert.ok(indexOf(init, 'show_view(VIEW_CLOCK)') < indexOf(init, 'update_power()'));
  assert.ok(indexOf(init, 'update_power()') < indexOf(init, 'lv_timer_create('));
});
