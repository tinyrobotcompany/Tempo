#!/usr/bin/env node
// Check every shipped JS module appears exactly once in Node's coverage report and clears 80%.
import { readdirSync, readFileSync, realpathSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const FLOOR = 80;
const escapeRegExp = text => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

export function check(report, names) {
  const failures = [...names].sort().filter(name => {
    const pattern = new RegExp(`\\b${escapeRegExp(name)}\\s*\\|\\s*(\\d+(?:\\.\\d+)?)\\s*\\|`, 'g');
    const matches = [...report.matchAll(pattern)];
    return matches.length !== 1 || Number(matches[0][1]) < FLOOR;
  });
  if (failures.length) {
    throw new Error(`Missing or below 80% browser line coverage: ${failures.join(', ')}`);
  }
}

export function checkBrowserCoverage({ root = path.resolve(import.meta.dirname, '..'), log = console.log } = {}) {
  const web = path.join(root, 'firmware/main/web');
  const names = new Set(readdirSync(web).filter(name => name.endsWith('.js')));
  check(readFileSync(path.join(root, 'build-host/coverage/browser.txt'), 'utf8'), names);
  log('All shipped browser modules meet the 80% executable-line coverage floor.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  try {
    checkBrowserCoverage();
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
