// ── CU-07: ToolCallRow（基于 ToolNode）测试 ────────────────────────────────
// 验收（CU-07 任务书验收 1/4）：
//  - 基于 ToolNode，复用 ExecutionDisclosureRow chrome（role=button / aria-expanded /
//    Enter+Space 键盘 / chevron 占位稳定）
//  - state 四态映射：running→running / completed→done / failed→error（data-status）
//  - summary 映射：running=参数摘要；completed 单行输出=输出首行、多行=参数摘要；
//    failed=错误首行（summarizeError）
//  - 展开体 IN（arguments）/ OUT（output/error/exitCode/durationMs）
//  - 单 aria-live 不透传冗余：ToolCallRow 不设置 ariaLive → 行无 aria-live 属性
import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import type { ToolNode } from '../../projections/executionFlowProjector';
import { ToolCallRow, mapToolStateToRowStatus, presentationLanguage } from './ToolCallRow';

const makeNode = (extra: Partial<ToolNode> = {}): ToolNode => ({
  kind: 'tool',
  key: 'tool:call-1',
  firstEventId: 'evt-1',
  sequence: 1,
  sourceEventIds: ['evt-1'],
  toolCallId: 'call-1',
  state: 'completed',
  placeholder: false,
  name: 'shell',
  arguments: '{"command":"git status"}',
  output: 'On branch master',
  children: [],
  ...extra,
});

/** 收集 antd-style（emotion/cssinjs）注入到 <style> 的 CSS 文本 */
const injectedCssText = (): string =>
  Array.from(document.querySelectorAll('style'))
    .map((el) => el.textContent ?? '')
    .join('\n');

