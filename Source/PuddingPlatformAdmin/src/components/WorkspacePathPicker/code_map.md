# WorkspacePathPicker 代码地图

> 上级索引：[src/code_map.md](../../code_map.md) · 定位：工作区「项目基路径」（`ProjectBasePath`）的公共选择器与表单接入封装。

## 文件

| 文件 | 用途 | 关键约束 |
|------|------|----------|
| [index.tsx](index.tsx) | `WorkspacePathPicker` 选择路径并防抖校验（400ms），`WorkspacePathFormItems` 封装表单提交 | “浏览”优先走[桌面桥接](../../pages/chat/integration/folderPicker.ts)，取消保留原值。浏览器、旧外壳或原生错误回落到服务端浏览，接口不可用时仍可手填 |
| [pathValidation.ts](pathValidation.ts) | `checkWorkspacePath` 查询校验结果，`resolveEditProjectBasePath` 处理编辑回填 | **即时校验永不带 `createDirectoryIfMissing=true`**（否则输入过程会真的建目录）；编辑必须回填原值，用户显式清空才发送 `null` |
| [WorkspacePathPicker.test.tsx](WorkspacePathPicker.test.tsx) | 选择器 / 表单接入 / 纯逻辑单测 | — |

## 后端契约

- `GET /api/filesystem/directories?path=`、`POST /api/filesystem/validate-directory`（`FileSystemBrowseApiController`，admin）；前端封装见 [`services/platform/api.ts`](../../services/platform/api.ts) 的 `browseDirectories` / `validateDirectory`。
- `CreateWorkspaceRequest` / `UpdateWorkspaceRequest` 带 `projectBasePath`、`createDirectoryIfMissing`；`PUT /api/workspaces/{id}` 为整体覆盖语义，缺省 `projectBasePath` 会清空已有值。

## 接入点

| 入口 | 文件 |
|------|------|
| 新建（3） | `pages/workspace/index.tsx` · `pages/chat/index.tsx`（懒加载） · `pages/team-management/index.tsx` |
| 编辑（2） | `pages/workspace/[id]/index.tsx` · `pages/team-management/index.tsx` |
| 只读展示 | `pages/workspace/index.tsx` 列表 · `pages/workspace/[id]/index.tsx` 概览 · `pages/chat/components/AgentCreateDrawer.tsx` |

原生选择仅回填路径，表单提交时仍由服务端 `WorkspacePathValidator` 强校验。
