import { test } from 'node:test';
import assert from 'node:assert/strict';
import { errorText, recovery, systemLabel, toolDisplayName, plainText, confirmation, versionProof, changeStats, passedTests } from '../src/taskPresentation/index.ts';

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
test('tool display names map built-in and Hub tools while preserving real external tool names', () => {
  assert.equal(toolDisplayName('manage_tasks'), '管理单据');
  assert.equal(toolDisplayName('manage_agents'), '管理协作团队');
  assert.equal(toolDisplayName('terminal_start'), '启动终端');
  assert.equal(toolDisplayName('terminal_wait'), '等待终端');
  assert.equal(toolDisplayName('terminal_read'), '读取终端');
  assert.equal(toolDisplayName('goal_read'), '查看目标');
  assert.equal(toolDisplayName('query_sub_agents'), '查询子智能体');
  assert.equal(toolDisplayName('git_status'), '查看代码状态');
  assert.equal(toolDisplayName('hub_send_message'), '发送协作消息');
  assert.equal(toolDisplayName('mcp__puddinghub__manage_tasks'), '管理单据');
  assert.equal(toolDisplayName('mcp_puddinghub_hub_list_peers'), '查看协作成员');
  assert.equal(toolDisplayName('custom_mcp_fetch_order'), 'custom_mcp_fetch_order');
  assert.equal(toolDisplayName('mcp__jira__search_issues'), 'search_issues');
  assert.equal(toolDisplayName('{"bad":true}'), '工具调用');
  assert.equal(toolDisplayName('   '), '工具调用');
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

import { approvalSummary } from '../src/taskPresentation/approval.ts';

test('approval distinguishes read, write, delete and untrusted commands', () => {
  assert.match(approvalSummary('file_read', '', {path:'x'}).rollback, /只读/);
  assert.match(approvalSummary('file_write', '', {filePath:'x'}).rollback, /备份/);
  assert.match(approvalSummary('delete_file', '').rollback, /无法恢复/);
  const shell = approvalSummary('file_read', 'file_read', {command:'rm a_b', cwd:'D:\\demo'});
  assert.equal(shell.what, '执行命令');
  assert.equal(shell.scope, 'rm a_b\n工作目录 D:\\demo');
  assert.match(shell.rollback, /无法确认/);
  assert.match(approvalSummary('shell', '执行操作', {cmd:'x'.repeat(190)}).scope, /展开核对/);
});
test('approval extracts patch targets without leaking bodies or inventing CLI metadata', () => {
  const patch = '*** Add File: x\n+secret\n*** Update File: y\n*** Move to: z\n*** Delete File: a';
  const result = approvalSummary('apply_patch', '{"patch":"secret"}', {patch});
  assert.equal(result.what, '修改文件');
  assert.match(result.scope, /^x\ny\nz\n另有 1/);
  assert.doesNotMatch(result.scope, /secret/);
  assert.match(approvalSummary('studio_save_note', '本轮小结').what, /保存笔记.*本轮小结/);
  const unknown = approvalSummary('unknown_tool', 'unknown_tool');
  assert.match(unknown.scope, /未提供/);
  assert.match(unknown.rollback, /无法确认/);
});

test('settlement and delivery have different recovery actions, even in wrapped errors', () => {
  assert.match(plainText('task_state_conflict'), /任务状态已变化/);
  assert.match(plainText('执行失败：execution_terminal_without_task_settlement'), /缺少完成凭据/);
  assert.equal(recovery('legacy_execution_terminal_pending_settlement').action, 'execution');
  assert.equal(recovery({code:'delivery_terminal_without_execution',message:'Execution run ...'}).action, 'delivery');
  assert.match(errorText({response:{data:{error:{code:'execution_run_lease_lost'}}}}), /中断/);
  assert.equal(recovery('task_state_conflict').action, 'refresh');
  assert.equal(errorText('用户取消操作'), '用户取消操作');
});
test('recognize common outages, prefer the server code and distinguish local login', () => {
  for (const [input, action] of [
    ['insufficient_quota','quota'],['余额不足','quota'],['额度已用完','quota'],
    ['{"error":{"code":"quota_exceeded"}}','quota'], ['login_expired','login'],
    ['登录状态已失效','login'], ['agy usage 执行失败：Please log in','cli'],
    ['dead_letter','delivery'],['投递进入死信','delivery'],['Forbidden','permission'],
    [{message:'操作失败',errorCode:'session_expired'},'login'],
  ]) {
    const advice = recovery(input);
    assert.equal(advice.action, action);
    assert.match(advice.explanation, /请/);
    assert.doesNotMatch(advice.explanation, /[_{}]/);
  }
  assert.equal(recovery({},401).action,'login');
  assert.equal(recovery({},403).action,'permission');
  assert.equal(recovery('请稍后重试',429),undefined);
});
test('preserve only unknown identifiers, never arbitrary diagnostics or URLs', () => {
  const source = '{"message":"请求失败","code":"unmapped_fault","token":"private_data"}';
  assert.equal(recovery(source).code, 'unmapped_fault');
  assert.doesNotMatch(errorText(source), /[_{}]/);
  assert.equal(recovery('Error: /api/private_name'), undefined);
  assert.equal(recovery({data:'hidden_metadata'}), undefined);
  assert.equal(recovery('{"secret":"private_data"}'), undefined);
  assert.equal(recovery('{"title":"bad_format"'), undefined);
});

test('wire-format task codes and readable reasons retain the most specific context', () => {
  assert.equal(recovery('task.state_conflict').action, 'refresh');
  assert.equal(recovery('task.version_conflict').action, 'refresh');
  assert.match(errorText({code:'agent.unavailable',message:'Agent 离线'}), /Agent 离线/);
  assert.equal(errorText({code:'approval_required',message:'等待审批'}), '等待审批');
  assert.match(errorText({code:'execution_terminal_without_task_settlement',message:'Execution run ended'}), /完成凭据/);
  assert.equal(errorText({code:'cli_image_input_unsupported'}), '当前 CLI 工具暂不支持图片输入，请移除图片后重试。');
  assert.equal(errorText({code:'cli_image_input_unsupported',message:'当前驱动不支持图片输入'}), '当前驱动不支持图片输入');
});
