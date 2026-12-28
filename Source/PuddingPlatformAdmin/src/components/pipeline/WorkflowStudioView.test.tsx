import { act, fireEvent, render, screen } from '@testing-library/react';
import { ReactFlow, Controls } from '@xyflow/react';
import { App } from 'antd';
import * as React from 'react';
import { WorkflowStudioView } from './WorkflowStudioView';

jest.mock('d3-transition', () => ({}));
jest.mock('@xyflow/react', () => ({
  ReactFlow: jest.fn(({ children }: { children: unknown }) => children),
  Controls: jest.fn(() => null),
  Background: () => null,
}));
jest.mock('./usePipelineLlmRouteOptions', () => ({
  usePipelineLlmRouteOptions: () => ({ selectOptions: [] }),
}));
jest.mock('@/services/platform/pipelineApi', () => ({
  getPipelineCatalog: async () => [],
  resolvePipelinePorts: async () => ({}),
  listCustomEvents: async () => [],
  listPipelineDefinitions: async () => ['甲', '乙'].map(graphId => ({
    graphId, title: graphId, currentRevision: 1,
    document: { graphId, title: graphId, nodes: [{ kind: 'subAgent', nodeId: graphId, approvalGateMode: 'auto', hooks: [] }], edges: [] },
  })),
}));

it('手机只读画布禁用连线、解锁和删除，预览切换不覆盖宽屏编辑对象', async () => {
  const original = window.innerWidth;
  const resize = (value: number) => {
    Object.defineProperty(window, 'innerWidth', { value, configurable: true });
    act(() => { window.dispatchEvent(new Event('resize')); });
  };
  const props = () => (ReactFlow as jest.Mock).mock.calls.at(-1)?.[0];
  resize(375);
  try {
    render(<App><WorkflowStudioView workspaceId="ws" agents={[]} initialGraphId="乙" /></App>);
    expect(await screen.findByText(/只读预览/)).toBeTruthy();
    expect(props()).toMatchObject({
      nodesDraggable: false, nodesConnectable: false, elementsSelectable: false,
      edgesReconnectable: false, deleteKeyCode: null, panOnDrag: true, zoomOnPinch: true,
    });
    expect(props().onConnect).toBeUndefined();
    expect(props().defaultNodes[0].id).toBe('乙');
    expect(jest.mocked(Controls).mock.calls.at(-1)?.[0]?.showInteractive).toBe(false);
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '查看工作流' }));
    fireEvent.click(await screen.findByTitle('甲'));
    expect(props().defaultNodes[0].id).toBe('甲');
    resize(768);
    expect(screen.queryByText(/只读预览/)).toBeNull();
    expect(props().nodes[0].id).toBe('乙');
    expect(props().onConnect).toBeInstanceOf(Function);
  } finally {
    resize(original);
  }
});
