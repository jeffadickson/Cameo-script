// node editors/vscode/test.js [path to cameo executable]
const assert = require('assert');
const fs = require('fs');
const path = require('path');
const { spawnSync } = require('child_process');
const { utf16Column, completionItem } = require('./extension.js');

// Completing "use eng.wa" must not produce "use eng.eng.wave".
const suggestion = completionItem({
  CompletionItem: class { constructor(label, kind) { this.label = label; this.kind = kind; } },
  Range: class { constructor(...coords) { this.coords = coords; } }
}, {
  label: 'eng.wave', kind: 9,
  textEdit: { newText: 'eng.wave', range: { start: { line: 0, character: 4 }, end: { line: 0, character: 10 } } }
});
assert.deepStrictEqual(suggestion.range.coords, [0, 4, 0, 10]);
assert.strictEqual(suggestion.insertText, 'eng.wave');
assert.strictEqual(suggestion.kind, 8);
require('./cameo-diagnostics.test.js');

const cameo = process.argv[2];
if (cameo) {
  const fixture = path.join(__dirname, 'bad.cameo.fixture');
  const run = spawnSync(cameo, ['check', '--json', fixture], { encoding: 'utf8' });
  assert.ifError(run.error);
  assert.strictEqual(run.status, 1, run.stderr);
  const [error] = JSON.parse(run.stdout);
  assert.strictEqual(error.file, fixture);
  assert.strictEqual(error.code, 'CAMEOTYPE');
  assert.strictEqual(error.line, 1);
  const text = fs.readFileSync(fixture, 'utf8').split(/\r?\n/, 1)[0];
  assert.strictEqual(utf16Column(text, error.column), text.indexOf('"wrong"'));
}

// Validate manifest, language configuration, and every regex in the Cameo grammar.
const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, 'package.json'), 'utf8'));
JSON.parse(fs.readFileSync(path.join(__dirname, 'language-configuration.json'), 'utf8'));
assert.ok(manifest.contributes.grammars.some((g) => g.language === 'cameo' && g.scopeName === 'source.cameo'));
let patterns = 0;
function checkGrammar(relPath) {
  const grammar = JSON.parse(fs.readFileSync(path.join(__dirname, relPath), 'utf8'));
  let count = 0;
  (function walk(node) {
    if (Array.isArray(node)) return node.forEach(walk);
    if (node && typeof node === 'object') {
      for (const key of ['match', 'begin', 'end']) {
        if (typeof node[key] === 'string') { new RegExp(node[key].replace(/\\(\d)/g, '(?:$1)')); count++; }
      }
      Object.values(node).forEach(walk);
    }
  })(grammar);
  assert.ok(count > 20, `${relPath} had too few patterns: ${count}`);
  patterns += count;
}
for (const g of manifest.contributes.grammars) checkGrammar(g.path);
console.log(`ok: Cameo diagnostics and ${patterns} grammar patterns compile`);

// Ensure template language activation and both TextMate tag forms ship together.
const pkg = require('./package.json');
assert(pkg.activationEvents.includes('onLanguage:cameot'));
assert(pkg.contributes.languages.some(x => x.extensions.includes('.cameot')));
const grammar = require('./syntaxes/cameot.tmLanguage.json');
assert(grammar.patterns.some(x => new RegExp(x.begin).test('{{ hz }}')));
assert(grammar.patterns.some(x => new RegExp(x.begin).test('{% if enabled %}')));

const native = grammar.patterns.find(x => x.name === 'meta.expression.cameot');
assert(new RegExp(native.begin).test('{sample.hz:.3si}'));
assert(native.patterns.some(x => new RegExp(x.match).test(':.3si')));
const snippets = JSON.parse(fs.readFileSync(path.join(__dirname, 'cameot.code-snippets'), 'utf8'));
assert(snippets.Conditional.body.includes('{end}'));
