// Run the actual browser script under Node, without bundlers or third-party packages.
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const { performance } = require('node:perf_hooks');
const cli = process.argv[2];
const file = name => path.join(__dirname, 'browser.' + name);
const run = (...args) => execFileSync('dotnet', [cli, ...args], { encoding: 'utf8' });
const source = file('cameot'), schema = file('schema.json'), data = file('config.json');
const start = performance.now();
const emitted = run('template', 'emit-js', source, schema);
const build = performance.now() - start;
// Check the committed asset against fresh generation. Accommodate native Git line endings.
const normalize = x => x.replace(/\r\n/g, '\n').replaceAll('\\r\\n', '\\n');
assert.equal(normalize(fs.readFileSync(file('generated.js'), 'utf8')), normalize(emitted));
const expected = run('template', 'render', source, schema, data);
const model = JSON.parse(run('config', 'export', schema, data));
const beforeLoad = performance.now();
require(file('generated.js'));
const loaded = performance.now();
const first = CameoView.render(model);
const finished = performance.now();
assert.equal(first.replace(/\r\n/g, '\n'), expected.replace(/\r\n/g, '\n'));
for (const hz of [1, -1, 0, 2350]) {
  const line = CameoView.render({ ...model, channels: [{...model.channels[0], hz}] });
  const count = hz === 2350 ? '2,350' : String(hz);
  assert.ok(line.includes(count + (Math.abs(hz) === 1 ? ' cycle/s' : ' cycles/s')));
}
const repeat = 10000;
const steady = performance.now();
for (let i = 0; i < repeat; i++) assert.equal(CameoView.render(model), first);
const elapsed = performance.now() - steady;
assert.match(CameoView.render({ ...model, channels: [] }), /No channels/);
assert.throws(() => CameoView.render(model, { maxCharacters: first.length - 1 }), RangeError);
assert.throws(() => CameoView.render(model, { maxIterations: model.channels.length - 1 }), RangeError);
assert.throws(() => CameoView.render({ ...model, channels: null }), TypeError);
assert.throws(() => CameoView.render({ ...model, channels: [{...model.channels[0], hz: 2 ** 53}] }), TypeError);
assert.throws(() => CameoView.render({ ...model, title: undefined }), TypeError);
assert.match(CameoView.render({ ...model, title: '<b>µ</b>' }), /^<b>µ<\/b>/);
console.log('Cameo browser parity passed', JSON.stringify({
  node: process.version, chars: first.length, bytes: Buffer.byteLength(emitted),
  buildMs: build, loadMs: loaded - beforeLoad, firstMs: finished - loaded,
  repeat, steadyUs: elapsed * 1000 / repeat
}));
