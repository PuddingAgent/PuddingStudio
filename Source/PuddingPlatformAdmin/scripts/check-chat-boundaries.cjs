// tsc -b enforces the composite file lists. Also guard declaration files,
// external packages and imports that reach past a referenced public entry.
const fs = require('node:fs');
const path = require('node:path');
const ts = require('typescript');

const admin = path.resolve(__dirname, '..');
const chat = path.join(admin, 'src/pages/chat');
const config = (name) => path.join(admin, 'tsconfig.chat.' + name + '.json');
const layers = [
  ['rules', null, null],
  ['runtime', 'rules', 'rules/index.ts'],
  ['view', 'runtime', 'surface/useChatSessionRuntime.ts'],
];

for (const [name, lower, entry] of layers) {
  const file = config(name);
  const { config: json, error } = ts.readConfigFile(file, ts.sys.readFile);
  if (error) throw new Error(error.messageText);
  const project = ts.parseJsonConfigFileContent(json, ts.sys, admin, {}, file);
  const refs = project.projectReferences ?? [];
  if (
    refs.length !== Number(Boolean(lower)) ||
    (lower && path.resolve(refs[0].path) !== config(lower)) ||
    !project.options.composite ||
    project.options.paths ||
    json.extends
  ) {
    throw new Error('Unexpected chat project configuration: ' + name);
  }
  const allowed = new Set(project.fileNames.map((f) => path.resolve(f)));
  if (entry) allowed.add(path.join(chat, entry));
  for (const source of project.fileNames) {
    const info = ts.preProcessFile(fs.readFileSync(source, 'utf8'), true, true);
    if (
      info.referencedFiles.length ||
      info.typeReferenceDirectives.length ||
      info.libReferenceDirectives.length
    ) {
      throw new Error('Ambient reference in ' + source);
    }
    for (const { fileName: specifier } of info.importedFiles) {
      if (name !== 'rules' && specifier === 'react') continue;
      if (
        name === 'view' &&
        specifier === './' + path.parse(source).name + '.less' &&
        fs.existsSync(path.resolve(path.dirname(source), specifier))
      )
        continue;
      const { resolvedModule } = ts.resolveModuleName(
        specifier,
        source,
        project.options,
        ts.sys,
      );
      if (
        !resolvedModule ||
        !allowed.has(path.resolve(resolvedModule.resolvedFileName))
      ) {
        throw new Error('Illegal chat import in ' + source + ' → ' + specifier);
      }
    }
  }
}
