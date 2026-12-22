import { test } from 'node:test';
import assert from 'node:assert/strict';
import { systemLabel, plainText, confirmation, versionProof, changeStats, passedTests } from '../src/taskPresentation/index.ts';

const request = { kind: 'reply', reason: '周报发给谁？', runId: 'run', nodeId: 'node', attempt: 0,
  sinceUtc: '2026-12-20T08:00:01.022Z' };
test('missing reports are unknown, mutation failures do not change pass totals', () => {
  assert.equal(passedTests([]), undefined);
  assert.equal(passedTests([{baseline:{passed:3}, mutation:{passed:1}}, {baseline:{passed:2}}]), 5);
  assert.equal(passedTests([{baseline:{passed:0}}]), 0);
  assert.equal(passedTests([{baseline:{passed:-1}}]), undefined);
});
test('two files, header lines and literal plus signs', () => {
  assert.deepEqual(changeStats('--- a\n+++ b\n@@ -1 +1 @@\n-old\n+++code\ndiff --git c d\n--- c\n+++ d\n@@ -0 +1 @@\n+new'), {added:2,removed:1});
});
test('no raw codes or response dumps', () => {
  for (const value of ['Forbidden','ABC_123','[false]','[[-2]]','[null]','completion_requires_gate','发生foo_bar错误','[{"x":"y"}]',
    '{"message":"unknown_fault"}','{"title":"Forbidden"}','cli.exit_1','gate://123/diff'])
    assert.doesNotMatch(plainText(value), /[_{}[\]]|Forbidden|cli\.|gate:/i);
  assert.match(plainText('completion_requires_gate'), /验收/);
  assert.equal(plainText('{"message":"请先确认"}'), '请先确认');
});
test('system labels do not expose unmapped operations or overwrite readable messages', () => {
  assert.equal(systemLabel('web_search'), '搜索网页');
  assert.equal(systemLabel('new_remote_action'), '其他操作');
  assert.equal(plainText('提交失败，草稿已保留，请重试。'), '提交失败，草稿已保留，请重试。');
});
test('preserve exact snapshot even at attempt zero', () => {
  assert.deepEqual(versionProof('a',7,request),{taskId:'a',expectedVersion:7,kind:'reply',expectedAttempt:0,
    expectedUpdatedAt:Date.parse(request.sinceUtc)});
});
test('only answer offered choices', () => {
  const p = confirmation({...request,reason:'如何展示？选项 A 推荐：默认隐藏，提供开关 / 选项 B：完全隐藏'});
  assert.deepEqual(p.choices.map(c=>c.answer),['默认隐藏','完全隐藏']);
  assert.equal(p.choices[0].consequence,'提供开关');
  assert.equal(confirmation(request).choices[0].answer,undefined);
  const json = JSON.stringify({question:'采用哪种方式？',options:['方案一','方案二'].map(label=>({label,consequence:'当天发出'}))});
  assert.equal(confirmation({...request,reason:json}).choices[1].answer,'方案二');
});
test('every request has two or three explained choices and missing bindings do not write', () => {
  for (const kind of ['start','handoff','tool','reply','accept','decision','approval','gap']) {
    const choices = confirmation({...request,kind,requestId:'v',sessionId:'s',canRetry:true}).choices;
    assert.ok(choices.length >= 2 && choices.length <= 3 && choices.every(c=>c.consequence && c.label));
    assert.deepEqual(confirmation({kind,reason:'Forbidden'}).choices.map(c=>c.action),['open','wait']);
  }
});
