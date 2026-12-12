#!/usr/bin/env node
// Reject stale or modified HTTP server code before firmware/TLS validation.
// Runs with plain `node`; it does not need the ESP-IDF Python environment.
import { createHash } from 'node:crypto';
import { readFileSync, realpathSync } from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const COMMIT = '051e4c4eb20346e043cdd47bc388fde75ff8af63';
export const PARSER = 'components/esp_http_server/src/httpd_parse.c';
export const PARSER_SHA256 = '2121bc06c00656fd2ad85b1a8a7eb3fe5d6010ccf3756b57d5520c3b8286df3e';

const gitHead = (sdk) => execFileSync('git', ['-C', sdk, 'rev-parse', 'HEAD'], { encoding: 'utf8' });

export function checkSdk(sdk, { revParse = gitHead } = {}) {
  if (revParse(sdk).trim() !== COMMIT) {
    throw new Error('Use the pinned ESP-IDF 6.1.1 checkout; the previous 6.1 parser is affected by Content-Length truncation');
  }
  const digest = createHash('sha256').update(readFileSync(path.join(sdk, PARSER))).digest('hex');
  if (digest !== PARSER_SHA256) throw new Error('HTTP parser differs from the verified upstream security fix');
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const sdk = process.argv[2];
  try {
    if (!sdk) throw new Error('Usage: node scripts/check-idf-security.mjs <IDF_PATH>');
    checkSdk(sdk);
    console.log('PASS: fixed ESP-IDF 6.1.1 commit and HTTP parser verified');
  } catch (error) {
    console.error(`FAIL: ${error.message}`);
    process.exitCode = 1;
  }
}
