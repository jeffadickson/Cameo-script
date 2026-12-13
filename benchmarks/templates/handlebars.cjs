// Pass the path to a standalone Handlebars distribution or use the local package.
const h = require(process.argv[2] || 'handlebars');
const model = { rows: Array.from({length:512}, (_, i) => 'reg_' + i) };
const expected = model.rows.map(row => row + '=0;\n').join('');
const render = h.compile('{{#each rows}}{{this}}=0;\n{{/each}}', {noEscape:true});
const times = [];
for (let sample = -2; sample < 9; sample++) {
  const start = process.hrtime.bigint();
  for (let i = 0; i < 20; i++)
    if (render(model) !== expected) throw Error('output mismatch');
  if (sample >= 0) times.push(Number(process.hrtime.bigint() - start) / 20000);
}
times.sort((a,b) => a-b);
console.log(h.VERSION, times[4], times[0], times[8]);
