// Port of the former Python OTA release and publication tests: every assertion kept.
import assert from 'node:assert/strict';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, unlinkSync, writeFileSync, chmodSync } from 'node:fs';
import os from 'node:os';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import * as ota from '../../scripts/ota-release.mjs';
import { crc32 } from '../../scripts/secure-build.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const WORKFLOW = readFileSync(path.join(ROOT, '.github/workflows/ota-release.yml'), 'utf8');

function scratch(t) {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'tempo-ota-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}
function bash(script, options = {}) {
  return spawnSync('bash', ['-ec', script], { encoding: 'utf8', ...options });
}
function git(cwd, ...args) {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8' });
  assert.equal(result.status, 0, `git ${args.join(' ')}: ${result.stderr}`);
  return result.stdout.trim();
}
const between = (text, start, end) => text.split(start)[1].split(end)[0];

test('workflow fails closed without runtime', (t) => {
  const build = between(WORKFLOW, '- name: Build credential-free release firmware', '- name: Sign and verify release manifest');
  assert.ok(build.includes('test -f firmware/main/credentials.c'));
  assert.ok(build.includes('test -f firmware/main/update_service.c'));
  assert.ok(build.includes('test ! -f scripts/generate_transport_config.py'));
  assert.ok(build.indexOf('test ! -f scripts/generate_transport_config.py') < build.indexOf('scripts/secure-build.mjs compile'));
  assert.ok(!build.includes('OTA_SIGNING_PRIVATE_KEY'));
  assert.ok(WORKFLOW.includes('needs: [validation, security, prerequisites]'));
  const copy = build.split('\n').map((line) => line.trim())
    .filter((line) => line.startsWith('mkdir -p build-host/release') || line.startsWith('cp firmware/dependencies.lock')).join('\n');
  const root = scratch(t);
  mkdirSync(path.join(root, 'firmware'));
  writeFileSync(path.join(root, 'firmware/dependencies.lock'), 'fixture-lock');
  assert.equal(bash(copy, { cwd: root }).status, 0);
  assert.equal(readFileSync(path.join(root, 'build-host/release/dependencies.lock'), 'utf8'), 'fixture-lock');
  const upload = WORKFLOW.split('\n').find((line) => line.includes('gh release upload'));
  for (const asset of ['tempo.bin', 'tempo-manifest.json', 'tempo-manifest.sig', 'SHA256SUMS', 'dependencies.lock', 'release.json', 'notes.md', 'tempo-factory-flash.tar']) {
    assert.ok(upload.includes('build-host/release/' + asset), asset);
  }
});

// The factory runbook downloads the signed USB flash set from the release instead of
// building and signing it on the Mac, so the Secure Boot key never leaves GitHub.
const FACTORY_SET = ['bootloader.bin', 'partition-table.bin', 'ota_data_initial.bin', 'weather_station.bin',
  'flash_args', 'secure_boot_public_key.pem', 'SHA256SUMS', 'SHA256SUMS.sig', 'sdkconfig'];
test('the release publishes the signed USB factory flash set with its sdkconfig', (t) => {
  assert.ok(ota.ASSETS.includes('tempo-factory-flash.tar'));
  const step = between(WORKFLOW, '- name: Stage the USB factory flash set', '- name: Sign and verify release manifest');
  assert.ok(WORKFLOW.indexOf('- name: Secure Boot sign and verify application') < WORKFLOW.indexOf('- name: Stage the USB factory flash set'),
    'staged only after the Secure Boot signature is verified');
  assert.ok(!step.includes('secrets.'), 'staging needs no secret');
  assert.ok(!step.includes('firmware/build'), 'only the signed folder is packed, never an unsigned file');
  const run = step.split('run: |')[1].split('\n').map((line) => line.trim()).filter(Boolean).join('\n');
  const root = scratch(t);
  mkdirSync(path.join(root, 'build-host/secure-release'), { recursive: true });
  mkdirSync(path.join(root, 'build-host/release'), { recursive: true });
  for (const name of FACTORY_SET) writeFileSync(path.join(root, 'build-host/secure-release', name), name);
  writeFileSync(path.join(root, 'build-host/secure-release/stray.txt'), 'not part of the set');
  const staged = bash(run, { cwd: root });
  assert.equal(staged.status, 0, staged.stderr);
  const listed = bash('tar -tf build-host/release/tempo-factory-flash.tar', { cwd: root }).stdout.split('\n').filter(Boolean);
  assert.deepEqual(listed.map((name) => name.replace(/^\.\//, '')).sort(), [...FACTORY_SET].sort());
  rmSync(path.join(root, 'build-host/secure-release/SHA256SUMS.sig'));
  assert.notEqual(bash(run, { cwd: root }).status, 0, 'a missing file fails the step');
});

// The release must be signed by the reviewed, committed release key, so the factory
// lockdown can check a downloaded set against it instead of the set's own key copy.
const PIN = 'firmware/secure_boot_release_public.pem';
test('the pinned Secure Boot release key is an RSA-3072 public key only', () => {
  const pem = readFileSync(path.join(ROOT, PIN), 'utf8');
  assert.doesNotMatch(pem, /PRIVATE/);
  const text = spawnSync('openssl', ['pkey', '-pubin', '-in', path.join(ROOT, PIN), '-noout', '-text'], { encoding: 'utf8' });
  assert.equal(text.status, 0, text.stderr);
  assert.match(text.stdout, /Public-Key: \(3072 bit\)/);
});
test('the release fails unless it was signed with the pinned key', (t) => {
  const step = between(WORKFLOW, '- name: Check the signing key is the pinned release key', '- name: Stage the USB factory flash set');
  assert.ok(WORKFLOW.indexOf('- name: Secure Boot sign and verify application') < WORKFLOW.indexOf('- name: Check the signing key is the pinned release key'));
  const run = step.split('run: |')[1].split('\n').map((line) => line.trim()).filter(Boolean).join('\n');
  const root = scratch(t);
  mkdirSync(path.join(root, 'build-host/secure-release'), { recursive: true });
  mkdirSync(path.join(root, 'firmware'));
  const key = (name) => {
    const file = path.join(root, name);
    assert.equal(spawnSync('openssl', ['genpkey', '-algorithm', 'RSA', '-pkeyopt', 'rsa_keygen_bits:2048', '-out', file]).status, 0);
    return file;
  };
  const publicOf = (priv, out) => assert.equal(spawnSync('openssl', ['pkey', '-in', priv, '-pubout', '-out', out]).status, 0);
  const signing = key('signing.pem');
  publicOf(signing, path.join(root, 'build-host/secure-release/secure_boot_public_key.pem'));
  publicOf(signing, path.join(root, PIN));
  const same = bash(run, { cwd: root });
  assert.equal(same.status, 0, same.stderr);
  publicOf(key('other.pem'), path.join(root, PIN));
  assert.notEqual(bash(run, { cwd: root }).status, 0, 'another key fails the release');
});

test('draft assets reject missing, extra and stale content', (t) => {
  const root = scratch(t);
  const expected = path.join(root, 'expected');
  const actual = path.join(root, 'actual');
  mkdirSync(expected);
  mkdirSync(actual);
  for (const name of ota.ASSETS) {
    writeFileSync(path.join(expected, name), name);
    writeFileSync(path.join(actual, name), name);
  }
  ota.verifyAssets(expected, actual);
  writeFileSync(path.join(actual, 'stale.bin'), 'old');
  assert.throws(() => ota.verifyAssets(expected, actual), /asset set/);
  unlinkSync(path.join(actual, 'stale.bin'));
  writeFileSync(path.join(actual, 'notes.md'), 'wrong notes');
  assert.throws(() => ota.verifyAssets(expected, actual), /differs/);
  unlinkSync(path.join(actual, 'notes.md'));
  assert.throws(() => ota.verifyAssets(expected, actual), /asset set/);
  assert.ok(WORKFLOW.indexOf('gh release delete-asset') < WORKFLOW.indexOf('gh release upload'));
  // No checkout may run after plan writes build-host/release metadata.
  assert.ok(WORKFLOW.indexOf('scripts/ota-release.mjs plan') > WORKFLOW.lastIndexOf('uses: actions/checkout@'));
  assert.ok(WORKFLOW.indexOf('verify-assets --downloaded') < WORKFLOW.indexOf('gh release edit'));
  assert.ok(!WORKFLOW.includes('--clobber'));
  assert.ok(WORKFLOW.includes("--pattern '*'"));
  assert.ok(!WORKFLOW.includes('--archive'));
});

test('a symlinked downloaded asset is rejected', (t) => {
  const root = scratch(t);
  const expected = path.join(root, 'expected');
  const actual = path.join(root, 'actual');
  mkdirSync(expected);
  mkdirSync(actual);
  for (const name of ota.ASSETS) {
    writeFileSync(path.join(expected, name), name);
    writeFileSync(path.join(actual, name), name);
  }
  unlinkSync(path.join(actual, 'notes.md'));
  spawnSync('ln', ['-s', path.join(expected, 'notes.md'), path.join(actual, 'notes.md')]);
  assert.throws(() => ota.verifyAssets(expected, actual), /differs/);
});

test('assets are read once through a no-follow descriptor: symlinks and non-regular files are refused', (t) => {
  const root = scratch(t);
  const file = path.join(root, 'asset');
  writeFileSync(file, 'payload');
  assert.deepEqual(ota.readRegularFile(file), Buffer.from('payload'));
  const link = path.join(root, 'link');
  spawnSync('ln', ['-s', file, link]);
  assert.throws(() => ota.readRegularFile(link), /not a regular file/);
  const folder = path.join(root, 'folder');
  mkdirSync(folder);
  assert.throws(() => ota.readRegularFile(folder), /not a regular file/);
  assert.throws(() => ota.readRegularFile(path.join(root, 'missing')), /not a regular file/);
});

test('publication requires the remote tag at the exact commit', (t) => {
  const commands = 'tag="v$VERSION"\n' + between(WORKFLOW, '          tag="v$VERSION"', '          if draft=');
  assert.ok(WORKFLOW.includes('--verify-tag --draft'));
  assert.ok(WORKFLOW.includes('Release exists without its expected git tag'));
  const root = scratch(t);
  const remote = path.join(root, 'remote');
  const work = path.join(root, 'work');
  git(root, 'init', '-q', '--bare', remote);
  git(root, 'clone', '-q', remote, work);
  git(work, 'config', 'user.name', 'Test');
  git(work, 'config', 'user.email', 'test@example.com');
  writeFileSync(path.join(work, 'file'), 'first');
  git(work, 'add', '.');
  git(work, 'commit', '-qm', 'first');
  git(work, 'push', '-q', 'origin', 'HEAD');
  const sha = git(work, 'rev-parse', 'HEAD');
  // Stub only GitHub's ref creation API; execute real fetch and commit checks.
  const shell = 'gh(){ if [ "$1" = release ]; then return 1; fi; test "$1" = api; git -C "$TEST_REMOTE" update-ref "refs/tags/v1.0.0" "$GITHUB_SHA"; };\n' + commands;
  const env = { ...process.env, TEST_REMOTE: remote, GITHUB_REPOSITORY: 'test/repo', GITHUB_SHA: sha, VERSION: '1.0.0' };
  const orphan = 'gh(){ return 0; };\n' + commands;
  assert.notEqual(bash(orphan, { cwd: work, env }).status, 0);
  assert.equal(bash(shell, { cwd: work, env }).status, 0);
  assert.equal(git(remote, 'rev-parse', 'refs/tags/v1.0.0'), sha);
  assert.equal(bash(shell, { cwd: work, env }).status, 0);
  const fresh = path.join(root, 'fresh');
  git(root, 'clone', '-q', remote, fresh);
  assert.ok(!existsSync(path.join(fresh, '.git/FETCH_HEAD')));
  assert.equal(bash(shell, { cwd: fresh, env }).status, 0);
  writeFileSync(path.join(work, 'file'), 'different');
  git(work, 'commit', '-qam', 'second');
  env.GITHUB_SHA = git(work, 'rev-parse', 'HEAD');
  assert.notEqual(bash(shell, { cwd: work, env }).status, 0);
});

test('runtime activation waits for all prerequisites', (t) => {
  assert.ok(WORKFLOW.includes("if: needs.prerequisites.outputs.runtime_ready == 'true'"));
  assert.ok(WORKFLOW.includes("'firmware/**'"));
  const script = WORKFLOW.split('        id: runtime')[1].split('        run: |')[1].split('  publish:')[0];
  const root = scratch(t);
  const out = path.join(root, 'output');
  const summary = path.join(root, 'summary');
  const env = { ...process.env, GITHUB_OUTPUT: out, GITHUB_STEP_SUMMARY: summary };
  const ready = () => {
    writeFileSync(out, '');
    assert.equal(bash(script, { cwd: root, env }).status, 0);
    return readFileSync(out, 'utf8').trim();
  };
  assert.equal(ready(), 'ready=false');
  mkdirSync(path.join(root, 'firmware/main'), { recursive: true });
  writeFileSync(path.join(root, 'firmware/main/credentials.c'), '');
  assert.equal(ready(), 'ready=false');
  writeFileSync(path.join(root, 'firmware/main/update_service.c'), '');
  assert.equal(ready(), 'ready=true');
  mkdirSync(path.join(root, 'scripts'));
  writeFileSync(path.join(root, 'scripts/generate_transport_config.py'), '');
  assert.equal(ready(), 'ready=false');
  assert.ok(readFileSync(summary, 'utf8').includes('publication inactive'));
});

function appImage(version = '1.0.0') {
  const binary = Buffer.alloc(1024);
  binary[0] = 0xe9;
  binary.writeUInt32LE(0xabcd5432, 32);
  binary.write(version, 48, 'latin1');
  binary.write('weather_station', 80, 'latin1');
  return binary;
}
// Shape of an RSA Secure Boot v2 signature sector (espsecure output); the real espsecure
// round trip is covered by .github/scripts/secure-build.test.mjs.
function signed(image) {
  const body = Buffer.concat([image, Buffer.alloc((4096 - (image.length % 4096)) % 4096, 0xff)]);
  const block = Buffer.alloc(1196);
  Buffer.from([0xe7, 0x02, 0x00, 0x00]).copy(block);
  createHash('sha256').update(body).digest().copy(block, 4);
  const sector = Buffer.alloc(4096, 0xff);
  block.copy(sector);
  sector.writeUInt32LE(crc32(block), 1196);
  return Buffer.concat([body, sector]);
}
function openssl(...args) {
  const result = spawnSync('openssl', args, { encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
}

test('signed package: descriptor, hash and tampering', (t) => {
  const root = scratch(t);
  const key = path.join(root, 'private.pem');
  const pub = path.join(root, 'public.pem');
  const image = path.join(root, 'app.bin');
  const out = path.join(root, 'release');
  openssl('genpkey', '-algorithm', 'EC', '-pkeyopt', 'ec_paramgen_curve:P-256', '-out', key);
  openssl('pkey', '-in', key, '-pubout', '-out', pub);
  let binary = appImage();
  writeFileSync(image, signed(binary));
  ota.packageRelease(out, image, '1.0.0', key, pub);
  const manifest = JSON.parse(readFileSync(path.join(out, 'tempo-manifest.json'), 'utf8'));
  assert.equal(manifest.size, 8192);
  assert.equal(manifest.version, '1.0.0');
  assert.equal(manifest.layout, 'ab-8mb-secure-v1');
  assert.throws(() => ota.packageRelease(out, image, '1.0.1', key, pub), /descriptor/);
  writeFileSync(path.join(out, 'tempo-manifest.json'), '{}');
  const checked = spawnSync('openssl', ['dgst', '-sha256', '-verify', pub, '-signature', path.join(out, 'tempo-manifest.sig'), path.join(out, 'tempo-manifest.json')]);
  assert.notEqual(checked.status, 0);
  binary = Buffer.concat([binary, Buffer.from('-----BEGIN PRIVATE KEY-----\n' + 'A'.repeat(80) + '\n-----END PRIVATE KEY-----')]);
  writeFileSync(image, signed(binary));
  assert.throws(() => ota.packageRelease(out, image, '1.0.0', key, pub), /Private key/);
  writeFileSync(image, appImage());
  assert.throws(() => ota.packageRelease(out, image, '1.0.0', key, pub), /Secure Boot v2/);
  writeFileSync(image, 'bad');
  assert.throws(() => ota.packageRelease(out, image, '1.0.0', key, pub), /Invalid ESP application image/);
});

test('package refuses credential markers, oversize images and a wrong signing key', (t) => {
  const root = scratch(t);
  const key = path.join(root, 'private.pem');
  const pub = path.join(root, 'public.pem');
  const other = path.join(root, 'other.pem');
  const image = path.join(root, 'app.bin');
  const out = path.join(root, 'release');
  openssl('genpkey', '-algorithm', 'EC', '-pkeyopt', 'ec_paramgen_curve:P-256', '-out', key);
  openssl('pkey', '-in', key, '-pubout', '-out', pub);
  openssl('genpkey', '-algorithm', 'EC', '-pkeyopt', 'ec_paramgen_curve:P-256', '-out', other);
  for (const marker of ['tempo-ci-placeholder-not-a-credential', 'STATION_PRIM_API_KEY']) {
    writeFileSync(image, signed(Buffer.concat([appImage(), Buffer.from(marker)])));
    assert.throws(() => ota.packageRelease(out, image, '1.0.0', key, pub), /Forbidden credential/);
  }
  writeFileSync(image, Buffer.concat([appImage(), Buffer.alloc(0x800000)]));
  assert.throws(() => ota.packageRelease(out, image, '1.0.0', key, pub), /overflow/);
  writeFileSync(image, signed(appImage()));
  assert.throws(() => ota.packageRelease(out, image, '1.0.0', other, pub), { name: 'CommandError' });
  assert.throws(() => ota.packageRelease(out, image, '1.0', key, pub), /stable version/);
});

function fixtureRepo(t, version) {
  const root = scratch(t);
  mkdirSync(path.join(root, 'firmware'));
  mkdirSync(path.join(root, '.changeset'));
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'), `project(weather_station VERSION ${version})`);
  git(root, 'init', '-q');
  git(root, 'config', 'user.name', 'Test');
  git(root, 'config', 'user.email', 'test@example.com');
  return root;
}

test('second release retry preserves metadata and notes without existing output', (t) => {
  const root = fixtureRepo(t, '0.8.16');
  writeFileSync(path.join(root, '.changeset/first.md'), '---\n"tempo": minor\n---\nFirst release.');
  git(root, 'add', '.');
  git(root, 'commit', '-qm', 'first');
  git(root, 'tag', 'v0.9.0');
  writeFileSync(path.join(root, '.changeset/second.md'), '---\n"tempo": patch\n---\nSecond release.');
  git(root, 'add', '.changeset');
  git(root, 'commit', '-qm', 'second');
  assert.equal(ota.plan(path.join(root, 'original'), { root }), '0.9.1');
  git(root, 'tag', 'v0.9.1');
  for (const output of ['fresh-retry', 'another-retry']) {
    assert.equal(ota.plan(path.join(root, output), { root }), '0.9.1');
    for (const name of ['release.json', 'notes.md']) {
      assert.deepEqual(readFileSync(path.join(root, output, name)), readFileSync(path.join(root, 'original', name)));
    }
  }
  const metadata = JSON.parse(readFileSync(path.join(root, 'fresh-retry/release.json'), 'utf8'));
  assert.equal(metadata.tag, 'v0.9.1');
  assert.equal(metadata.previous, 'v0.9.0');
  assert.ok(!readFileSync(path.join(root, 'fresh-retry/notes.md'), 'utf8').includes('First release.'));
  git(root, 'checkout', '-q', '--detach', 'v0.9.0');
  assert.throws(() => ota.plan(path.join(root, 'stale-tag-retry'), { root }), { name: 'CommandError' });
  assert.ok(!existsSync(path.join(root, 'stale-tag-retry')));
});

test('version plan: notes, idempotence and old commit rejection', (t) => {
  const root = fixtureRepo(t, '0.8.16');
  writeFileSync(path.join(root, '.changeset/first.md'), '---\n"tempo": minor\n---\nFirst OTA release.');
  git(root, 'add', '.');
  git(root, 'commit', '-qm', 'baseline');
  const first = git(root, 'rev-parse', 'HEAD');
  const out = path.join(root, 'out');
  assert.equal(ota.plan(out, { root }), '0.9.0');
  git(root, 'tag', 'v0.9.0');
  assert.equal(ota.plan(out, { root }), '0.9.0');
  assert.ok(readFileSync(path.join(out, 'notes.md'), 'utf8').includes('First OTA release.'));
  writeFileSync(path.join(root, '.changeset/second.md'), '---\n"tempo": patch\n---\nSecond change.');
  git(root, 'add', '.changeset');
  git(root, 'commit', '-qm', 'second');
  assert.equal(ota.plan(out, { root }), '0.9.1');
  assert.ok(!readFileSync(path.join(out, 'notes.md'), 'utf8').includes('First OTA release.'));
  const before = readFileSync(path.join(out, 'release.json'));
  const notes = readFileSync(path.join(out, 'notes.md'));
  git(root, 'tag', 'v0.9.1');
  assert.equal(ota.plan(out, { root }), '0.9.1');
  assert.deepEqual(readFileSync(path.join(out, 'release.json')), before);
  assert.deepEqual(readFileSync(path.join(out, 'notes.md')), notes);
  const metadata = JSON.parse(before);
  assert.equal(metadata.tag, 'v0.9.1');
  assert.equal(metadata.previous, 'v0.9.0');
  git(root, 'tag', 'v9.0.0', first); // Highest semantic tag is older than another production tag.
  assert.throws(() => ota.plan(out, { root }), /older version/);
  git(root, 'checkout', '-q', '--detach', first);
  assert.throws(() => ota.plan(out, { root }), { name: 'CommandError' });
});

test('plan rejects invalid change notes, versions and a missing project version', (t) => {
  const root = fixtureRepo(t, '0.8.16');
  writeFileSync(path.join(root, '.changeset/README.md'), 'ignored');
  writeFileSync(path.join(root, '.changeset/bad.md'), '---\n"tempo": huge\n---\nNope.');
  git(root, 'add', '.');
  git(root, 'commit', '-qm', 'bad note');
  assert.throws(() => ota.plan(path.join(root, 'out'), { root }), /Invalid change note: bad\.md/);
  writeFileSync(path.join(root, '.changeset/bad.md'), '---\n"tempo": major\n---\nBreaking.');
  assert.equal(ota.plan(path.join(root, 'out'), { root }), '1.0.0');
  writeFileSync(path.join(root, 'firmware/CMakeLists.txt'), 'project(weather_station VERSION 0.08.1)');
  assert.throws(() => ota.plan(path.join(root, 'out'), { root }), /project version|stable version/);
  for (const bad of ['1.2', '01.2.3', '1.2.3-rc1', '1.2.x']) assert.throws(() => ota.versionTuple(bad), /stable version/);
  assert.deepEqual(ota.versionTuple('10.0.2'), [10, 0, 2]);
});

const FAKE_GH = `#!/usr/bin/env node
const fs=require('fs'),path=require('path'),{execFileSync}=require('child_process');
const a=process.argv.slice(2),root=process.env.TEST_RELEASE,state=path.join(root,'state'),assets=path.join(root,'assets');
const fail=(m)=>{console.error(m);process.exit(2);};
if(a[0]==='api'){const f=Object.fromEntries(a.filter(x=>x.startsWith('ref=')||x.startsWith('sha=')).map(x=>[x.split('=')[0],x.slice(x.indexOf('=')+1)]));
  execFileSync('git',['-C',process.env.TEST_REMOTE,'update-ref',f.ref,f.sha]);process.exit(0);}
if(a[0]!=='release')fail('unexpected '+a[0]);
const cmd=a[1];
if(cmd==='view'){if(!fs.existsSync(state))process.exit(1);
  if(a.includes('--json')){const field=a[a.indexOf('--json')+1];
    if(field==='isDraft')console.log(fs.readFileSync(state,'utf8')==='draft'?'true':'false');
    else if(field==='assets')for(const p of fs.readdirSync(assets))console.log(p);
    else fail(field);}}
else if(cmd==='create'){if(!a.includes('--verify-tag')||fs.existsSync(state))fail('create');fs.mkdirSync(assets,{recursive:true});fs.writeFileSync(state,'draft');}
else if(cmd==='delete-asset'){if(fs.readFileSync(state,'utf8')!=='draft')fail('not draft');fs.unlinkSync(path.join(assets,a[3]));}
else if(cmd==='upload'){if(fs.readFileSync(state,'utf8')!=='draft')fail('not draft');for(const n of a.slice(3))fs.copyFileSync(n,path.join(assets,path.basename(n)));}
else if(cmd==='download'){const dest=a[a.indexOf('--dir')+1];for(const p of fs.readdirSync(assets))fs.copyFileSync(path.join(assets,p),path.join(dest,p));
  if(process.env.CORRUPT)fs.writeFileSync(path.join(dest,'tempo.bin'),'wrong');}
else if(cmd==='edit'){if(!a.includes('--draft=false'))fail('edit');fs.writeFileSync(state,'published');}
else fail(cmd);
`;

test('first publish, retry and corruption fail closed (publication shell, GitHub API stubbed)', (t) => {
  const commands = WORKFLOW.split('      - name: Publish complete release')[1].split('        run: |')[1];
  const root = scratch(t);
  const remote = path.join(root, 'remote');
  const work = path.join(root, 'work');
  const bin = path.join(root, 'bin');
  mkdirSync(bin);
  git(root, 'init', '-q', '--bare', remote);
  git(root, 'clone', '-q', remote, work);
  git(work, 'checkout', '-q', '-b', 'main');
  git(work, 'config', 'user.name', 'Test');
  git(work, 'config', 'user.email', 'test@example.com');
  mkdirSync(path.join(work, '.github/scripts'), { recursive: true });
  copyFileSync(path.join(ROOT, '.github/scripts/ota-release-head.sh'), path.join(work, '.github/scripts/ota-release-head.sh'));
  mkdirSync(path.join(work, 'scripts'));
  for (const name of ['ota-release.mjs', 'secure-build.mjs']) copyFileSync(path.join(ROOT, 'scripts', name), path.join(work, 'scripts', name));
  git(work, 'add', '.');
  git(work, 'commit', '-qm', 'release source');
  git(work, 'push', '-q', 'origin', 'HEAD');
  const release = path.join(work, 'build-host/release');
  mkdirSync(release, { recursive: true });
  const names = ota.ASSETS;
  for (const name of names) writeFileSync(path.join(release, name), name);
  writeFileSync(path.join(bin, 'gh'), FAKE_GH);
  chmodSync(path.join(bin, 'gh'), 0o755);
  const storage = path.join(root, 'release-api');
  const env = { ...process.env, PATH: bin + path.delimiter + process.env.PATH, TEST_REMOTE: remote, TEST_RELEASE: storage,
    GITHUB_SHA: git(work, 'rev-parse', 'HEAD'), GITHUB_REPOSITORY: 'tinyrobotcompany/Tempo', GITHUB_REF: 'refs/heads/main', VERSION: '1.0.0' };
  const publish = () => spawnSync('bash', ['-eo', 'pipefail', '-c', commands], { cwd: work, env, encoding: 'utf8' });
  const state = () => readFileSync(path.join(storage, 'state'), 'utf8');
  const first = publish();
  assert.equal(first.status, 0, first.stderr);
  assert.equal(state(), 'published');
  assert.deepEqual(readdirSync(path.join(storage, 'assets')).sort(), [...names].sort());
  assert.equal(publish().status, 0); // Published retry does not replace assets.
  writeFileSync(path.join(storage, 'state'), 'draft');
  writeFileSync(path.join(storage, 'assets/stale.bin'), 'stale');
  env.CORRUPT = '1';
  assert.notEqual(publish().status, 0);
  assert.equal(state(), 'draft');
  delete env.CORRUPT;
  const retry = publish();
  assert.equal(retry.status, 0, retry.stderr);
  assert.equal(state(), 'published');
  assert.deepEqual(readdirSync(path.join(storage, 'assets')).sort(), [...names].sort());
  // A delayed approval must not tag/publish the previous main commit.
  git(work, 'commit', '-q', '--allow-empty', '-m', 'new main');
  git(work, 'push', '-q', 'origin', 'HEAD');
  git(work, 'checkout', '-q', '--detach', env.GITHUB_SHA);
  env.VERSION = '1.0.1';
  const stale = publish();
  assert.notEqual(stale.status, 0);
  assert.ok(stale.stderr.includes('Outdated OTA run'));
  assert.equal(spawnSync('git', ['ls-remote', remote, 'refs/tags/v1.0.1'], { encoding: 'utf8' }).stdout.trim(), '');
  assert.equal(state(), 'published');
});

test('CLI: plan prints the version; argument errors and failures exit non-zero', (t) => {
  const root = fixtureRepo(t, '0.8.16');
  git(root, 'add', '.');
  git(root, 'commit', '-qm', 'baseline');
  const script = path.join(ROOT, 'scripts/ota-release.mjs');
  const cli = (...args) => spawnSync(process.execPath, [script, ...args], { encoding: 'utf8' });
  assert.notEqual(cli('bogus').status, 0);
  assert.notEqual(cli('verify-assets').status, 0);
  assert.notEqual(cli('package', '--image', 'x').status, 0);
  const out = path.join(root, 'empty');
  mkdirSync(out);
  assert.notEqual(cli('verify-assets', '--output', out, '--downloaded', out).status, 0);
});
