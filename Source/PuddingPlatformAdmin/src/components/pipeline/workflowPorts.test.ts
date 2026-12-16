import { request } from '@umijs/max';
import { getPipelineCatalog, resolvePipelinePorts, savePipelineDsl } from '@/services/platform/pipelineApi';
import { createPortEdge, effectivePort, isReturnEdge } from './workflowPorts';


jest.mock('@umijs/max', () => ({ request: jest.fn() }));
beforeAll(() => { Object.defineProperty(global.crypto, 'randomUUID', { configurable: true, value: () => 'edge-1' }); });

test('目录中的动态分类出口通过保存和重载保留端口与回环预算', async () => {
  const requestMock = jest.mocked(request);
  const ports = [{ id: 'choice:人工', label: '人工', tone: 'branch' }];
  requestMock.mockResolvedValueOnce([{ kind: 'classifier', outputPorts: ports }]);
  requestMock.mockResolvedValueOnce({ classify: ports });
  const workspace = 'test workspace';
  const catalog = await getPipelineCatalog(workspace);
  const nodes = [{ nodeId: 'classify', legacyRejected: false, kind: catalog[0].kind, config: { choicesJson: '["人工"]' } }];
  const resolved = await resolvePipelinePorts(workspace, nodes);
  const connection = { source: 'classify', sourceHandle: 'choice:人工', target: 'review', targetHandle: 'feedback' };
  const edge = createPortEdge(connection, resolved.classify);
  expect(edge).toMatchObject({ sourcePort: 'choice:人工', targetPort: 'feedback', isLoopback: true, maxRetries: 2 });
  const body = { source: JSON.stringify({ nodes, edges: [edge] }), language: 'json' as const };
  requestMock.mockResolvedValueOnce({ document: JSON.parse(body.source) });
  const saved = await savePipelineDsl(workspace, body);
  expect(requestMock.mock.calls.map(call => call[0])).toEqual(['component-catalog','component-catalog/resolve','definitions']
    .map(suffix => '/api/workspaces/test%20workspace/pipelines/' + suffix));
  expect(effectivePort(saved.document.edges[0])).toBe('choice:人工');
  expect(isReturnEdge(saved.document.edges[0])).toBe(true);
});

test('配置删掉的出口不能新连，既有 outcome 仍能显示', () => {
  expect(createPortEdge({ source: 'score', sourceHandle: 'pass', target: 'done', targetHandle: 'in' }, [])).toBeNull();
  expect(effectivePort({ edgeId: 'r', fromNodeId: 'a', toNodeId: 'b', kind: 'control', condition: '', outcome: 'rejected' })).toBe('rejected');
  expect(isReturnEdge({ edgeId: 'r', fromNodeId: 'a', toNodeId: 'b', kind: 'control', condition: '', outcome: 'rejected' })).toBe(true);
});

test('计数器可连接自身，普通跨节点出边保持前向', () => {
  const ports = [{ id: 'withinLimit', label: '继续', tone: 'success' }];
  const connection = { source: 'counter', sourceHandle: 'withinLimit', target: 'counter', targetHandle: 'in' };
  expect(createPortEdge(connection, ports)?.isLoopback).toBe(true);
  expect(createPortEdge({ ...connection, target: 'finish' }, ports)?.isLoopback).toBe(false);
});
