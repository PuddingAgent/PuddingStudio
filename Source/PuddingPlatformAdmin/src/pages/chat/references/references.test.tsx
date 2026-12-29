import * as React from 'react';
import {
  fireEvent,
  render,
  renderHook,
  act,
  screen,
} from '@testing-library/react';
import { ContextManager } from './ContextManager';
import { addFileToContext, quickPrompts } from './addToContext';
import { checkReferences, readLines, summarizeDirectory } from './fileTreeApi';
import {
  composeMessage,
  computeUsage,
  createReference,
  effectiveText,
  hasMixedVersions,
} from './referenceDrafts';
import { blockedReason, redactSecrets } from './redaction';
import { useReferenceDrafts } from './useReferenceDrafts';
import { emptyDeck, visit, closePages } from '../studio/tabModel';

const ref = {
  workspaceId: 'w',
  rootId: 'root-1',
  resourceType: 'file' as const,
  stableId: 'docs/test.md',
  versionRef: 'version-1',
};
const item = createReference({ ref, content: 'test' });
const fetchOriginal = global.fetch;
afterEach(() => {
  global.fetch = fetchOriginal;
});
it('80% 阈值高亮最大材料，一键改为摘要，保留其余材料', () => {
  const large = createReference({
    ref: { ...ref, stableId: 'demo.ts' },
    content: Array.from({ length: 100 }, (_, i) => 'line ' + i).join('\n'),
  });
  const items = [item, large];
  const change = jest.fn();
  const tokens = computeUsage(items).refTokens;
  expect(computeUsage(items, 799 - tokens, 1000).warn).toBe(false);
  render(
    <ContextManager
      items={items}
      limitTokens={1000}
      baseTokens={800 - tokens}
      onChange={change}
    />,
  );
  expect(screen.getByTestId('context-usage').textContent).toContain('80%');
  expect(
    screen.getAllByTestId('reference-chip')[1].getAttribute('data-largest'),
  ).toBe('true');
  fireEvent.click(screen.getByText(/一键裁剪/));
  const next = change.mock.calls[0][0];
  expect(next[0]).toBe(item);
  expect(effectiveText(next[1])).toContain('已省略 50 行');
  expect(computeUsage(next).refTokens).toBeLessThan(tokens);
});
it('草稿按会话去重，发送成功只清理发送时的引用', () => {
  const { result } = renderHook(() => useReferenceDrafts());
  const another = createReference({
    ref: { ...ref, versionRef: 'm2' },
    content: 'v2',
  });
  act(() => {
    expect(result.current.add('a', item)).toBe(true);
    expect(result.current.add('a', item)).toBe(false);
    result.current.add('b', item);
    result.current.add('a', another);
  });
  expect(hasMixedVersions(result.current.list('a'))).toBe(true);
  act(() => result.current.consume('a', [item]));
  expect(result.current.list('a')).toEqual([another]);
  expect(result.current.list('b')).toEqual([item]);
});
it.each([
  '.env',
  '.env.local',
  'folder/id_ed25519',
  'my.pem',
  'llm.providers.json',
  'D:/Data/config/system.json',
])('默认阻止 %s', async (path) => {
  const add = jest.fn();
  expect(blockedReason(path)).toBeTruthy();
  const result = await addFileToContext(
    {
      workspaceId: 'w',
      scope: 'a',
      references: { add },
      confirm: async () => false,
    },
    { ref: { ...ref, stableId: path }, content: 'sensitive' },
  );
  expect(result.status).toBe('cancelled');
  expect(add).not.toHaveBeenCalled();
});
it('脱敏口令、令牌、连接串和私钥，消息只保留指定行段及定位', () => {
  const content = [
    'OPENAI_API_KEY=fakeSecret',
    '"token": "fakeSecret abc"',
    'authorization: Bearer fakeSecret',
    'Server=db;Pwd=fakeSecret;',
    'postgres://me:fakeSecret@db',
    '-----BEGIN PRIVATE KEY-----',
    'fakeSecret',
    '-----END PRIVATE KEY-----',
  ].join('\n');
  expect(redactSecrets(content).text).not.toContain('fakeSecret');
  const anchor = { startLine: 42, endLine: 49 };
  const message = composeMessage('提问', [
    createReference({ ref: { ...ref, anchor }, content }),
  ]);
  expect(message.content).not.toContain('fakeSecret');
  expect(message.content).toContain('L42–49');
  expect(JSON.parse(message.metadata.resourceRefs)[0]).toMatchObject({
    ...ref,
    anchor,
  });
  expect(
    quickPrompts(false).every((p) => p.text.includes('不要创建任务')),
  ).toBe(true);
});
it('资源标签按根、文件和版本唯一，最近关闭还原最后的锚点', () => {
  const first = visit(emptyDeck, { kind: 'chat', agentId: 'a' });
  const second = visit(first, { kind: 'resource', path: ref.stableId, ref });
  const anchor = { startLine: 3, endLine: 5 };
  const next = visit(second, {
    kind: 'resource',
    path: ref.stableId,
    ref: { ...ref, anchor },
  });
  expect(next.items).toHaveLength(2);
  const closed = closePages(next, [next.recent[0]]);
  expect(closed.closed[0].page).toMatchObject({ ref: { anchor } });
  expect(closed.items).toEqual(first.items);
});
it('目录统计只走分页单层接口，传递根标识并递归到子目录', async () => {
  const fetchMock = (global.fetch = jest.fn(
    async (input: RequestInfo | URL) => {
      const p = new URL(String(input), 'http://localhost').searchParams;
      expect(p.get('rootId')).toBe(ref.rootId);
      const path = p.get('path');
      const nextOffset =
        path === 'docs' && p.get('offset') === '0' ? 200 : null;
      const items = nextOffset
        ? [{ isDirectory: true, path: 'docs/child' }]
        : [{ isDirectory: false, size: 123 }];
      return {
        ok: true,
        json: async () => ({
          workspaceId: 'w',
          rootId: ref.rootId,
          path,
          items,
          nextOffset,
        }),
      } as Response;
    },
  ));
  expect(
    await summarizeDirectory({
      ...ref,
      stableId: 'docs',
      resourceType: 'directory',
    }),
  ).toEqual({ fileCount: 2, totalBytes: 246, truncated: false });
  expect(fetchMock).toHaveBeenCalledTimes(3);
});
it('文件变更不重试新版本', async () => {
  global.fetch = jest.fn(async () => ({ ok: false, status: 409 }) as Response);
  await expect(readLines(ref, 1, 2)).rejects.toThrow(/已变更/);
  expect(global.fetch).toHaveBeenCalledTimes(1);
});
it('发送前校验跳过 GitHub issue/PR 引用，不按本地文件请求', async () => {
  const fetchMock = (global.fetch = jest.fn(async () => {
    throw new Error('GitHub 引用不应触发本地文件校验');
  }));
  await expect(
    checkReferences([
      {
        ref: {
          workspaceId: 'w',
          rootId: 'root-1',
          repoId: 'org/repo',
          resourceType: 'issue',
          stableId: '#42',
          versionRef: 'abc123',
        },
      },
      {
        ref: {
          workspaceId: 'w',
          rootId: 'root-1',
          repoId: 'org/repo',
          resourceType: 'pull_request',
          stableId: '#43',
          versionRef: 'def456',
        },
      },
    ]),
  ).resolves.toBeUndefined();
  expect(fetchMock).not.toHaveBeenCalled();
});
it('混合引用时 GitHub 引用跳过，本地文件与目录仍按原逻辑校验', async () => {
  const paths: string[] = [];
  const fetchMock = (global.fetch = jest.fn(
    async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://localhost');
      paths.push(`${url.pathname}${url.search}`);
      if (url.pathname.endsWith('/files/tree')) {
        expect(url.searchParams.get('path')).toBe('docs');
        expect(url.searchParams.get('rootId')).toBe('root-1');
        return {
          ok: true,
          json: async () => ({
            workspaceId: 'w',
            rootId: 'root-1',
            path: 'docs',
            items: [],
            nextOffset: null,
          }),
        } as Response;
      }
      expect(url.pathname).toBe('/api/workspaces/w/files/lines');
      expect(url.searchParams.get('path')).toBe('docs/test.md');
      expect(url.searchParams.get('rootId')).toBe('root-1');
      expect(url.searchParams.get('versionRef')).toBe('version-1');
      return {
        ok: true,
        json: async () => ({
          path: 'docs/test.md',
          startLine: 1,
          endLine: 1,
          totalLines: 5,
          content: 'x',
          resourceRef: { ...ref, anchor: { startLine: 1, endLine: 1 } },
        }),
      } as Response;
    },
  ));
  await checkReferences([
    {
      ref: {
        workspaceId: 'w',
        rootId: 'root-1',
        repoId: 'org/repo',
        resourceType: 'pull_request',
        stableId: '#43',
        versionRef: 'def456',
      },
    },
    { ref },
    { ref: { ...ref, stableId: 'docs', resourceType: 'directory' } },
  ]);
  expect(fetchMock).toHaveBeenCalledTimes(2);
  expect(paths.some((p) => p.startsWith('/api/workspaces/w/files/lines'))).toBe(
    true,
  );
  expect(paths.some((p) => p.startsWith('/api/workspaces/w/files/tree'))).toBe(
    true,
  );
});
