import { request } from '@umijs/max';
import { taskOrganization } from './taskOrganizationApi';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const api = taskOrganization('ws/a');
const base = '/api/workspaces/ws%2Fa/';
const called = (path: string, method: string, data?: object) => {
  expect(request).toHaveBeenLastCalledWith(base + path,
    expect.objectContaining({ method, ...(data && { data }) }));
};

it('目录支持嵌套、移到根目录和删除，路径段分别编码', () => {
  api.modules.list();
  called('task-modules', 'GET');
  const body = { name: '前端', parentModuleId: '父', defaultWriteScopes: ['src/'] };
  api.modules.create(body);
  called('task-modules', 'POST', body);
  api.modules.update('m#1', { clearParent: true });
  called('task-modules/m%231', 'PATCH', { clearParent: true });
  api.modules.remove('m#1');
  called('task-modules/m%231', 'DELETE');
});

it('工作区标签和单据标签分开，清除所有标签明确传空数组', () => {
  api.labels.list();
  called('task-labels', 'GET');
  api.taskLabels('t/1');
  called('tasks/t%2F1/labels', 'GET');
  api.setLabels('t/1', []);
  called('tasks/t%2F1/labels', 'PUT', { labelIds: [] });
});

it('进度与依赖分别读取里程碑及调度接口', () => {
  api.progress('m/1');
  called('task-milestones/m%2F1/progress', 'GET');
  api.dependencies('t/1');
  called('task-scheduling/tasks/t%2F1/dependencies', 'GET');
});

it('验收清单使用专用状态接口提交证据', () => {
  const checks = api.checklist('t/1');
  checks.defaults();
  called('tasks/t%2F1/checklist/defaults', 'POST');
  checks.setStatus('#1', { status: 'passed', evidenceRef: 'report' });
  called('tasks/t%2F1/checklist/%231/status', 'POST', { status: 'passed', evidenceRef: 'report' });
});

it('收藏使用当前登录人，传输序列化筛选条件', () => {
  api.views.create({ name: '关注', filterJson: '{}' });
  called('task-saved-views', 'POST', { name: '关注', filterJson: '{}' });
});
