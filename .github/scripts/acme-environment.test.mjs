// Devices trust only the public ISRG roots, so the deployed CA must be production
// Let's Encrypt, and the worker must receive the parameter rather than a literal.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = (name) => readFileSync(new URL(`../../infra/certificates/${name}`, import.meta.url), 'utf8');

test('main.bicep defaults to production Let\'s Encrypt and still allows staging', () => {
  const main = read('main.bicep');
  assert.match(main, /@allowed\(\['staging', 'production'\]\)\nparam acmeEnvironment string = 'production'\n/);
  assert.match(main, /^ {4}acmeEnvironment: acmeEnvironment$/m);
});

test('the worker takes ACME_ENVIRONMENT from the parameter', () => {
  const functions = read('functions.bicep');
  assert.equal((functions.match(/^ {2}ACME_ENVIRONMENT: acmeEnvironment$/gm) ?? []).length, 1);
  assert.doesNotMatch(functions, /ACME_ENVIRONMENT: '/);
});
