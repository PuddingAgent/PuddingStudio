import { render, screen } from '@testing-library/react';
import React from 'react';
import { stripMarkdownPreview, TaskMarkdown } from './TaskMarkdown';

describe('stripMarkdownPreview', () => {
  it('去除标题、粗体、行内代码与链接语法，返回清爽纯文本摘要', () => {
    const raw =
      '## 2026-09-21 夜间评估\n\n- **不成立**：调用 `AddPuddingController()` 见 [文档](https://example.com)';
    expect(stripMarkdownPreview(raw)).toBe(
      '2026-09-21 夜间评估 不成立：调用 AddPuddingController() 见 文档',
    );
  });

  it('空值或空白返回空字符串', () => {
    expect(stripMarkdownPreview(undefined)).toBe('');
    expect(stripMarkdownPreview('   \n  ')).toBe('');
  });
});

describe('TaskMarkdown 安全渲染', () => {
  it('正确渲染标题、列表、代码块与 GFM 表格', () => {
    render(
      <TaskMarkdown
        content={'## 事实\n\n- **核心结论**\n- `AddPuddingController()`\n\n| 列 | 值 |\n| --- | --- |\n| a | b |'}
      />,
    );

    expect(screen.getByRole('heading', { name: '事实' })).toBeTruthy();
    expect(screen.getByText('核心结论')).toBeTruthy();
    expect(screen.getByText('AddPuddingController()')).toBeTruthy();
    expect(screen.getByRole('table')).toBeTruthy();
  });

  it('不启用 rehype-raw：HTML 标签按文本展示、不渲染 script/img', () => {
    const { container } = render(
      <TaskMarkdown
        content={'正文\n\n<script>window.__xss=1</script>\n\n<img src=x onerror="alert(1)">'}
      />,
    );

    expect(container.querySelector('script')).toBeNull();
    expect(container.querySelector('img')).toBeNull();
    expect(container.textContent).toContain('window.__xss=1');
  });

  it('链接带 target="_blank" 与 noopener', () => {
    render(<TaskMarkdown content={'[详情](https://example.com/task)'} />);
    const link = screen.getByRole('link', { name: '详情' }) as HTMLAnchorElement;
    expect(link.getAttribute('target')).toBe('_blank');
    expect(link.getAttribute('rel')).toContain('noopener');
  });

  it('空内容渲染占位文案', () => {
    render(<TaskMarkdown content="   " emptyText="暂无任务描述" />);
    expect(screen.getByText('暂无任务描述')).toBeTruthy();
    expect(screen.queryByTestId('task-markdown')).toBeNull();
  });
});
