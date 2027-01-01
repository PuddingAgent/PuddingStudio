// 独立任务页保留响应式抽屉，表单与 Studio 页签共用同一实现。
export {
  default, TaskEditorWorkspace as TaskEditorDrawer, taskEditorDraftKey, clearTaskEditorDrafts,
  type TaskEditorWorkspaceProps as TaskEditorDrawerProps,
} from '@/components/tasks/TaskEditorWorkspace';
