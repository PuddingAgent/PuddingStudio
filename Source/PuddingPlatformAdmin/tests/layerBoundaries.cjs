const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { inspect, check } = require('../scripts/check-layer-boundaries.cjs');

function fixture(t, files) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'pudding004-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  fs.copyFileSync(
    path.join(__dirname, '../tsconfig.json'),
    path.join(root, 'tsconfig.json'),
  );
  for (const [file, source] of Object.entries(files)) {
    const location = path.join(root, 'src', file);
    fs.mkdirSync(path.dirname(location), { recursive: true });
    fs.writeFileSync(location, source);
  }
  return inspect(root);
}

test('F3 → F2 → F1 → F0, same-page and test imports are allowed', (t) => {
  const { snapshot, files } = fixture(t, {
    'contracts/task.ts': 'export type Task = string;',
    'services/http/get.ts': "export type {Task} from '../../contracts/task';",
    'services/tasks.ts': "export type {Task} from './http/get';",
    'components/Task/index.tsx': "import type {Task} from '@/services/tasks';",
    'pages/board/index.tsx': "import '@/components/Task'; import './helper';",
    'pages/board/helper.ts': "// import '@/pages/other';",
    'services/tasks.test.ts': "import '@/pages/board';",
    '.umi/index.ts': "import './index';",
  });
  assert.equal(files, 7);
  assert.deepEqual(snapshot.violations, []);
  assert.equal(snapshot.scc, 0);
});

test('type imports, re-exports, lazy loads, require and cross-page imports are checked', (t) => {
  const { snapshot } = fixture(t, {
    'contracts/task.ts':
      "import type {FC} from 'react'; export * from '@/services/tasks';",
    'services/http/get.ts': "require('../../hooks/useTask');",
    'services/tasks.ts':
      "type T = import('@/pages/board').Task; import type {View} from '../components/Task';",
    'hooks/useTask.ts': "import('@/pages/board');",
    'stores/task.ts': "export * from '../pages/board';",
    'components/Task.tsx': "import '@/pages/board';",
    'pages/board/index.tsx': "import '../other';",
    'pages/other.ts': '',
  });
  assert.deepEqual(snapshot.violations, [
    'components/Task.tsx -> pages/board/index.tsx',
    'contracts/task.ts -> react',
    'contracts/task.ts -> services/tasks.ts',
    'hooks/useTask.ts -> pages/board/index.tsx',
    'pages/board/index.tsx -> pages/other.ts',
    'services/http/get.ts -> hooks/useTask.ts',
    'services/tasks.ts -> components/Task.tsx',
    'services/tasks.ts -> pages/board/index.tsx',
    'stores/task.ts -> pages/board/index.tsx',
  ]);
});

test('SCCs include self loops, type-only cycles and lazy cycles but not one-way neighbours', (t) => {
  const { groups } = fixture(t, {
    'a.ts': "export * from './b';",
    'b.ts': "import type {A} from './a'; import './c';",
    'c.ts': "import('./d');",
    'd.ts': "require('./c');",
    'e.ts': "import './e';",
    'f.ts': "import './a';",
  });
  assert.deepEqual(groups, [['a.ts', 'b.ts'], ['c.ts', 'd.ts'], ['e.ts']]);
});

test('even --tighten rejects swapped cycles, new reverse imports and API growth', (t) => {
  const { snapshot } = fixture(t, {
    'services/platform/api.ts': "import './api';",
    'components/panel.ts': "import '@/pages/card';",
    'pages/card.ts': '',
  });
  assert.deepEqual(check(snapshot, snapshot), []);
  for (const change of [
    { cyclicEdges: ['services/new.ts -> services/new.ts'] },
    { violations: ['services/new.ts -> pages/card.ts'] },
    { scc: 2 },
    { apiLines: 2 },
  ]) {
    assert.ok(check({ ...snapshot, ...change }, snapshot, true).length);
  }
  const clean = { apiLines: 0, scc: 0, cyclicEdges: [], violations: [] };
  assert.match(check(clean, snapshot)[0], /--tighten/);
  assert.deepEqual(check(clean, snapshot, true), []);
  assert.ok(check(snapshot, clean).length);
});

test('the API entry only re-exports domains, even within the line budget', (t) => {
  const api = 'services/platform/api.ts';
  const line = "export * from '../domains/teams';";
  const { snapshot: baseline } = fixture(t, { [api]: `${line}\r\n` });
  assert.equal(baseline.apiLines, 1);
  assert.deepEqual(baseline.violations, []);
  for (const added of [
    'export function newApi() {}',
    'const helper = () => 42;',
    "export * from './other';",
    "export type * from '../domains/agents';",
    "export * from '../domains/../platform/other';",
  ]) {
    const { snapshot } = fixture(t, { [api]: `${line} ${added}` });
    assert.equal(snapshot.apiLines, baseline.apiLines);
    assert.match(check(snapshot, baseline, true)[0], /only export/);
  }
  const { snapshot } = fixture(t, { [api]: `${line}\n\n` });
  assert.deepEqual(check(snapshot, baseline, true), ['apiLines: 2 > 1']);
});