describe('ToolCallRow (ToolNode)', () => {
  it('四态映射：running→running / completed→done / failed→error', () => {
    expect(mapToolStateToRowStatus('running')).toBe('running');
    expect(mapToolStateToRowStatus('completed')).toBe('done');
    expect(mapToolStateToRowStatus('failed')).toBe('error');
  });

  it('复用 ExecutionDisclosureRow chrome：整行可点、键盘展开、aria-expanded（验收 1）', () => {
    render(<ToolCallRow node={makeNode()} />);
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('role')).toBe('button');
    expect(row.getAttribute('tabindex')).toBe('0');
    expect(row.getAttribute('aria-expanded')).toBe('false');
    // 无障碍（2026-08-24 验收 6）：可达名称携带状态语义
expect(row.getAttribute('aria-label')).toBe('shell 工具调用（成功）');
    expect(row.getAttribute('data-status')).toBe('done');
    expect(row.getAttribute('data-toolname')).toBe('shell');

    fireEvent.click(row);
    expect(row.getAttribute('aria-expanded')).toBe('true');
    fireEvent.keyDown(row, { key: 'Enter' });
    expect(row.getAttribute('aria-expanded')).toBe('false');
    fireEvent.keyDown(row, { key: ' ' });
    expect(row.getAttribute('aria-expanded')).toBe('true');
  });

  it('running：折叠行显示参数摘要（JSON 结构化，字段名不进默认面板），状态点 ongoing', () => {
    render(
      <ToolCallRow
        node={makeNode({
          state: 'running',
          name: 'search',
          arguments: '{"query":"retention policy","limit":20}',
          output: undefined,
        })}
      />,
    );
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('data-status')).toBe('running');
    expect(screen.getByTestId('toolcall-summary').textContent).toContain(
      'retention policy',
    );
    expect(screen.getByTestId('toolcall-summary').textContent).not.toContain(
      '"query"',
    );
    expect(screen.getByTestId('state-dot').getAttribute('data-state')).toBe(
      'ongoing',
    );
    // running sweep 动画注入（旧契约保留）
    expect(injectedCssText()).toContain('toolCallSweep');
  });

  it('completed 单行输出：摘要=输出首行；展开后 IN/OUT 卡', () => {
    render(<ToolCallRow node={makeNode()} />);
    expect(screen.getByTestId('toolcall-title').textContent).toBe('shell');
    expect(screen.getByTestId('toolcall-summary').textContent).toBe(
      'On branch master',
    );
    expect(screen.getByTestId('state-dot').getAttribute('data-state')).toBe(
      'done',
    );
    expect(screen.queryByTestId('toolcall-in')).toBeNull();

    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-in-label').textContent).toBe('IN');
    expect(screen.getByTestId('toolcall-out-label').textContent).toBe('OUT');
    expect(screen.getByTestId('toolcall-in').textContent).toContain('git status');
    expect(screen.getByTestId('toolcall-out').textContent).toContain(
      'On branch master',
    );
  });

  it('completed 多行输出：摘要回退参数摘要，首行不进默认面板；展开后 OUT 卡暴露完整输出', () => {
    render(
      <ToolCallRow
        node={makeNode({
          output: ['line 1', 'line 2', 'line 3'].join('\n'),
        })}
      />,
    );
    const summary = screen.getByTestId('toolcall-summary');
    expect(summary.textContent).toBe('git status');
    expect(summary.textContent).not.toContain('line 1');
    expect(document.body.textContent).not.toContain('line 1');

    fireEvent.click(screen.getByTestId('toolcall-row'));
    const outCard = screen.getByTestId('toolcall-out');
    expect(outCard.textContent).toContain('line 1');
    expect(outCard.textContent).toContain('line 3');
  });

  it('failed：摘要=错误首行（红色 token），OUT 卡 error-line 高亮 + exitCode + duration（验收 1）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          state: 'failed',
          name: 'file_patch',
          arguments: '{"path":"a.ts"}',
          output: 'apply_patch verification failed\npatch rejected at line 12',
          error: 'apply_patch verification failed\npatch rejected at line 12',
          exitCode: 2,
          durationMs: 350,
        })}
      />,
    );
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('data-status')).toBe('error');
    expect(screen.getByTestId('toolcall-summary').textContent).toBe(
      '修改未能与当前文件匹配，请核对内容。',
    );
    expect(screen.getByTestId('state-dot').getAttribute('data-state')).toBe(
      'error',
    );
    expect(injectedCssText()).toContain('--pudding-status-error');

    fireEvent.click(row);
    const errorLine = screen.getByTestId('toolcall-out-error-line');
    expect(errorLine.textContent).toBe('apply_patch verification failed');
    expect(errorLine.className.length).toBeGreaterThan(0);
    const outCard = screen.getByTestId('toolcall-out');
    expect(outCard.textContent).toContain('patch rejected at line 12');
    expect(outCard.textContent).toContain('exit code: 2');
    expect(outCard.textContent).toContain('duration: 350ms');
  });

  it('占位节点：无任何输出/错误/exitCode 时仍渲染行（占位过滤由 ToolCallTree 层负责）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          placeholder: true,
          state: 'running',
          arguments: undefined,
          output: undefined,
          error: undefined,
          exitCode: undefined,
        })}
      />,
    );
    // 无 arguments/output → 不可展开（expandedContent=undefined → 非 button）
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('role')).toBeNull();
    expect(row.getAttribute('aria-expanded')).toBeNull();
  });

    it('单 aria-live 不透传冗余：ToolCallRow 不设置 ariaLive → 行无 aria-live 属性', () => {
    render(<ToolCallRow node={makeNode()} />);
    expect(screen.getByTestId('toolcall-row').getAttribute('aria-live')).toBe(
      null,
    );
  });

  it('completed 超长输出（>阈值）：默认 OUT 卡仅 preview + 查看完整输出按钮，禁全量挂 DOM（验收 4/5）', () => {
    const longOutput = [
      '-'.repeat(120),
      'start',
      'middle'.repeat(600),
      'end',
      '-'.repeat(120),
    ].join('\n');
    render(<ToolCallRow node={makeNode({ output: longOutput })} />);
    fireEvent.click(screen.getByTestId('toolcall-row'));
    const outCard = screen.getByTestId('toolcall-out');
    // 默认仅 preview：保留可读头尾、含折叠标记、不挂完整中间
    expect(outCard.textContent).toContain('start');
    expect(outCard.textContent).toContain('end');
    expect(outCard.textContent).toContain('（输出过长，已折叠）');
    expect(outCard.textContent).not.toContain('middle'.repeat(600));
    expect(screen.getByTestId('toolcall-out-expand')).toBeTruthy();
    // 点击展开 → 显示完整输出，按钮消失
    fireEvent.click(screen.getByTestId('toolcall-out-expand'));
    expect(outCard.textContent).toContain('middle'.repeat(600));
    expect(screen.queryByTestId('toolcall-out-expand')).toBeNull();
  });

  it('completed 阈值内输出：OUT 卡直接渲染 full，无展开按钮（验收 4）', () => {
    render(<ToolCallRow node={makeNode({ output: 'short output' })} />);
    fireEvent.click(screen.getByTestId('toolcall-row'));
    const outCard = screen.getByTestId('toolcall-out');
    expect(outCard.textContent).toContain('short output');
    expect(screen.queryByTestId('toolcall-out-expand')).toBeNull();
  });

  // CU-10：卡片挂载必须走 resolveRenderer 分派路径（按 presentation.kind，
  // 行为链 P3 后 terminal 已注册专用 renderer —— 分派必须活，防 Registry 死代码）。
  it('CU-10：presentation 存在时按 kind 走 resolveRenderer 分派（terminal 走专用 renderer）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          presentation: { kind: 'terminal', meta: { command: 'git status' } },
        })}
      />,
    );
    // 折叠态：presentation 存在即可展开（即使无 IN/OUT 卡）。
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('role')).toBe('button');
    fireEvent.click(row);
    // 分派活：toolcall-presentation-card 挂载 Terminal renderer（P3 已注册）。
    const card = screen.getByTestId('toolcall-presentation-card');
    expect(card).toBeTruthy();
    expect(screen.getByTestId('presentation-terminal')).toBeTruthy();
  });

  // ── 看板卡 73c87ea8：内容块高度超出 → 限制高度转内部滚动（块级，非卡级）──
  it('块级限高内滚（73c87ea8）：presentation 卡与 IN/OUT 卡限高滚动、可键盘聚焦、细滚动条', () => {
    render(
      <ToolCallRow
        node={makeNode({
          output: 'line\n'.repeat(80),
          presentation: { kind: 'terminal', meta: { command: 'git status' } },
        })}
      />,
    );
    fireEvent.click(screen.getByTestId('toolcall-row'));
    // 三个滚动容器均可键盘聚焦（a11y：tabIndex=0）
    expect(
      screen.getByTestId('toolcall-presentation-card').getAttribute('tabindex'),
    ).toBe('0');
    expect(screen.getByTestId('toolcall-in').getAttribute('tabindex')).toBe(
      '0',
    );
    expect(screen.getByTestId('toolcall-out').getAttribute('tabindex')).toBe(
      '0',
    );
    const css = injectedCssText();
    expect(css).toContain('max-height:260px'); // CHAT_TOOLCARD_MAX_HEIGHT
    expect(css).toContain('overflow:auto');
    expect(css).toContain('scrollbar-width:thin');
    expect(css).toContain('::-webkit-scrollbar');
  });

  // ── 行为链升级 §3.3：耗时 / exit code 上折叠行尾部 ──
  it('completed + durationMs：折叠行尾部渲染耗时（tabular 计量），running 不渲染', () => {
    const { rerender } = render(
      <ToolCallRow node={makeNode({ state: 'running', durationMs: 1200 })} />,
    );
    expect(screen.queryByTestId('toolcall-duration')).toBeNull();
    rerender(
      <ToolCallRow node={makeNode({ state: 'completed', durationMs: 1200 })} />,
    );
    const duration = screen.getByTestId('toolcall-duration');
    expect(duration.textContent).toBe('1.2s');
  });

  it('failed + 非零 exitCode：耗时行附带 exit code（错误色）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          state: 'failed',
          durationMs: 63000,
          exitCode: 1,
          error: 'command failed',
        })}
      />,
    );
    const duration = screen.getByTestId('toolcall-duration');
    expect(duration.textContent).toBe('1m03s · exit 1');
  });

  // ── S1（看板卡 8c8f9f84 / WorkBuddy 批注 1、2）：折叠/展开两态 + 语言标签 + 结果态 ──
  it('S1 presentationLanguage：kind → 语言标签映射（终端/脚本 bash、diff、search json、其余 text）', () => {
    expect(presentationLanguage('terminal')).toBe('bash');
    expect(presentationLanguage('job')).toBe('bash');
    expect(presentationLanguage('diff')).toBe('diff');
    expect(presentationLanguage('search')).toBe('json');
    expect(presentationLanguage('read')).toBe('text');
    expect(presentationLanguage('web')).toBe('text');
    expect(presentationLanguage('delegation')).toBe('text');
    expect(presentationLanguage('generic')).toBe('text');
    expect(presentationLanguage(undefined)).toBe('text');
    expect(presentationLanguage(null)).toBe('text');
  });

  it('S1 折叠态（批注 1）：默认折叠只显示人类可读摘要，完整命令/语言标签/结果态均不渲染', () => {
    render(
      <ToolCallRow
        node={makeNode({
          presentation: { kind: 'terminal', meta: { command: 'git status' } },
        })}
      />,
    );
    const row = screen.getByTestId('toolcall-row');
    expect(row.getAttribute('aria-expanded')).toBe('false');
    // 摘要是人类可读摘要（单行输出首行契约），非 JSON 原文
    const summary = screen.getByTestId('toolcall-summary');
    expect(summary.textContent).toBe('On branch master');
    expect(summary.textContent).not.toContain('"command"');
    // 折叠态：IN 卡（完整命令原文）、语言标签、结果态均不挂载
    expect(screen.queryByTestId('toolcall-in')).toBeNull();
    expect(screen.queryByTestId('toolcall-lang')).toBeNull();
    expect(screen.queryByTestId('toolcall-result')).toBeNull();
  });

  it('S1 展开态（批注 2）：presentation 卡顶部语言标签 bash + 底部结果态 ✓ 运行成功', () => {
    render(
      <ToolCallRow
        node={makeNode({
          presentation: { kind: 'terminal', meta: { command: 'git status' } },
        })}
      />,
    );
    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-lang').textContent).toBe('bash');
    expect(screen.getByTestId('toolcall-result').textContent).toBe(
      '✓ 运行成功',
    );
  });

  it('S1 失败态：展开后结果态为 ✕ 运行失败', () => {
    render(
      <ToolCallRow
        node={makeNode({
          state: 'failed',
          error: 'boom',
          output: undefined,
        })}
      />,
    );
    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-result').textContent).toBe(
      '✕ 运行失败',
    );
  });

  it('S1 running：展开体挂语言标签但不渲染结果态行（尚无结果）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          state: 'running',
          presentation: { kind: 'terminal', meta: { command: 'npm test' } },
        })}
      />,
    );
    fireEvent.click(screen.getByTestId('toolcall-row'));
    expect(screen.getByTestId('toolcall-lang').textContent).toBe('bash');
    expect(screen.queryByTestId('toolcall-result')).toBeNull();
  });

  // ── S1b：折叠行尾部 diff 摘要（编辑 <path> +N −N）─────────────────────────
  // 判定：kind = node.presentation?.kind === 'diff'；文本通路 meta.patch/diff/content
  // ?? payloadText(output ?? arguments)；计数来自 parseDiffLines（+→add / −→del，
  // +++/--- 计为 file 行不计数）；路径 extractFilePath 优先 meta.path/file/filePath。

  it('S1b diff 节点：折叠行显示「编辑 <path> +N −N」（U+2212 减号，折叠态即可见）', () => {
    render(
      <ToolCallRow
        node={makeNode({
          name: 'file_patch',
          presentation: { kind: 'diff', meta: { path: 'src/app.ts' } },
          output: [
            '--- a/src/app.ts',
            '+++ b/src/app.ts',
            '@@ -1,2 +1,3 @@',
            ' const x = 1;',
            '+const y = 2;',
            '-const z = 3;',
          ].join('\n'),
        })}
      />,
    );
    const summary = screen.getByTestId('toolcall-diff-summary');
    expect(summary.textContent).toContain('编辑');
    expect(summary.textContent).toContain('src/app.ts');
    expect(summary.getAttribute('title')).toBe('src/app.ts');
    expect(screen.getByTestId('toolcall-diff-adds').textContent).toBe('+1');
    expect(screen.getByTestId('toolcall-diff-dels').textContent).toBe('−1');
  });

  it('S1b 非 diff 节点：折叠行不渲染 diff 摘要', () => {
    render(
      <ToolCallRow
        node={makeNode({
          presentation: { kind: 'terminal', meta: { command: 'git status' } },
        })}
      />,
    );
    expect(screen.queryByTestId('toolcall-diff-summary')).toBeNull();
  });

  it('S1b diff 节点但文本无 diff 标记：parseDiffLines 回落 null，不渲染摘要', () => {
    render(
      <ToolCallRow
        node={makeNode({
          name: 'file_patch',
          presentation: {
            kind: 'diff',
            meta: { patch: 'apply ok, nothing to show' },
          },
        })}
      />,
    );
    expect(screen.queryByTestId('toolcall-diff-summary')).toBeNull();
  });

  // ── 446d1b6a 回归修复：工具名、下划线路径摘要、单行 JSON 覆盖与关键工具格式 ──
  it('446d1b6a 回归 1：内置与 Hub 工具显示中文名，未登记带下划线外部工具保留真名而非「工具调用」', () => {
    const cases: Array<[string, string]> = [
      ['manage_tasks', '管理单据'],
      ['manage_agents', '管理协作团队'],
      ['terminal_wait', '等待终端'],
      ['mcp__puddinghub__hub_send_message', '发送协作消息'],
      ['custom_fetch_orders', 'custom_fetch_orders'],
    ];
    for (const [toolName, expected] of cases) {
      const { unmount } = render(
        <ToolCallRow
          node={makeNode({
            name: toolName,
            arguments: '{"id":"1"}',
            output: '{"status":"ok"}',
          })}
        />,
      );
      expect(screen.getByTestId('toolcall-title').textContent).toBe(expected);
      unmount();
    }
  });

  it('446d1b6a 回归 2：带下划线文件路径不再误杀成「展开查看详情」，且单行 JSON/meter 不覆盖清晰入参摘要', () => {
    const filePath = 'D:\\CodeProject\\PuddingAgent\\Docs\\12_features\\code_map.md';
    render(
      <ToolCallRow
        node={makeNode({
          name: 'file_read',
          arguments: JSON.stringify({ path: filePath }),
          output: '{"status":"ok"}',
        })}
      />,
    );
    const summary = screen.getByTestId('toolcall-summary');
    expect(summary.textContent).toBe(filePath);
    expect(summary.textContent).not.toBe('展开查看详情');
    expect(summary.getAttribute('title')).toBe(filePath);
  });

  it('446d1b6a 回归 3：list_dir / manage_tasks / terminal_wait / terminal_read 展示直观摘要，消灭「参数已记录」', () => {
    const cases: Array<{ node: Partial<ToolNode>; expectedTitle: string; expectedSummary: string }> = [
      {
        node: {
          name: 'list_dir',
          arguments: JSON.stringify({ directory: 'D:\\CodeProject\\PuddingAgent\\PuddingAgent\\Tools' }),
          output: 'a\nb',
        },
        expectedTitle: '浏览目录',
        expectedSummary: 'D:\\CodeProject\\PuddingAgent\\PuddingAgent\\Tools',
      },
      {
        node: {
          name: 'manage_tasks',
          arguments: JSON.stringify({ action: 'get', task_id: 'fce0cb5bdf7540c593fbdf2b0de5df2d' }),
          output: '{"displayKey":"#473_07","taskNumber":8}',
        },
        expectedTitle: '管理单据',
        expectedSummary: '查看 #473_07',
      },
      {
        node: {
          name: 'manage_tasks',
          arguments: JSON.stringify({ action: 'get', task_id: '#12345678_01' }),
          output: '{"ok":true}',
        },
        expectedTitle: '管理单据',
        expectedSummary: '查看 #12345678_01',
      },
      {
        node: {
          name: 'manage_tasks',
          arguments: JSON.stringify({ action: 'comment', task_id: 'fce0cb5bdf7540c593fbdf2b0de5df2d', content: 'done' }),
          output: '[meter] 45ms',
        },
        expectedTitle: '管理单据',
        expectedSummary: '留言',
      },
      {
        node: {
          name: 'terminal_wait',
          arguments: JSON.stringify({ terminal_id: 'term-9f2a', timeout_seconds: 30 }),
          output: '{"status":"running"}',
        },
        expectedTitle: '等待终端',
        expectedSummary: '终端 term-9f2a · 等待 30s',
      },
      {
        node: {
          name: 'terminal_read',
          arguments: JSON.stringify({ terminal_id: 'term-9f2a', tail_lines: 50 }),
          output: 'line 1\nline 2',
        },
        expectedTitle: '读取终端',
        expectedSummary: '终端 term-9f2a · 最近 50 行',
      },
    ];

    for (const item of cases) {
      const { unmount } = render(<ToolCallRow node={makeNode(item.node)} />);
      expect(screen.getByTestId('toolcall-title').textContent).toBe(item.expectedTitle);
      const summary = screen.getByTestId('toolcall-summary').textContent;
      expect(summary).toBe(item.expectedSummary);
      expect(summary).not.toBe('参数已记录');
      expect(summary).not.toBe('展开查看详情');
      unmount();
    }
  });

  it('446d1b6a 回归 4：search_grep 组合关键词、搜索目录与过滤条件，避免孤立哈希', () => {
    render(
      <ToolCallRow
        node={makeNode({
          name: 'search_grep',
          arguments: JSON.stringify({
            query: '74b7d701',
            directory: 'Source/PuddingPlatform',
            include: '*.ts',
          }),
          output: 'match 1\nmatch 2',
        })}
      />,
    );
    expect(screen.getByTestId('toolcall-title').textContent).toBe('搜索内容');
    expect(screen.getByTestId('toolcall-summary').textContent).toBe(
      '"74b7d701" · 目录 Source/PuddingPlatform · 过滤 *.ts',
    );
  });
});
