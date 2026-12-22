// Static guard for default-visible system copy. No matching on wire values, URLs,
// CSS, keys, user-authored bodies, code editors or deliberately expanded diagnostics.
const fs = require('node:fs');
const path = require('node:path');
const ts = require('typescript');
const root = path.join(__dirname, '../src');
const code = /[a-z][a-z\d]*_[a-z\d_]+|\bForbidden\b|\{\s*(?:"[^"]+"\s*:|})|\[\s*(?:["{\]]|true\b|false\b|null\b)/i;
const attribute = /^(title|label|description|message|placeholder|aria-label|alt|tooltip|help|extra|okText|cancelText|subTitle|tip|content)$/;
const raw = /^(errorCode|failureCode|reasonCode|blockerKind|blockerReason|failureReason|errorMessage|lastError|event|tool|payload|json|payloadJson|toolCallsJson|statusText|argumentsJson|progressSummary|eventType|reason|toolName|toolId|sourceKind|reasonSummary|reasonFull|summaryFull)$/;
// Chinese UI terms only. Leave API names, product names and other locales alone.
const oldTerm = /工作空间|工作场景|场景智能体|子代理|主代理|(?<![\w-])(?:Agent|Sub-?[Aa]gent|Workspace)\b/;
const hits = [];
let files = 0;
function scan(file, text = fs.readFileSync(file, 'utf8')) {
  const src = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true);
  const locale = path.relative(root, file).split(path.sep).join('/');
  const chinese = !locale.startsWith('locales/') || locale.startsWith('locales/zh-CN/');
  files++;
  function flag(n, reason) {
    const line = src.getLineAndCharacterOfPosition(n.getStart()).line + 1;
    hits.push({ file: path.relative(root, file).split(path.sep).join('/'), line, reason,
      start: n.getStart(), end: n.end, text: n.getText().trim() });
  }
  function inspect(n, toast = false) {
    if (!n) return;
    if (ts.isStringLiteralLike(n) || ts.isJsxText(n)) {
      if (chinese && oldTerm.test(n.text)) flag(n, 'terminology');
      if (code.test(n.text)) flag(n, 'literal');
    } else if (ts.isTemplateExpression(n)) {
      const text = n.head.text + n.templateSpans.map(s => '…' + s.literal.text).join('');
      if (chinese && oldTerm.test(text)) flag(n, 'terminology');
      if (code.test(text)) flag(n, 'literal');
      n.templateSpans.forEach(s => inspect(s.expression));
    } else if (ts.isCallExpression(n)) {
      if (n.expression.getText() === 'JSON.stringify') flag(n, 'json');
    } else if (ts.isConditionalExpression(n)) {
      inspect(n.whenTrue); inspect(n.whenFalse);
    } else if (ts.isParenthesizedExpression(n) || ts.isAsExpression(n) || ts.isNonNullExpression(n)) {
      inspect(n.expression);
    } else if (ts.isBinaryExpression(n)) {
      if ([ts.SyntaxKind.BarBarToken,ts.SyntaxKind.QuestionQuestionToken,ts.SyntaxKind.PlusToken].includes(n.operatorToken.kind))
        inspect(n.left);
      if (n.operatorToken.kind !== ts.SyntaxKind.EqualsEqualsEqualsToken) inspect(n.right);
    } else if (ts.isPropertyAccessExpression(n) || ts.isIdentifier(n)) {
      const name = ts.isIdentifier(n) ? n.text : n.name.text;
      if (name === 'code' && ts.isPropertyAccessExpression(n) && !n.getText().startsWith('this.props.') ||
          raw.test(name) || (toast && !ts.isIdentifier(n)) || name === 'message' && ts.isPropertyAccessExpression(n) ||
          /^(error|err|loadError|saveError|submitError|requestError)$/.test(name)) flag(n, 'field');
    }
  }
  function visit(n) {
    if (ts.isJsxElement(n) && n.openingElement.tagName.getText() === 'details' &&
        !n.openingElement.attributes.properties.some(a => a.name?.getText() === 'open')) {
      n.children.filter(c => ts.isJsxElement(c) && c.openingElement.tagName.getText() === 'summary').forEach(visit);
      return;
    }
    if (ts.isJsxText(n)) inspect(n);
    if (ts.isJsxExpression(n) && !ts.isJsxAttribute(n.parent)) inspect(n.expression);
    if (ts.isJsxAttribute(n) && attribute.test(n.name.getText()) && n.initializer)
      inspect(ts.isJsxExpression(n.initializer) ? n.initializer.expression : n.initializer);
    if (ts.isPropertyAssignment(n) && ts.isStringLiteralLike(n.initializer) &&
        (attribute.test(n.name.getText()) || locale === 'locales/zh-CN/menu.ts'))
      inspect(n.initializer);
    if (ts.isCallExpression(n) && /(?:^|\.)message\.(error|warning|info|success)$/.test(n.expression.getText())) {
      const arg = n.arguments[0];
      if (arg && !/^(?:plainText|errorContent)\(/.test(arg.getText()) &&
          /(?:\.message\b|\.errorCode\b|\.detail\b|String\((?:e|err|error)\)|^err(?:or)?$)/.test(arg.getText()))
        flag(arg, 'toast');
      else inspect(arg, true);
    }
    ts.forEachChild(n, visit);
  }
  visit(src);
}
function walk(dir) {
  for (const entry of fs.readdirSync(dir, {withFileTypes:true})) {
    if (entry.name.startsWith('.') || entry.name === '__tests__') continue;
    const file = path.join(dir,entry.name);
    if (entry.isDirectory()) walk(file);
    else if (/\.[jt]sx?$/.test(file) && !/\.(test|spec|d)\.[jt]sx?$/.test(file)) scan(file);
  }
}
// Run positive and negative controls on every scan so a broken visitor cannot report zero.
const control = path.join(root, 'control.tsx');
scan(control, [
  '<button title="工作空间设置">Agent 列表</button>;',
  '<span aria-label="子代理">智能体</span>;',
  '<div data-kind="Agent">PuddingAgent</div>;',
  '<div title="Forbidden">completion_requires_gate</div>;',
  '<span>{info.errorCode}{JSON.stringify(info)}</span>;',
  'message.error(err.message);',
  'message.error(errorContent(err.message));',
  '<details><summary>查看详情</summary>{JSON.stringify(info)}</details>;',
  '<div data-kind="tool_name">{plainText(info.errorCode)}</div>;',
].join('\n'));
require('node:assert/strict').deepEqual(hits.map(h => h.reason), ['terminology', 'terminology', 'terminology', 'literal', 'literal', 'field', 'json', 'toast']);
hits.length = files = 0;
walk(root);
if (process.argv.includes('--json')) console.log(JSON.stringify(hits));
else {
  hits.forEach(h => console.error(h.file + ':' + h.line, h.reason, h.text.slice(0, 100)));
  console.log('UI copy scan · ' + files + ' files · ' + hits.length + ' findings');
}
if (hits.length) process.exitCode = 1;
