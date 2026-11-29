import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { renderCities } from '../../scripts/generate-cities.mjs';
import { availableTimezones, posixRule, renderTimezones, timezoneRules } from '../../scripts/generate-timezones.mjs';

test('cities come from zone.tab rows, sorted, with decimal coordinates', () => {
  const zoneTab = '# comment\n\nGB\t+513030-0000731\tEurope/London\nFR\t+4852+00220\tEurope/Paris\tcomment\n'
    + 'US\t+404251-0740023\tAmerica/New_York\nAQ\t-0000+00000\tAntarctica/Zero\n';
  assert.equal(renderCities(zoneTab), `/* IANA tzdb zone.tab, public domain; bundled from macOS zoneinfo.
 * Representative time-zone cities, not a street-level location database. */
const station_city_t station_cities[] = {
    {"London / GB", "Europe/London", "51.508333,-0.125278"},
    {"New York / US", "America/New_York", "40.714167,-74.006389"},
    {"Paris / FR", "Europe/Paris", "48.866667,2.333333"},
    {"Zero / AQ", "Antarctica/Zero", "-0.000000,0.000000"},
};
const unsigned station_city_count=sizeof(station_cities)/sizeof(station_cities[0]);
`);
});

test('malformed zone.tab rows fail instead of producing a partial table', () => {
  for (const row of ['GB\t+5130\n', 'GB\t+5130-00007+1\tEurope/London\n', 'GB\t+51-00\tEurope/London\n'])
    assert.throws(() => renderCities(row), undefined, row);
});

function tzif(version, footer) {
  return Buffer.concat([Buffer.from(`TZif${version}`), Buffer.alloc(40), Buffer.from(`\n${footer}\n`)]);
}

test('POSIX rules are read from the TZif footer', () => {
  assert.equal(posixRule(tzif('2', 'CET-1CEST,M3.5.0,M10.5.0/3')), 'CET-1CEST,M3.5.0,M10.5.0/3');
  assert.equal(posixRule(Buffer.from('TZif2 header\nRULE')), 'TZif2 header');
  assert.throws(() => posixRule(Buffer.from('TZif2')));
  assert.throws(() => posixRule(tzif('2', 'café')));
});

test('available zones skip right/, posix/, posixrules and non-TZif files across roots', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-zoneinfo-'));
  try {
    const first = path.join(dir, 'first');
    const second = path.join(dir, 'second');
    const write = (file, data) => { mkdirSync(path.dirname(file), { recursive: true }); writeFileSync(file, data); };
    write(path.join(first, 'Europe/Paris'), tzif('2', 'CET-1CEST'));
    write(path.join(first, 'UTC'), tzif('2', 'UTC0'));
    write(path.join(first, 'right/UTC'), tzif('2', 'UTC0'));
    write(path.join(first, 'posix/UTC'), tzif('2', 'UTC0'));
    write(path.join(first, 'Etc/posix/Deep'), tzif('2', 'X0'));
    write(path.join(first, 'posixrules'), tzif('2', 'EST5EDT'));
    write(path.join(first, 'zone.tab'), 'not a zone');
    write(path.join(second, 'Asia/Tokyo'), tzif('3', 'JST-9'));
    write(path.join(second, 'Old/Zone'), tzif('', 'OLD0'));
    write(path.join(second, 'Long/Zone'), tzif('4', 'A'.repeat(96)));
    write(path.join(second, 'Empty/Zone'), tzif('2', ''));
    symlinkSync(path.join(first, 'Europe/Paris'), path.join(second, 'Alias'));
    const roots = [first, path.join(dir, 'missing'), second];
    assert.deepEqual([...availableTimezones(roots)].sort(),
      ['Alias', 'Asia/Tokyo', 'Empty/Zone', 'Etc/posix/Deep', 'Europe/Paris', 'Long/Zone', 'Old/Zone', 'UTC']);
    assert.deepEqual([...timezoneRules(roots)], [['Alias', 'CET-1CEST'], ['Asia/Tokyo', 'JST-9'],
      ['Etc/posix/Deep', 'X0'], ['Europe/Paris', 'CET-1CEST'], ['UTC', 'UTC0']]);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('the timezone table is rendered as the checked-in C lookup', () => {
  assert.equal(renderTimezones(new Map([['Europe/Paris', 'CET-1CEST'], ['Q', 'say "hi"\\']])), `/* Generated from installed IANA TZif footers; see scripts/generate-timezones.mjs. */
#include "station_core.h"
#include <string.h>
const char *station_timezone_rule(const char *name) {
    static const struct { const char *name, *rule; } zones[] = {
        {"Europe/Paris", "CET-1CEST"},
        {"Q", "say \\"hi\\"\\\\"},
    };
    if (!name) return NULL;
    for (unsigned i=0; i<sizeof(zones)/sizeof(zones[0]); ++i)
        if (strcmp(name,zones[i].name)==0) return zones[i].rule;
    return NULL;
}
`);
});

test('checked-in generated sources keep the layout the generators produce', () => {
  const read = name => readFileSync(new URL(`../../firmware/components/station_core/${name}`, import.meta.url), 'utf8');
  const timezones = read('timezones.c');
  // The header comment line is refreshed on the next deliberate regeneration, not edited by hand.
  const [, ...empty] = renderTimezones(new Map()).split('\n');
  const [, ...checkedIn] = timezones.split('\n');
  assert.deepEqual(checkedIn.slice(0, 4), empty.slice(0, 4));
  assert.deepEqual(checkedIn.slice(-7), empty.slice(-7));
  assert.match(timezones, /^ {8}\{"Europe\/Paris", "CET-1CEST,M3\.5\.0,M10\.5\.0\/3"\},$/m);
  const cities = read('cities.inc');
  assert.ok(cities.startsWith(renderCities('').split('{\n')[0]), 'cities.inc header');
  assert.ok(cities.endsWith(renderCities('').split('{\n')[1]), 'cities.inc footer');
});
