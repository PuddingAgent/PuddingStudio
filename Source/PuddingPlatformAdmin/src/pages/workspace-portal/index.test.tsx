import '@ant-design/v5-patch-for-react-19';
import { fireEvent, screen, within } from '@testing-library/react';
import { history } from '@umijs/max';
import * as React from 'react';
import { renderTaskView } from '../../../tests/renderTaskView';
import { listTaskCatalog, listWorkspaces } from '@/services/platform/api';
import WorkspacePortalPage from './index';

const mockLocation = { pathname: '/workspace/w/feedback', search: '?tab=review' };
jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  useLocation: () => mockLocation,
  useParams: () => ({ id: 'w' }),
  useModel: () => ({ initialState: { currentUser: { userid: 'test' } } }),
}));
jest.mock('@/components/RightContent/AvatarDropdown', () => ({ useAccountActions: () => ({ onAction: jest.fn() }) }));
jest.mock('@/services/platform/api', () => ({ listWorkspaces: jest.fn(), listTaskCatalog: jest.fn() }));

const issue = { taskId: 'i', workItemKind: 'issue', title: '登录问题', triageState: 'pending_triage', status: 'Backlog' };
const defect = { taskId: 'd', workItemKind: 'defect', title: '需要复测的缺陷', status: 'NeedsReview' };

function openPortal(currentUserRole: string) {
  (listWorkspaces as jest.Mock).mockResolvedValue([{ workspaceId: 'w', currentUserRole }]);
  (listTaskCatalog as jest.Mock).mockResolvedValue({
    items: [issue, defect, { ...defect, taskId: 't', workItemKind: 'task', title: '研发内部验收' }],
    counts: { all: 3 }, isComplete: true,
  });
  renderTaskView(<WorkspacePortalPage />);
}

it.each(['viewer', 'reporter'])('%s 直接打开复测页仍只看到反馈与下载', async role => {
  openPortal(role);
  await screen.findByText('登录问题');
  expect(screen.queryByText(/复测|研发内部验收|返回研发台/)).toBeNull();
  expect(!!screen.queryByText('提交反馈 / Bug')).toBe(role === 'reporter');
  fireEvent.click(screen.getByText('制成品下载'));
  expect(history.push).toHaveBeenCalledWith('/workspace/w/artifacts');
});

it('QA 只统计可复测的缺陷和需求', async () => {
  openPortal('qa');
  await screen.findByText('需要复测的缺陷');
  const menu = screen.getByRole('menu');
  expect(within(menu).getByText('待我复测')).toBeTruthy();
  expect(within(menu).getByText('1')).toBeTruthy();
  expect(screen.getByText('复测通过')).toBeTruthy();
  expect(screen.queryByText(/登录问题|研发内部验收|返回研发台/)).toBeNull();
});
