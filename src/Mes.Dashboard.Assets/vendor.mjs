import { copyFileSync, mkdirSync, readdirSync } from 'node:fs';

const output = 'dist/vendor';
mkdirSync(output, { recursive: true });
for (const [name, files] of Object.entries({
  echarts: ['echarts.min.js'],
  gridstack: ['gridstack-all.js', 'gridstack.min.css'],
  zrender: [],
  tslib: []
})) {
  const root = `node_modules/${name}`;
  for (const file of files) copyFileSync(`${root}/dist/${file}`, `${output}/${file}`);
  const notices = readdirSync(root).filter(f => /^(licen[sc]e|notice|copyright)(\.|$)/i.test(f));
  if (!notices.length) throw Error(`Missing license for ${name}`);
  for (const file of notices) copyFileSync(`${root}/${file}`, `${output}/${name}-${file}.txt`);
}
