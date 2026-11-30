// Refresh representative IANA time-zone cities from the local public-domain zone.tab.
// Usage: node scripts/generate-cities.mjs (writes firmware/components/station_core/cities.inc)
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { compareCodePoints, jsonString, readText, splitLines } from './text-compat.mjs';

const ZONE_TAB = '/usr/share/zoneinfo/zone.tab';
const OUTPUT = fileURLToPath(new URL('../firmware/components/station_core/cities.inc', import.meta.url));
const HEADER = '/* IANA tzdb zone.tab, public domain; bundled from macOS zoneinfo.\n'
  + ' * Representative time-zone cities, not a street-level location database. */\n'
  + 'const station_city_t station_cities[] = {\n';
const FOOTER = '};\nconst unsigned station_city_count=sizeof(station_cities)/sizeof(station_cities[0]);\n';

function integer(digits) {
  if (!/^[0-9]+$/.test(digits)) throw new Error(`Invalid ISO 6709 component: '${digits}'`);
  return Number(digits);
}

/** ISO 6709 ±DDMM[SS] or ±DDDMM[SS] to signed decimal degrees. */
function degrees(value) {
  const sign = value[0] === '-' ? -1 : 1;
  const digits = value.slice(1);
  const degreeDigits = digits.length > 5 ? digits.length - 4 : digits.length - 2;
  const seconds = digits.slice(degreeDigits + 2);
  return sign * (integer(digits.slice(0, degreeDigits)) + integer(digits.slice(degreeDigits, degreeDigits + 2)) / 60
    + (seconds ? integer(seconds) / 3600 : 0));
}

const sixDecimals = value => (Object.is(value, -0) ? '-' : '') + value.toFixed(6);

function city(line) {
  const [country, coordinates, zone] = line.split('\t');
  const components = coordinates?.match(/[+-][0-9]+/g) ?? [];
  if (zone === undefined || components.length !== 2) throw new Error(`Malformed zone.tab row: ${line}`);
  const [latitude, longitude] = components.map(degrees);
  // ASCII font coverage; the country helps distinguish names.
  const name = `${zone.split('/').at(-1).replaceAll('_', ' ')} · ${country}`.replaceAll(' · ', ' / ');
  return [name, zone, `${sixDecimals(latitude)},${sixDecimals(longitude)}`];
}

function compareRows(left, right) {
  for (let index = 0; index < left.length; index += 1) {
    const difference = compareCodePoints(left[index], right[index]);
    if (difference !== 0) return difference;
  }
  return 0;
}

export function renderCities(zoneTab) {
  const rows = splitLines(zoneTab).filter(line => line && !line.startsWith('#')).map(city).sort(compareRows);
  return HEADER + rows.map(row => `    {${row.map(jsonString).join(', ')}},\n`).join('') + FOOTER;
}

if (import.meta.url === pathToFileURL(process.argv[1]).href)
  writeFileSync(OUTPUT, renderCities(readText(readFileSync(ZONE_TAB))));
