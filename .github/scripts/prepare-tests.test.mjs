import assert from 'node:assert/strict';
import { chmodSync, copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { crc32, deflateRawSync } from 'node:zlib';

import { digest, prepare, readZipEntries, requireCrc32, restore, shellQuote } from '../../scripts/prepare-tests.mjs';

const root = path.resolve(import.meta.dirname, '../..');
const script = path.join(root, 'scripts/prepare-tests.mjs');

function workspace() {
  const base = path.join(root, 'build-host');
  mkdirSync(base, { recursive: true });
  return mkdtempSync(path.join(base, 'prepare-test-'));
}

// Minimal ZIP writer for fixtures: stored (method 0) or deflated (method 8) members.
function zip(members, { deflate = false } = {}) {
  const locals = [];
  const centrals = [];
  let offset = 0;
  for (const [name, content] of members) {
    const nameBytes = Buffer.from(name, 'utf8');
    const data = Buffer.from(content);
    const body = deflate ? deflateRawSync(data) : data;
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0x0800, 6);
    local.writeUInt16LE(deflate ? 8 : 0, 8);
    local.writeUInt32LE(crc32(data), 14);
    local.writeUInt32LE(body.length, 18);
    local.writeUInt32LE(data.length, 22);
    local.writeUInt16LE(nameBytes.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    central.writeUInt16LE(20, 6);
    central.writeUInt16LE(0x0800, 8);
    central.writeUInt16LE(deflate ? 8 : 0, 10);
    central.writeUInt32LE(crc32(data), 16);
    central.writeUInt32LE(body.length, 20);
    central.writeUInt32LE(data.length, 24);
    central.writeUInt16LE(nameBytes.length, 28);
    central.writeUInt32LE(offset, 42);
    locals.push(local, nameBytes, body);
    centrals.push(central, nameBytes);
    offset += local.length + nameBytes.length + body.length;
  }
  const directory = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(members.length, 8);
  end.writeUInt16LE(members.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

function writeZip(file, members, options) {
  writeFileSync(file, zip(members, options));
  return file;
}

test('remote and local archives restore identical paths, and tampering is rejected', () => {
  const dir = workspace();
  try {
    const remote = writeZip(path.join(dir, 'remote.zip'), [['library/src/a.c', 'verified source']]);
    const local = writeZip(path.join(dir, 'local.zip'), [['src/a.c', 'verified source']], { deflate: true });
    const dep = { name: 'library', archive: true, sha256: digest(remote), local_sha256: digest(local), archive_prefix: 'library/' };
    for (const [index, archive] of [remote, local].entries()) {
      const target = path.join(dir, String(index));
      restore(dep, archive, target);
      assert.equal(readFileSync(path.join(target, 'src/a.c'), 'utf8'), 'verified source');
    }
    writeFileSync(remote, 'tampered');
    assert.throws(() => restore(dep, remote, path.join(dir, 'bad')), /Dependency checksum mismatch: library/);
    assert.equal(existsSync(path.join(dir, 'bad')), false);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('traversal is rejected before anything is extracted', () => {
  const dir = workspace();
  try {
    const archive = writeZip(path.join(dir, 'unsafe.zip'), [['library/ok.c', 'ok'], ['library/../../outside', 'bad']]);
    const dep = { name: 'library', archive: true, sha256: digest(archive), archive_prefix: 'library/' };
    assert.throws(() => restore(dep, archive, path.join(dir, 'out')), /Unsafe archive member/);
    assert.equal(existsSync(path.join(dir, 'out')), false);
    const absolute = writeZip(path.join(dir, 'absolute.zip'), [['/etc/outside', 'bad']]);
    assert.throws(() => restore({ name: 'x', archive: true, sha256: digest(absolute) }, absolute, path.join(dir, 'out')), /Unsafe archive member/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the published prefix is required for the published checksum only', () => {
  const dir = workspace();
  try {
    const archive = writeZip(path.join(dir, 'layout.zip'), [['library/a.c', 'a'], ['other/b.c', 'b']]);
    const dep = { name: 'library', archive: true, sha256: digest(archive), archive_prefix: 'library/' };
    assert.throws(() => restore(dep, archive, path.join(dir, 'out')), /Unexpected archive layout/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('directories are skipped and stale files in the target are cleared', () => {
  const dir = workspace();
  try {
    const archive = writeZip(path.join(dir, 'dirs.zip'), [['library/', ''], ['library/inc/', ''], ['library/inc/a.h', 'header']]);
    const dep = { name: 'library', archive: true, sha256: digest(archive), archive_prefix: 'library/' };
    const target = path.join(dir, 'out');
    mkdirSync(target);
    writeFileSync(path.join(target, 'stale.c'), 'old');
    restore(dep, archive, target);
    assert.equal(readFileSync(path.join(target, 'inc/a.h'), 'utf8'), 'header');
    assert.equal(existsSync(path.join(target, 'stale.c')), false);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('plain files are copied after their checksum is verified', () => {
  const dir = workspace();
  try {
    const blob = path.join(dir, 'blob');
    writeFileSync(blob, 'script');
    restore({ name: 'embed.cmake', archive: false, sha256: digest(blob) }, blob, path.join(dir, 'embed.cmake'));
    assert.equal(readFileSync(path.join(dir, 'embed.cmake'), 'utf8'), 'script');
    assert.throws(() => restore({ name: 'embed.cmake', archive: false, sha256: '0'.repeat(64) }, blob, path.join(dir, 'x')), /Dependency checksum mismatch: embed.cmake/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('corrupt, encrypted, unsupported and truncated archives fail closed', () => {
  const good = zip([['a.c', 'payload']]);
  assert.deepEqual(readZipEntries(good).map(entry => [entry.name, entry.read().toString()]), [['a.c', 'payload']]);
  assert.throws(() => readZipEntries(Buffer.from('not a zip')), /not a ZIP archive/);
  const badCrc = Buffer.from(good);
  badCrc[30 + 3] ^= 0xff; // flip a payload byte; the stored CRC no longer matches
  assert.throws(() => readZipEntries(badCrc)[0].read(), /CRC/);
  const encrypted = Buffer.from(good);
  encrypted.writeUInt16LE(0x0801, encrypted.length - 22 - 49 + 8);
  assert.throws(() => readZipEntries(encrypted), /Encrypted/);
  const method = Buffer.from(good);
  method.writeUInt16LE(12, method.length - 22 - 49 + 10);
  assert.throws(() => readZipEntries(method)[0].read(), /compression method 12/);
  const zip64 = Buffer.from(good);
  zip64.writeUInt32LE(0xffffffff, zip64.length - 22 + 16);
  assert.throws(() => readZipEntries(zip64), /ZIP64/);
  const mismatch = Buffer.from(good);
  mismatch[30] = 'b'.charCodeAt(0);
  assert.throws(() => readZipEntries(mismatch)[0].read(), /header differ/);
  const latin = Buffer.from(good);
  latin.writeUInt16LE(0, latin.length - 22 - 49 + 8);
  latin[latin.length - 22 - 3] = 0xe9;
  assert.throws(() => readZipEntries(latin), /encoding/);
});

test('shell quoting matches POSIX single-quote rules', () => {
  assert.equal(shellQuote('/safe/path-1.2_x@%+=:,'), '/safe/path-1.2_x@%+=:,');
  assert.equal(shellQuote(''), "''");
  assert.equal(shellQuote('/with space'), "'/with space'");
  assert.equal(shellQuote("it's"), "'it'\"'\"'s'");
});

function fixtureRoot(dir, dependencies) {
  const fixture = path.join(dir, 'repo');
  mkdirSync(path.join(fixture, 'tests'), { recursive: true });
  writeFileSync(path.join(fixture, 'tests/dependencies.json'), JSON.stringify(dependencies));
  return fixture;
}

test('prepare uses a verified local copy, downloads otherwise, and writes test-env.sh', () => {
  const dir = workspace();
  try {
    const home = path.join(dir, 'home');
    mkdirSync(path.join(home, 'cache'), { recursive: true });
    const lvgl = writeZip(path.join(home, 'cache/lvgl.zip'), [['lvgl/lv.c', 'lvgl']]);
    const cjsonZip = zip([['cjson/cJSON/cJSON.c', 'cjson']]);
    const dependencies = [
      { name: 'lvgl', archive: true, sha256: digest(lvgl), local: 'cache/lvgl.zip', archive_prefix: 'lvgl/', url: 'https://example.invalid/lvgl' },
      { name: 'cjson', archive: true, sha256: digest(writeZip(path.join(dir, 'c.zip'), [['cjson/cJSON/cJSON.c', 'cjson']])), local: 'missing.zip', archive_prefix: 'cjson/', url: 'https://example.invalid/cjson' },
      { name: 'embed.cmake', archive: false, sha256: digest(writeZip(path.join(dir, 'e'), [])), local: 'missing', url: 'https://example.invalid/embed' },
    ];
    const fixture = fixtureRoot(dir, dependencies);
    const downloads = [];
    const download = (url, destination) => {
      downloads.push([url, path.basename(destination)]);
      writeFileSync(destination, url.endsWith('cjson') ? cjsonZip : zip([]));
    };
    const cache = path.join(dir, 'cache with space');
    const lines = [];
    prepare({ root: fixture, env: { TEMPO_TEST_CACHE: cache }, home, download, log: line => lines.push(line) });
    assert.deepEqual(downloads, [
      ['https://example.invalid/cjson', `${dependencies[1].sha256}.partial`],
      ['https://example.invalid/embed', `${dependencies[2].sha256}.partial`],
    ]);
    assert.equal(readFileSync(path.join(cache, 'lvgl/lv.c'), 'utf8'), 'lvgl');
    assert.equal(readFileSync(path.join(cache, 'cjson/cJSON/cJSON.c'), 'utf8'), 'cjson');
    assert.equal(existsSync(path.join(cache, `${dependencies[1].sha256}.partial`)), false);
    assert.equal(readFileSync(path.join(fixture, 'build-host/test-env.sh'), 'utf8'),
      `export LVGL_SOURCE_DIR='${cache}/lvgl'\nexport CJSON_SOURCE_DIR='${cache}/cjson/cJSON'\nexport IDF_EMBED_SCRIPT='${cache}/embed.cmake'\n`);
    assert.deepEqual(lines, ['Pinned host dependencies ready.']);

    // A second run reuses the cached blobs and never downloads.
    downloads.length = 0;
    prepare({ root: fixture, env: { TEMPO_TEST_CACHE: cache }, home, download, log: () => {} });
    assert.deepEqual(downloads, []);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('a downloaded file with the wrong checksum is rejected and not cached', () => {
  const dir = workspace();
  try {
    const fixture = fixtureRoot(dir, [{ name: 'embed.cmake', archive: false, sha256: '0'.repeat(64), local: 'missing', url: 'https://example.invalid/embed' }]);
    const cache = path.join(dir, 'cache');
    assert.throws(() => prepare({ root: fixture, env: { TEMPO_TEST_CACHE: cache }, home: dir, download: (_url, destination) => writeFileSync(destination, 'evil'), log: () => {} }),
      /Downloaded dependency checksum mismatch: embed.cmake/);
    assert.equal(existsSync(path.join(cache, `${'0'.repeat(64)}.download`)), false);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the command line downloads with pinned curl options, defaults its cache and fails on errors', () => {
  const dir = workspace();
  try {
    const content = 'downloaded';
    const blob = path.join(dir, 'expected');
    writeFileSync(blob, content);
    const fixture = fixtureRoot(dir, [{ name: 'embed.cmake', archive: false, sha256: digest(blob), local: 'missing', url: 'https://example.invalid/embed' }]);
    mkdirSync(path.join(fixture, 'scripts'));
    copyFileSync(script, path.join(fixture, 'scripts/prepare-tests.mjs'));
    const bin = path.join(dir, 'bin');
    mkdirSync(bin);
    const curl = path.join(bin, 'curl');
    writeFileSync(curl, `#!/bin/sh
printf '%s\\n' "$@" > "${dir}/curl-args"
[ -n "$FAKE_CURL_FAIL" ] && exit 22
while [ "$#" -gt 1 ]; do [ "$1" = -o ] && printf '${content}' > "$2"; shift; done
`);
    chmodSync(curl, 0o755);
    const env = { ...process.env, HOME: path.join(dir, 'home'), PATH: `${bin}:${process.env.PATH}` };
    delete env.TEMPO_TEST_CACHE;
    const run = extra => spawnSync(process.execPath, [path.join(fixture, 'scripts/prepare-tests.mjs')], { cwd: dir, env: { ...env, ...extra }, encoding: 'utf8' });

    const failed = run({ FAKE_CURL_FAIL: '1' });
    assert.equal(failed.status, 1);
    assert.match(failed.stderr, /curl/);

    const ok = run({});
    assert.equal(ok.status, 0, ok.stderr);
    assert.equal(ok.stdout, 'Pinned host dependencies ready.\n');
    const cache = path.join(fixture, 'build-host/dependencies');
    assert.equal(readFileSync(path.join(cache, 'embed.cmake'), 'utf8'), content);
    assert.deepEqual(readFileSync(path.join(dir, 'curl-args'), 'utf8').trim().split('\n'), [
      '--fail', '--location', '--silent', '--show-error', '--retry', '3', '--max-time', '300',
      '--proto', '=https', '--proto-redir', '=https', 'https://example.invalid/embed',
      '-o', path.join(cache, `${digest(blob)}.partial`),
    ]);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the real dependency manifest keeps its pinned URLs and checksums', () => {
  const pins = JSON.parse(readFileSync(path.join(root, 'tests/dependencies.json'), 'utf8'))
    .map(({ name, sha256, local_sha256: local, url }) => [name, sha256, local, url]);
  assert.deepEqual(pins, [
    ['lvgl', '14ade7dabcb7857549cfe7a0533b99079fca0820ecfec5a6189c82debdfabef6', '95bd2126bdcc8ccd3407eff7c9e76687e41a8a4312bac1538b3d644b461c07fb', 'https://components-file.espressif.com/components/lvgl/lvgl/9.5.0/download/c626fb4a-df30-4428-9542-e2db06f6f97a.zip'],
    ['cjson', 'a87ffc378cefd2346eaca749a428679ef6627ace809a88cdd702c8be04356c47', '2e13f18fa612d85eeec4001dee87b246beac64cf019bc28d4c4e2e1910adc7f1', 'https://components.espressif.com/api/downloads/?object_id=6abd1ce4-76b5-434f-b3c2-e0d51f6734f3&object_type=component'],
    ['embed.cmake', '4d02efe778724fd71796613ce0ace61271eb7ed15409987c66a4e93751ebbe56', undefined, 'https://raw.githubusercontent.com/espressif/esp-idf/051e4c4eb20346e043cdd47bc388fde75ff8af63/tools/cmake/scripts/data_file_embed_asm.cmake'],
    ['httpd_parse.c', '2121bc06c00656fd2ad85b1a8a7eb3fe5d6010ccf3756b57d5520c3b8286df3e', undefined, 'https://raw.githubusercontent.com/espressif/esp-idf/051e4c4eb20346e043cdd47bc388fde75ff8af63/components/esp_http_server/src/httpd_parse.c'],
  ]);
});

test('a Node.js without zlib.crc32 (before 22.2) is refused with a clear message', () => {
  assert.equal(requireCrc32({ crc32 }), crc32);
  assert.throws(() => requireCrc32({}, 'v22.1.0'),
    { message: 'Tempo test preparation needs Node.js 22.2 or later (found v22.1.0).' });
});

test('a corrupt later member leaves the existing dependency folder untouched', () => {
  const dir = workspace();
  try {
    const bytes = zip([['a.c', 'first'], ['b.c', 'second']]);
    bytes[30 + 3 + 'first'.length + 30 + 3] ^= 0xff; // flip a byte of b.c; its CRC no longer matches
    const archive = path.join(dir, 'later.zip');
    writeFileSync(archive, bytes);
    const dep = { name: 'library', archive: true, sha256: digest(archive) };
    const target = path.join(dir, 'out');
    mkdirSync(target);
    writeFileSync(path.join(target, 'kept.c'), 'previous');
    assert.throws(() => restore(dep, archive, target), /CRC/);
    assert.equal(readFileSync(path.join(target, 'kept.c'), 'utf8'), 'previous');
    assert.equal(existsSync(path.join(target, 'a.c')), false);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
