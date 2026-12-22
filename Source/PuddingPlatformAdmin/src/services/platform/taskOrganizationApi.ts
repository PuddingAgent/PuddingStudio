import { request } from '@umijs/max';
import type {
  MilestoneProgress, TaskCheck, TaskDependencies, TaskLabel, TaskMilestone, TaskModule, TaskSavedView,
} from '@/pages/workspace-tasks/types';

const encode = encodeURIComponent;
function collection<Item, Create, Patch = Partial<Create>>(url: string) {
  return {
    list: (): Promise<Item[]> => request(url, { method: 'GET', skipErrorHandler: true }),
    create: (data: Create): Promise<Item> => request(url, { method: 'POST', data, skipErrorHandler: true }),
    update: (id: string, data: Patch): Promise<Item> =>
      request(url + '/' + encode(id), { method: 'PATCH', data, skipErrorHandler: true }),
    remove: (id: string): Promise<void> =>
      request(url + '/' + encode(id), { method: 'DELETE', skipErrorHandler: true }),
  };
}

type ModuleInput = Pick<TaskModule, 'name'> & Partial<Omit<TaskModule, 'moduleId' | 'name'>>;
type MilestoneInput = Pick<TaskMilestone, 'title'> & Partial<Omit<TaskMilestone, 'milestoneId' | 'title'>>;

export function taskOrganization(workspaceId: string) {
  const root = '/api/workspaces/' + encode(workspaceId);
  const taskUrl = (id: string) => root + '/tasks/' + encode(id);
  return {
    modules: collection<TaskModule, ModuleInput, Partial<ModuleInput> & { clearParent?: boolean }>(root + '/task-modules'),
    labels: collection<TaskLabel, Omit<TaskLabel, 'labelId'>>(root + '/task-labels'),
    milestones: collection<TaskMilestone, MilestoneInput, Partial<MilestoneInput> & { clearTargetDate?: boolean }>(
      root + '/task-milestones'),
    views: collection<TaskSavedView, Omit<TaskSavedView, 'viewId'>>(root + '/task-saved-views'),
    progress: (id: string): Promise<MilestoneProgress> =>
      request(root + '/task-milestones/' + encode(id) + '/progress', { method: 'GET', skipErrorHandler: true }),
    dependencies: (id: string): Promise<TaskDependencies> =>
      request(root + '/task-scheduling/tasks/' + encode(id) + '/dependencies', { method: 'GET', skipErrorHandler: true }),
    taskLabels: (id: string): Promise<TaskLabel[]> =>
      request(taskUrl(id) + '/labels', { method: 'GET', skipErrorHandler: true }),
    setLabels: (id: string, labelIds: string[]): Promise<TaskLabel[]> =>
      request(taskUrl(id) + '/labels', { method: 'PUT', data: { labelIds }, skipErrorHandler: true }),
    checklist: (id: string) => {
      const url = taskUrl(id) + '/checklist';
      return {
        ...collection<TaskCheck, Pick<TaskCheck, 'title' | 'checkKind'>>(url),
        defaults: (): Promise<TaskCheck[]> => request(url + '/defaults', { method: 'POST', skipErrorHandler: true }),
        setStatus: (itemId: string, data: Pick<TaskCheck, 'status' | 'evidenceRef' | 'verifiedBy'>): Promise<TaskCheck> =>
          request(url + '/' + encode(itemId) + '/status', { method: 'POST', data, skipErrorHandler: true }),
      };
    },
  };
}
