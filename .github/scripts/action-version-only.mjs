// Conservatively recognize existing workflow action SHA updates using only the standard library.
// Usage: node action-version-only.mjs <base> <head>; exits 0 only for pin-only workflow changes.
import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

// Character classes match the original Python 3 str regex semantics, so the
// comparison treats Unicode text exactly as before: \s, \w and \d are Unicode-aware.
const SPACE = '\\t\\n\\v\\f\\r\\x1c-\\x1f \\x85\\xa0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000';
const S = `[${SPACE}]`;
const WORD = '[\\p{L}\\p{N}_';
const LINE_BREAK = '\\n\\r\\v\\f\\x1c-\\x1e\\x85\\u2028\\u2029';

const ACTION = new RegExp(
  `^([ ]*-[ ]+uses:[ ]+)(${WORD}.-]+/${WORD}.-]+(?:/${WORD}.-]+)*)@`
  + `[a-f0-9]{40}([ ]*(?:#[ ]*v\\p{Nd}+(?:\\.\\p{Nd}+)*(?:[-+]${WORD}.-]+)?)?[ ]*)$`, 'u');
const BLOCK = new RegExp(`:${S}*[|>][\\p{Nd}+-]*${S}*(?:#[^\\n]*)?$`, 'u');
const QUOTED_VALUE = new RegExp(`(?:^${S}*-${S}+|:${S}*)(['"])([^\\n]*)$`, 'u');
const LINES = new RegExp(`[^${LINE_BREAK}]*(?:\\r\\n|[${LINE_BREAK}])|[^${LINE_BREAK}]+$`, 'gu');
const LEADING_SPACE = new RegExp(`^${S}+`, 'u');
const BLANK = new RegExp(`^${S}*$`, 'u');
const WORKFLOW_FILE = /^\.github\/workflows\/[^/]+\.ya?ml$/;

function withoutTrailingNewlines(line) {
  return line.replace(/\n+$/, '');
}

/** Ignore only pinned refs/version annotations, never text inside block scalars. */
export function normalized(text) {
  const lines = [];
  let blockIndent = null;
  for (const line of text.match(LINES) ?? []) {
    const indent = line.length - line.replace(/^ +/, '').length;
    if (blockIndent !== null) {
      if (BLANK.test(line) || indent > blockIndent) {
        lines.push(line);
        continue;
      }
      blockIndent = null;
    }
    const content = withoutTrailingNewlines(line);
    if (BLOCK.test(content)) {
      // A sequence key starts after '- ', so its scalar content is deeper.
      blockIndent = indent + (line.replace(LEADING_SPACE, '').startsWith('- ') ? 2 : 0);
    }
    const quoted = QUOTED_VALUE.exec(content);
    // Multiline quoted YAML needs full parsing; require a note instead.
    if (quoted && !quoted[2].includes(quoted[1])) return null;
    const action = ACTION.exec(content);
    lines.push(action ? `${action[1]}${action[2]}@PIN\n` : line);
  }
  return lines.join('');
}

const utf8 = new TextDecoder('utf-8', { fatal: true });

function git(...args) {
  return utf8.decode(execFileSync('git', args, { stdio: ['ignore', 'pipe', 'inherit'] }));
}

export function actionVersionsOnly(base, head) {
  const mergeBase = git('merge-base', base, head).trim();
  // Added/deleted/renamed files, symlinks and mode changes need normal review notes.
  if (git('diff', '--summary', mergeBase, head)) return false;
  const names = git('diff', '--name-only', '-z', mergeBase, head).split('\0').slice(0, -1);
  if (names.length === 0) return false;
  return names.every(name => {
    if (!WORKFLOW_FILE.test(name)) return false;
    const original = normalized(git('show', `${mergeBase}:${name}`));
    return original !== null && original === normalized(git('show', `${head}:${name}`));
  });
}

function main(args) {
  if (args.length !== 2) throw new Error('Usage: action-version-only.mjs <base> <head>');
  process.exitCode = actionVersionsOnly(...args) ? 0 : 1;
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main(process.argv.slice(2));
