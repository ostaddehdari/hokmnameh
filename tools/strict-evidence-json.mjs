// Signed evidence has one unambiguous interpretation, including escaped keys.
export function parseUniqueEvidenceJson(source, maxDepth = 64) {
  // JSON.parse first enforces the grammar; a second bounded grammar walk checks
  // property names before the ordinary JS object can silently collapse duplicates.
  const parsed = JSON.parse(source);
  let i = 0;
  const ws = () => { while (i < source.length && /[\x20\t\r\n]/.test(source[i])) i++; };
  function string() {
    const start = i++;
    while (i < source.length) {
      const ch = source[i++];
      if (ch === '\\') { i++; continue; }
      if (ch === '"') return JSON.parse(source.slice(start, i));
    }
    throw new Error('invalid_json_shape');
  }
  function value(depth) {
    if (depth > maxDepth) throw new Error('json_depth');
    ws();
    if (source[i] === '{') {
      i++; ws(); const names = new Set();
      if (source[i] === '}') { i++; return; }
      for (;;) {
        ws(); const name = string();
        if (names.has(name)) throw new Error('duplicate_json_key');
        names.add(name);
        ws(); i++; // colon, already grammar-checked
        value(depth + 1); ws();
        if (source[i++] === '}') return;
      }
    }
    if (source[i] === '[') {
      i++; ws();
      if (source[i] === ']') { i++; return; }
      for (;;) {
        value(depth + 1); ws();
        if (source[i++] === ']') return;
      }
    }
    if (source[i] === '"') { string(); return; }
    // Number, true, false or null; grammar verified by JSON.parse.
    while (i < source.length && !/[\x20\t\r\n,\]}]/.test(source[i])) i++;
  }
  value(0); ws();
  if (i !== source.length) throw new Error('invalid_json_shape');
  return parsed;
}
