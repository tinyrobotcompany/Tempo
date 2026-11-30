// Text helpers that keep the output of the former Python tools byte-for-byte identical:
// Unicode-aware \s and \d, int() of Unicode digits, and json.dumps formatting.

/** Characters Python's str.isspace() accepts, as a regex character-class body. */
export const SPACE = '\\t\\n\\v\\f\\r\\x1c-\\x1f \\x85\\xa0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000';

const DECIMAL_DIGIT = /\p{Nd}/u;

// Unicode encodes every decimal digit set as a contiguous 0-9 run, so a digit's
// value is its offset from the start of the run it belongs to.
function digitValue(character) {
  const codePoint = character.codePointAt(0);
  let start = codePoint;
  while (DECIMAL_DIGIT.test(String.fromCodePoint(start - 1))) start -= 1;
  return (codePoint - start) % 10;
}

/** Equivalent of Python int() for a string of Unicode decimal digits. */
export function decimalValue(digits) {
  return [...digits].reduce((value, character) => value * 10n + BigInt(digitValue(character)), 0n);
}

/** Equivalent of json.dumps(str) with the default ensure_ascii=True. */
export function jsonString(text) {
  return JSON.stringify(text).replace(/[\u0080-￿]/g,
    character => `\\u${character.charCodeAt(0).toString(16).padStart(4, '0')}`);
}

/** Equivalent of json.dumps(value, indent=indent) for maps, objects, arrays, strings, bigints, booleans and null. */
export function pythonJson(value, indent = 2, depth = 0) {
  const inner = ' '.repeat(indent * (depth + 1));
  const outer = ' '.repeat(indent * depth);
  const block = (open, items, close) =>
    items.length === 0 ? `${open}${close}` : `${open}\n${inner}${items.join(`,\n${inner}`)}\n${outer}${close}`;
  if (value === null) return 'null';
  if (typeof value === 'string') return jsonString(value);
  if (typeof value === 'bigint' || typeof value === 'number' || typeof value === 'boolean') return String(value);
  if (Array.isArray(value)) return block('[', value.map(item => pythonJson(item, indent, depth + 1)), ']');
  const entries = value instanceof Map ? [...value] : Object.entries(value);
  return block('{', entries.map(([key, item]) => `${jsonString(key)}: ${pythonJson(item, indent, depth + 1)}`), '}');
}

/** Python string ordering: compare by Unicode code point, not UTF-16 unit. */
export function compareCodePoints(a, b) {
  const [left, right] = [[...a], [...b]];
  for (let index = 0; index < Math.min(left.length, right.length); index += 1) {
    const difference = left[index].codePointAt(0) - right[index].codePointAt(0);
    if (difference !== 0) return difference;
  }
  return left.length - right.length;
}

/** Equivalent of Path.read_text(): UTF-8 with universal newlines; errors='replace' when lenient. */
export function readText(bytes, { lenient = false } = {}) {
  return new TextDecoder('utf-8', { fatal: !lenient, ignoreBOM: true }).decode(bytes).replace(/\r\n?/g, '\n');
}

/** Equivalent of str.splitlines() without line ends. */
export function splitLines(text) {
  const lines = text.split(/\r\n|[\n\r\v\f\x1c-\x1e\x85\u2028\u2029]/);
  if (lines.at(-1) === '') lines.pop();
  return lines;
}
