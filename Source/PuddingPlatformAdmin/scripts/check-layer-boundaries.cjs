// PUDDING004: include type edges, re-exports and lazy imports in the same graph.
const fs = require('node:fs');
const path = require('node:path');
const ts = require('typescript');

const admin = path.resolve(__dirname, '..');

function imports(source) {
  const names = new Set();
  function visit(node) {
    let spec;
    if (ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) {
      spec = node.moduleSpecifier;
    } else if (ts.isExternalModuleReference(node)) {
      spec = node.expression;
    } else if (ts.isImportTypeNode(node)) {
      spec = node.argument.literal;
    } else if (
      ts.isCallExpression(node) &&
      (node.expression.kind === ts.SyntaxKind.ImportKeyword ||
        (ts.isIdentifier(node.expression) &&
          node.expression.text === 'require'))
    ) {
      spec = node.arguments[0];
    }
    if (spec && ts.isStringLiteralLike(spec)) names.add(spec.text);
    ts.forEachChild(node, visit);
  }
  visit(source);
  return names;
}

// F0 contracts & transport, F1 APIs, F2 shared UI/state, F3 pages & app wiring.
// The event recorder has no UI dependencies and is used below the API boundary.
function layer(file) {
  if (
    /^(contracts|services\/http|taskPresentation)\//.test(file) ||
    file === 'utils/perfEventRuntime.ts'
  )
    return 0;
  if (file.startsWith('services/')) return 1;
  if (/^(components|hooks|stores|layouts|utils)\//.test(file)) return 2;
  return 3;
}

function forbidden(from, to) {
  if (layer(from) < layer(to)) return true;
  return (
    from.startsWith('pages/') &&
    to.startsWith('pages/') &&
    from.split('/')[1] !== to.split('/')[1]
  );
}

function scan(root) {
  const src = path.join(root, 'src');
  const { config, error } = ts.readConfigFile(
    path.join(root, 'tsconfig.json'),
    ts.sys.readFile,
  );
  if (error) throw new Error(error.messageText);
  const { options, errors } = ts.convertCompilerOptionsFromJson(
    config.compilerOptions,
    root,
  );
  if (errors.length) throw new Error(errors[0].messageText);
  const canonical = ts.createGetCanonicalFileName(
    ts.sys.useCaseSensitiveFileNames,
  );
  const cache = ts.createModuleResolutionCache(root, canonical, options);
  const relative = (file) => path.relative(src, file).split(path.sep).join('/');
  const files = ts.sys.readDirectory(
    src,
    ['.ts', '.tsx'],
    ['**/.umi*', '**/node_modules'],
    ['**/*'],
  );
  const paths = new Map(
    files.map((file) => [canonical(relative(file)), relative(file)]),
  );
  const graph = new Map(
    Array.from(paths.values(), (file) => [file, new Set()]),
  );
  const violations = new Set();
  let apiLines = 0;
  for (const file of files) {
    const from = relative(file);
    // Integration tests may load pages as fixtures. Still check them for cycles.
    const test = /\.(test|spec)\.tsx?$/.test(from);
    const source = ts.createSourceFile(
      file,
      fs.readFileSync(file, 'utf8'),
      ts.ScriptTarget.Latest,
    );
    if (from === 'services/platform/api.ts') {
      // A final newline terminates a line. Count additional blank lines as debt.
      apiLines = source.text
        ? source.text.replace(/\r?\n$/, '').split(/\r\n?|\n/).length
        : 0;
      if (
        source.statements.some(
          (node) =>
            !ts.isExportDeclaration(node) ||
            node.isTypeOnly ||
            node.exportClause ||
            !node.moduleSpecifier ||
            !ts.isStringLiteral(node.moduleSpecifier) ||
            !/^\.\.\/domains\/[\w-]+$/.test(node.moduleSpecifier.text),
        )
      ) {
        violations.add(`${from}: only export * from domain modules is allowed`);
      }
    }
    for (const name of imports(source)) {
      if (
        !test &&
        layer(from) === 0 &&
        /^(react(-dom)?|antd|antd-style|@ant-design)(\/|$)/.test(name)
      ) {
        violations.add(`${from} -> ${name}`);
      }
      const { resolvedModule } = ts.resolveModuleName(
        name,
        file,
        options,
        ts.sys,
        cache,
      );
      const to =
        resolvedModule &&
        paths.get(canonical(relative(resolvedModule.resolvedFileName)));
      if (to) graph.get(from).add(to);
      // Catch even an unresolved reverse import before the build or tsc runs.
      const target =
        to ??
        (name.startsWith('.')
          ? relative(path.resolve(path.dirname(file), name))
          : name.replace(/^(?:@|src)\//, ''));
      if (
        !test &&
        (to || /^(?:\.|@\/|src\/)/.test(name)) &&
        !target.startsWith('../') &&
        forbidden(from, target)
      ) {
        violations.add(`${from} -> ${target}`);
      }
    }
  }
  return { graph, apiLines, violations: [...violations].sort() };
}

// Tarjan's algorithm. Keep the members of each SCC, not just a total.
function cycles(graph) {
  const index = new Map();
  const low = new Map();
  const active = new Set();
  const stack = [];
  const result = [];
  function visit(file) {
    index.set(file, index.size);
    low.set(file, index.get(file));
    stack.push(file);
    active.add(file);
    for (const target of graph.get(file)) {
      if (!index.has(target)) {
        visit(target);
        low.set(file, Math.min(low.get(file), low.get(target)));
      } else if (active.has(target)) {
        low.set(file, Math.min(low.get(file), index.get(target)));
      }
    }
    if (low.get(file) !== index.get(file)) return;
    const members = [];
    while (active.has(file)) {
      const member = stack.pop();
      active.delete(member);
      members.push(member);
    }
    if (members.length > 1 || graph.get(file).has(file))
      result.push(members.sort());
  }
  for (const file of graph.keys()) if (!index.has(file)) visit(file);
  return result.sort();
}

function inspect(root) {
  const { graph, apiLines, violations } = scan(root);
  const groups = cycles(graph);
  const cyclicEdges = [];
  for (const group of groups) {
    const members = new Set(group);
    for (const from of group) {
      for (const to of graph.get(from)) {
        if (members.has(to)) cyclicEdges.push(`${from} -> ${to}`);
      }
    }
  }
  const snapshot = {
    apiLines,
    scc: groups.length,
    cyclicEdges: cyclicEdges.sort(),
    violations,
  };
  return { files: graph.size, groups, snapshot };
}

function check(current, baseline, tighten = false) {
  const problems = [];
  for (const key of ['scc', 'apiLines']) {
    if (current[key] > baseline[key])
      problems.push(`${key}: ${current[key]} > ${baseline[key]}`);
  }
  for (const key of ['violations', 'cyclicEdges']) {
    const allowed = new Set(baseline[key]);
    for (const edge of current[key]) {
      if (!allowed.has(edge)) problems.push(`${key}: ${edge}`);
    }
  }
  if (
    !problems.length &&
    !tighten &&
    JSON.stringify(current) !== JSON.stringify(baseline)
  ) {
    problems.push(
      'Debt reduced. Run pnpm run check:layers --tighten and commit the smaller baseline.',
    );
  }
  return problems;
}

module.exports = { inspect, check };
if (require.main === module) {
  const baselinePath = path.join(__dirname, 'layer-baseline.json');
  const baseline = JSON.parse(fs.readFileSync(baselinePath, 'utf8'));
  const { files, groups, snapshot } = inspect(admin);
  const tighten = process.argv.includes('--tighten');
  const problems = check(snapshot, baseline, tighten);
  const crossLayer = groups.filter(
    (group) => new Set(group.map(layer)).size > 1,
  );
  console.log(
    `PUDDING004: ${files} files, SCC=${groups.length}, cross-layer SCC=${crossLayer.length}, legacy imports=${snapshot.violations.length}, api.ts=${snapshot.apiLines}`,
  );
  for (const group of groups) console.log('  SCC:', group.join(', '));
  if (problems.length) {
    for (const problem of problems) console.error('error PUDDING004:', problem);
    process.exitCode = 1;
  } else if (tighten) {
    fs.writeFileSync(baselinePath, `${JSON.stringify(snapshot, null, 2)}\n`);
  }
}
